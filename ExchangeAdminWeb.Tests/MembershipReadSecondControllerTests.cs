using System.Collections;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The membership read behind the session re-check asks one located domain controller by name. Whatever it answers,
/// however late, is the read's result; only a call to it that fails to be answered has it replaced, once, by a
/// different one. One that is slow or silent is waited for, and nothing else is asked or rediscovered.
/// </summary>
/// <remarks>
/// Every answer comes from <see cref="StandInDomain"/>: controllers that answer, answer with a failure, do not
/// answer, hang or are slow, behind a locator that hands out the controller it remembers until it is told to discover again.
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
    public async Task ARouteRootDseTimeoutReportedOnTheErrorStreamBesideARow_DiscardsTheRow_AndAsksASecondController()
    {
        // The route controller's RootDSE answers a row and reports a time-out on its error stream: the row is not taken,
        // and the failure is read as a controller that did not answer, so the second controller is asked.
        var (domain, dc1, _) = TwoControllers();
        dc1.ReportsOnTheStream = ("Get-ADRootDSE", new TimeoutException("The operation has timed out."),
            System.Management.Automation.ErrorCategory.OperationTimeout);
        dc1.AnswersLocator = false;

        var membership = await Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal([Dc1, Dc2], domain.Calls.Where(c => c.Command == "Get-ADRootDSE").Select(c => c.Server));
        Assert.Equal([Dc2], domain.Calls.Where(c => c.Command == "Get-ADObject").Select(c => c.Server));
        Assert.Equal([false, true], domain.Discoveries.Select(d => d.Forced));
    }

    [Fact]
    public async Task ARouteRootDseAccessDeniedReportedOnTheErrorStream_IsTheControllersAnswer_AndNoSecondIsAsked()
    {
        var (domain, dc1, _) = TwoControllers();
        dc1.ReportsOnTheStream = ("Get-ADRootDSE", new UnauthorizedAccessException("Insufficient access rights to perform the operation."),
            System.Management.Automation.ErrorCategory.PermissionDenied);

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.Contains($"{Dc1} answered", ex.Message, StringComparison.Ordinal);
        Assert.Equal([Dc1], domain.Calls.Where(c => c.Command == "Get-ADRootDSE").Select(c => c.Server));
        Assert.DoesNotContain(domain.Calls, c => c.Command == "Get-ADObject");
        Assert.All(domain.Discoveries, discovery => Assert.False(discovery.Forced));
    }

    [Fact]
    public async Task TheFirstDoesNotAnswer_AndTheSecondHoldsAnotherMembership_TheSecondsIsTheReads()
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
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureThatCarriesNoSuchAccountBesideALostConnection_IsTheControllersAnswer_InEitherOrder(bool answerFirst)
    {
        var (domain, dc1, dc2) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;
        var sessionsBefore = domain.Sessions.Count;

        // The account has been deleted: the first controller's failure says so in one child of an aggregate and carries
        // a reset connection in another. The second has not heard and would answer for it.
        dc1.Accounts.Remove(OperatorSid);
        domain.Discovers = call => call.Forced ? Dc2 : null;
        domain.OnCommand = call =>
        {
            if (call.Command != "Get-ADUser" || call.Server != Dc1)
                return;

            Exception refusal = new Microsoft.ActiveDirectory.Management.ADIdentityNotFoundException("Cannot find an object with identity.");
            Exception reset = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset);
            throw new System.Management.Automation.CmdletInvocationException(
                "The command failed.", new AggregateException(answerFirst ? [refusal, reset] : [reset, refusal]));
        };

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.StartsWith($"Asked: {Dc1} for the account, which answered with a failure. {Dc1} answered: ", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("did not answer", ex.Message, StringComparison.Ordinal);
        Assert.Single(domain.Sessions.Skip(sessionsBefore));
        Assert.DoesNotContain(domain.Calls.Skip(before), c => c.Forced);
        Assert.DoesNotContain(domain.Calls.Skip(before), c => c.Server == Dc2);
        Assert.True(dc2.Accounts.ContainsKey(OperatorSid));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureThatCarriesAReceivedReplyBesideALostConnection_IsUnrecognised_AndNoSecondControllerIsAsked(bool replyFirst)
    {
        var (domain, dc1, dc2) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;
        var sessionsBefore = domain.Sessions.Count;

        // The first controller's failure carries, in one child of an aggregate, a protocol error raised over a reply it
        // received, and a reset connection in another. The second has not heard of a removal and would answer.
        domain.Discovers = call => call.Forced ? Dc2 : null;
        domain.OnCommand = call =>
        {
            if (call.Command != "Get-ADUser" || call.Server != Dc1)
                return;

            Exception reply = new System.ServiceModel.ProtocolException("The content type of the response message does not match the binding.");
            Exception reset = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset);
            throw new System.Management.Automation.CmdletInvocationException(
                "The command failed.", new AggregateException(replyFirst ? [reply, reset] : [reset, reply]));
        };

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.Contains("not recognised as a domain controller not answering", ex.Message, StringComparison.Ordinal);
        Assert.Single(domain.Sessions.Skip(sessionsBefore));
        Assert.DoesNotContain(domain.Calls.Skip(before), c => c.Forced);
        Assert.DoesNotContain(domain.Calls.Skip(before), c => c.Server == Dc2);
        Assert.True(dc1.Accounts.ContainsKey(OperatorSid));
    }

    [Fact]
    public async Task AControllerThatSaysTheAccountIsDisabled_HasGivenTheReadsAnswer_AndItsLaterFailureSendsTheReadNowhere()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;

        // The account has been disabled. The first controller knows, and says so to the lookup by SID; it then cannot
        // be contacted for the group read. The second has not heard, and would answer enabled and a member.
        dc1.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: false, [GroupA, DomainUsers]);
        Assert.True(dc2.Accounts[OperatorSid].Enabled);
        domain.OnCommand = call =>
        {
            if (call.Command == "Get-ADUser" && call.Server == Dc1 && call.Parameters.ContainsKey("SearchBase"))
                StandInDomain.TakeDown(dc1);
        };

        var membership = await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        // The disabled account is the read's result; no second controller is asked and nothing is told to discover again.
        Assert.False(membership.AccountEnabled);
        var calls = domain.Calls.Skip(before).ToList();
        Assert.DoesNotContain(calls, c => c.Server == Dc2);
        Assert.DoesNotContain(calls, c => c.Forced);
        Assert.Single(domain.Sessions.Skip(1));
    }

    [Theory]
    [InlineData("groups it would not give")]
    [InlineData("no such domain in the forest")]
    public async Task AnAnswerThatIsAFailure_IsTheReadsFailure_AndIsNotAskedOfAnotherController(string answer)
    {
        var (domain, dc1, _) = TwoControllers();
        var netBiosDomain = StandInDomain.NetBios;
        if (answer == "groups it would not give")
            dc1.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: true, []);
        else
            netBiosDomain = "ELSEWHERE";

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => Create(domain).GetMembershipAsync(OperatorSid, netBiosDomain, Ct));

        Assert.Contains("which answered with a failure. ", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"{Dc1} answered: ", ex.Message, StringComparison.Ordinal);
        Assert.Single(domain.Sessions);
        Assert.Single(domain.Discoveries);
        Assert.All(domain.Discoveries, discovery => Assert.False(discovery.Forced));
        Assert.DoesNotContain(domain.Calls, c => c.Server == Dc2);
    }

    [Fact]
    public async Task AFailureOfNoRecognisedKind_IsTakenAsTheControllersAnswer_AndSaidAsThat_WithTheShapeToAdd()
    {
        var (domain, dc1, _) = TwoControllers();
        var log = new RecordingLog();
        var directory = Create(domain, log);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;

        // Nothing in it shows whether the controller was reached: not a type or a category this reading knows.
        dc1.AnswersWith = "A local error has occurred.";

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        // It is not said to be an answer the controller gave, and not said to be a controller that did not answer:
        // it is said to be taken as the answer, with the type that names the shape.
        Assert.Equal(
            $"Asked: {Dc1} for the account, whose failure is taken as its answer. "
            + $"{Dc1} failed in a way that is not recognised as a domain controller not answering (InvalidOperationException), "
            + "so the failure is taken as its answer: The directory lookup for the signed-in account failed: A local error has occurred.",
            ex.Message);

        // No second controller, and nothing told to discover again.
        var calls = domain.Calls.Skip(before).ToList();
        Assert.Equal(["Get-ADDomainController", "Get-ADUser"], calls.Select(c => c.Command));
        Assert.False(calls[0].Forced);

        var warning = Assert.Single(log.At(LogLevel.Warning));
        Assert.Contains(
            $"domain controller {Dc1}, asked for the account, failed in a way that is not recognised as a domain controller not answering (InvalidOperationException)",
            warning, StringComparison.Ordinal);
        Assert.DoesNotContain("A local error", warning, StringComparison.Ordinal);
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
            $"The locator, told to discover again for {StandInDomain.Dns}, named {Dc1} once more, so no second domain controller was asked.",
            ex.Message, StringComparison.Ordinal);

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
            $"The locator, told to discover again for {StandInDomain.Dns}, named no domain controller ({StandInDomain.NoneFound.TrimEnd('.')}), "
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
            $"The locator, asked again for {StandInDomain.Dns} without discarding what it remembers, named {Dc2} once more, "
            + "so no second domain controller was asked.",
            ex.Message, StringComparison.Ordinal);
        var calls = domain.Calls.Skip(before).ToList();
        Assert.Equal(["Get-ADDomainController", "Get-ADUser", "Get-ADDomainController"], calls.Select(c => c.Command));
        Assert.All(calls.Where(c => c.Command == "Get-ADDomainController"), discovery => Assert.False(discovery.Forced));
    }

    [Fact]
    public async Task ARediscoveryThatNamedNoController_DoesNotUseUpTheWindow_TheNextReadForcesItsOwn()
    {
        var (domain, dc1, _) = TwoControllers();
        var clock = new D7Clock();
        var directory = Create(domain, clock: clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        // The first controller is down, and the forced discovery that should replace it finds none - this once.
        StandInDomain.TakeDown(dc1);
        var forced = 0;
        domain.OnCommand = call => domain.LocatorFailure = call.Forced && ++forced == 1 ? StandInDomain.NoneFound : null;
        await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));
        var before = domain.Discoveries.Count;

        // The next read, the same instant: what Windows remembers was not refreshed, so asking without forcing would
        // be handed the controller that is down. It forces a discovery of its own, which names the second.
        var membership = await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal([false, true], domain.Discoveries.Skip(before).Select(d => d.Forced));
        Assert.Equal(2, forced);
    }

    [Fact]
    public async Task WhereTheLocatorDoesNotNameItsDomain_OneForcedDiscoveryOfTheHostsOwnDomain_IsCountedAgainstTheAccountsDomainToo()
    {
        // One domain, and a locator that does not say which domain its controller is of: nothing shows whether the
        // controller located for the host's own domain and the one located for the account's domain by name are of
        // the same domain - here they are - so the host's own domain's window counts against the account's as well.
        var (domain, dc1, dc2) = TwoControllers();
        domain.LocatorNamesItsDomain = false;
        var clock = new D7Clock();
        var directory = Create(domain, clock: clock);

        // The controller asked for the route does not answer: one forced discovery, of the host's own domain.
        StandInDomain.TakeDown(dc1);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.Equal([(null, true)], domain.Discoveries.Where(d => d.Forced).Select(d => (d.DomainName, d.Forced)));

        // Moments later the controller asked for the account, located by the domain's name, does not answer. That
        // could be the domain just refreshed, so nothing more is forced: the locator, asked without forcing, names the
        // same controller, and the read is one failed read.
        StandInDomain.BringUp(dc1);
        StandInDomain.TakeDown(dc2);
        var before = domain.Discoveries.Count;

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.EndsWith(
            $"The locator, asked again for {StandInDomain.Dns} without discarding what it remembers, named {Dc2} once more, "
            + "so no second domain controller was asked.",
            ex.Message, StringComparison.Ordinal);
        Assert.Equal([(StandInDomain.Dns, false), (StandInDomain.Dns, false)], domain.Discoveries.Skip(before).Select(d => (d.DomainName, d.Forced)));
        Assert.Single(domain.Discoveries, d => d.Forced);

        // Once the window has passed, a controller that does not answer is discovered away from again - one forced
        // discovery - and the other controller answers.
        clock.Advance(OperatorMembershipDirectory.RediscoveryWindow);
        before = domain.Discoveries.Count;

        var membership = await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Single(domain.Discoveries.Skip(before), d => d.Forced);
        Assert.Equal(Dc1, domain.AccountReadServers[^1]);
    }

    [Fact]
    public async Task AForcedDiscoveryOfTheHostsOwnDomainThatSaysWhichDomainItIs_DoesNotHoldBackOneOfAnotherDomain()
    {
        // Two domains. An ordinary discovery does not say which domain its controller is of; a forced one does.
        var (domain, r1, _, a1, _) = TwoDomains();
        domain.OnCommand = call =>
        {
            if (call.Command == "Get-ADDomainController")
                domain.LocatorNamesItsDomain = call.Forced;
        };
        var directory = Create(domain, clock: new D7Clock());

        // The route's controller, located for the host's own domain by no name, does not answer: one forced discovery,
        // and its answer says the host's domain is corp.test.
        StandInDomain.TakeDown(r1);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.Equal([(null, true)], domain.Discoveries.Where(d => d.Forced).Select(d => (d.DomainName, d.Forced)));

        // Seconds later the account's controller, of contoso.test, does not answer. Its domain is not the one just
        // refreshed, so it is discovered again, forced, and the other controller answers.
        StandInDomain.TakeDown(a1);
        var before = domain.Discoveries.Count;

        var membership = await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Contains(domain.Discoveries.Skip(before), d => d.Forced && d.DomainName == StandInDomain.Dns);
        Assert.Equal(Account2, domain.AccountReadServers[^1]);
    }

    [Fact(Timeout = 30000)]
    public async Task AForcedDiscoveryUnderWayForOneDomain_IsNeverHandedToAReadOfAnother()
    {
        // Two domains, and a locator that does not say which domain its controller is of.
        var (domain, r1, _, a1, _) = TwoDomains();
        domain.LocatorNamesItsDomain = false;
        var directory = Create(domain, clock: new D7Clock());
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        StandInDomain.TakeDown(r1);
        StandInDomain.TakeDown(a1);

        // A read of the host's own domain finds its controller down, and its forced discovery of that domain is held.
        using var underWay = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        domain.OnCommand = call =>
        {
            if (call.Forced && call.DomainName is null)
            {
                underWay.Set();
                goOn.Wait(TimeSpan.FromSeconds(15), CancellationToken.None);
            }
        };
        var hostRead = Task.Run(() => directory.GetMembershipAsync(OperatorSid, null, Ct), Ct);
        Assert.True(underWay.Wait(TimeSpan.FromSeconds(10), Ct), "The host domain's forced discovery never began.");

        try
        {
            // Meanwhile a read of the account's domain finds its controller down. It is not handed the host domain's
            // discovery: it makes its own, of its own domain, and asks only a controller of that domain.
            var before = domain.Calls.Count;
            var membership = await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

            Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
            var calls = domain.Calls.Skip(before).ToList();
            Assert.Contains(calls, c => c.Forced && c.DomainName == StandInDomain.Dns);
            Assert.All(calls.Where(c => c.Command == "Get-ADUser"), call => Assert.Contains(call.Server, new[] { Account1, Account2 }));
            Assert.Equal(Account2, calls.Last(c => c.Command == "Get-ADUser").Server);
        }
        finally
        {
            goOn.Set();
        }

        await Assert.ThrowsAsync<DirectoryUnavailableException>(() => hostRead.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Theory(Timeout = 30000)]
    [InlineData("a membership", false)]
    [InlineData("no such account", false)]
    [InlineData("a failure of no recognised kind", false)]
    [InlineData("a session without the directory commands", false)]
    [InlineData("a locator that names no controller", false)]
    [InlineData("silence until the caller's time is up", false)]
    [InlineData("a route controller that cannot be contacted", true)]
    [InlineData("an account controller that cannot be contacted", true)]
    public async Task ARediscoveryIsForced_OnlyAfterACallToAControllerWasNotAnswered(string firstMeets, bool forced)
    {
        var (domain, dc1, _) = TwoControllers();
        var directory = Create(domain, clock: new D7Clock());
        if (firstMeets != "a route controller that cannot be contacted")
            await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Discoveries.Count;

        switch (firstMeets)
        {
            case "no such account":
                dc1.Accounts.Remove(OperatorSid);
                break;
            case "a failure of no recognised kind":
                dc1.AnswersWith = "A local error has occurred.";
                break;
            case "a session without the directory commands":
                domain.ModuleMissing = true;
                break;
            case "a locator that names no controller":
                domain.LocatorFailure = StandInDomain.NoneFound;
                dc1.Accounts.Remove(OperatorSid);
                break;
            case "silence until the caller's time is up":
                dc1.Hangs = true;
                break;
            case "a route controller that cannot be contacted":
            case "an account controller that cannot be contacted":
                StandInDomain.TakeDown(dc1);
                break;
        }

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, bound.Token);
        if (firstMeets == "silence until the caller's time is up")
        {
            Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the controller.");
            await bound.CancelAsync();
        }

        try
        {
            await read.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        }
        catch (Exception ex) when (ex is DirectoryUnavailableException or OperationCanceledException)
        {
            // How the read ended is the other tests' subject; what it rediscovered is this one's.
        }

        Assert.Equal(forced ? 1 : 0, domain.Discoveries.Skip(before).Count(d => d.Forced));
        Assert.Equal(forced ? Dc2 : Dc1, domain.Cached);
    }

    // ------------------------------------------------------------------ the limit itself

    [Fact]
    public void TheLimit_ForcesOnceForADomain_AsksUnforcedInsideTheWindow_AndForcesAgainAfterIt()
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));
        var forced = new List<bool>();
        LocatedController Locate(bool force)
        {
            forced.Add(force);
            return new LocatedController(Dc2, StandInDomain.Dns, null, null);
        }

        Assert.Equal(Rediscovery.Forced, limit.Rediscover("contoso.test", clock, Locate, Ct).How);
        Assert.Equal(Rediscovery.Unforced, limit.Rediscover("contoso.test", clock, Locate, Ct).How);
        Assert.Equal(Rediscovery.Unforced, limit.Rediscover("CONTOSO.TEST", clock, Locate, Ct).How);

        // Another domain has a window of its own.
        Assert.Equal(Rediscovery.Forced, limit.Rediscover("corp.test", clock, Locate, Ct).How);

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(Rediscovery.Unforced, limit.Rediscover("contoso.test", clock, Locate, Ct).How);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(Rediscovery.Forced, limit.Rediscover("contoso.test", clock, Locate, Ct).How);
        Assert.Equal(Rediscovery.Unforced, limit.Rediscover("contoso.test", clock, Locate, Ct).How);

        // The caller's discovery was told to force exactly where the limit says it was forced.
        Assert.Equal([true, false, false, true, false, true, false], forced);
    }

    [Fact]
    public void TheLimit_ACorrectionOfTheSystemClock_NeitherEndsTheWindowNorStretchesIt()
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));
        LocatedController Locate(bool force) => new(Dc2, StandInDomain.Dns, null, null);

        Assert.Equal(Rediscovery.Forced, limit.Rediscover("contoso.test", clock, Locate, Ct).How);

        // The wall clock jumps two minutes ahead five seconds later: the window is not over.
        clock.Advance(TimeSpan.FromSeconds(5));
        clock.StepWallClock(TimeSpan.FromMinutes(2));
        Assert.Equal(Rediscovery.Unforced, limit.Rediscover("contoso.test", clock, Locate, Ct).How);

        // It is corrected five minutes back: the window still ends sixty seconds after the discovery.
        clock.StepWallClock(TimeSpan.FromMinutes(-5));
        clock.Advance(TimeSpan.FromSeconds(55));
        Assert.Equal(Rediscovery.Forced, limit.Rediscover("contoso.test", clock, Locate, Ct).How);
    }

    [Fact(Timeout = 20000)]
    public async Task TheLimit_ACorrectionOfTheSystemClock_DoesNotMakeAYoungDiscoveryUnderWayLookStalled()
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));
        using var underWay = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        var first = Task.Run(() => limit.Rediscover(
            "contoso.test", clock,
            _ =>
            {
                underWay.Set();
                letGo.Wait(TimeSpan.FromSeconds(15), CancellationToken.None);
                return new LocatedController(Dc2, StandInDomain.Dns, null, null);
            },
            CancellationToken.None), Ct);
        Assert.True(underWay.Wait(TimeSpan.FromSeconds(10), Ct), "The first discovery never began.");

        // Five seconds in, the wall clock jumps a minute ahead. A caller that comes now waits for the discovery.
        clock.Advance(TimeSpan.FromSeconds(5));
        clock.StepWallClock(TimeSpan.FromMinutes(1));
        (LocatedController Answer, Rediscovery How)? waited = null;
        var waiter = new Thread(() => waited = limit.Rediscover(
            "contoso.test", clock, _ => new LocatedController(Account2, StandInDomain.Dns, null, null), CancellationToken.None))
        {
            IsBackground = true,
        };
        waiter.Start();
        Assert.False(waiter.Join(TimeSpan.FromMilliseconds(300)), "A discovery five seconds old was taken as stalled.");

        // It returns, and the waiting caller is handed what it named.
        letGo.Set();
        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)), "The caller never came back.");
        Assert.Equal(Rediscovery.Shared, waited!.Value.How);
        Assert.Equal(Dc2, waited.Value.Answer.Host);
        Assert.Equal(Rediscovery.Forced, (await first).How);
    }

    [Theory]
    [InlineData("", "contoso.test")]
    [InlineData("contoso.test", "")]
    public void TheLimit_ADomainNotKnownByName_SharesItsWindowWithEveryDomain(string refreshed, string next)
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));
        var forced = new List<bool>();
        LocatedController Locate(bool force)
        {
            forced.Add(force);
            return new LocatedController(Dc2, null, null, null);
        }

        Assert.Equal(Rediscovery.Forced, limit.Rediscover(refreshed, clock, Locate, Ct).How);

        // The other could be the same domain: inside the window it is not forced again.
        Assert.Equal(Rediscovery.Unforced, limit.Rediscover(next, clock, Locate, Ct).How);

        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(Rediscovery.Forced, limit.Rediscover(next, clock, Locate, Ct).How);
        Assert.Equal([true, false, true], forced);
    }

    [Fact]
    public void TheLimit_ADiscoveryUnderTheEmptyNameThatSaysItsDomain_IsCountedAsThatDomains_AndTheHostsDomainIsKnownFromThen()
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));
        var forced = new List<bool>();
        LocatedController Locate(bool force)
        {
            forced.Add(force);
            return new LocatedController(Route2, StandInDomain.HostDns, null, null);
        }

        // Another domain's locator: its answer says it is of that domain.
        Func<bool, LocatedController> Of(string name) => force =>
        {
            forced.Add(force);
            return new LocatedController(Account2, name, null, null);
        };

        // The host's own domain, asked by no name, is answered as corp.test.
        Assert.Equal(Rediscovery.Forced, limit.Rediscover("", clock, Locate, Ct).How);

        // Seconds later another domain's controller fails: it is not the domain refreshed, and is forced.
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(Rediscovery.Forced, limit.Rediscover("child.test", clock, Of("child.test"), Ct).How);

        // The host's own domain, by its name or by none, is inside its window either way.
        Assert.Equal(Rediscovery.Unforced, limit.Rediscover(StandInDomain.HostDns, clock, Locate, Ct).How);
        Assert.Equal(Rediscovery.Unforced, limit.Rediscover("", clock, Locate, Ct).How);

        // Once the host's domain's own window is over, the empty name is that domain's alone: another domain's window,
        // still open, does not hold it back.
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(Rediscovery.Forced, limit.Rediscover("third.test", clock, Of("third.test"), Ct).How);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(Rediscovery.Forced, limit.Rediscover("", clock, Locate, Ct).How);
        Assert.Equal([true, true, false, false, true, true], forced);
    }

    [Fact(Timeout = 20000)]
    public async Task TheLimit_ADiscoveryUnderTheLearnedHostNameThatTurnsOutToBeOfAnotherDomain_HandsANamedWaiterNothing()
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));

        // The host's own domain, asked by no name, is answered as corp.test: the limit learns that name.
        Assert.Equal(Rediscovery.Forced, limit.Rediscover("", clock, _ => new LocatedController(Route2, StandInDomain.HostDns, null, null), Ct).How);
        clock.Advance(TimeSpan.FromSeconds(60));

        // A later discovery by no name is under way - counted under the learned name - and its answer will be of
        // another domain.
        using var underWay = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        var implicitOne = Task.Run(() => limit.Rediscover(
            "", clock,
            _ =>
            {
                underWay.Set();
                Assert.True(letGo.Wait(TimeSpan.FromSeconds(15), CancellationToken.None), "The discovery was never let go.");
                return new LocatedController(Account2, "other.test", null, null);
            },
            CancellationToken.None), Ct);
        Assert.True(underWay.Wait(TimeSpan.FromSeconds(10), Ct), "The discovery by no name never began.");

        // A caller that asks for the host's domain by name waits for it.
        var ownLocate = 0;
        (LocatedController Answer, Rediscovery How)? waited = null;
        var waiter = new Thread(() => waited = limit.Rediscover(
            StandInDomain.HostDns, clock,
            _ =>
            {
                Interlocked.Increment(ref ownLocate);
                return new LocatedController(Dc2, StandInDomain.HostDns, null, null);
            },
            CancellationToken.None))
        {
            IsBackground = true,
        };
        waiter.Start();
        Assert.False(waiter.Join(TimeSpan.FromMilliseconds(300)), "The named caller did not wait for the discovery under way.");

        // The discovery names a controller of other.test: the named caller is handed no controller from it.
        letGo.Set();
        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)), "The named caller never came back.");
        Assert.Equal(Rediscovery.Forced, (await implicitOne).How);
        Assert.Equal(Rediscovery.Shared, waited!.Value.How);
        Assert.Null(waited.Value.Answer.Host);
        Assert.Equal(0, ownLocate);
    }

    [Theory]
    [InlineData("named no controller")]
    [InlineData("was given up by its caller")]
    public void TheLimit_AForcedDiscoveryThatRefreshedNothing_StartsNoWindow(string ended)
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));

        if (ended == "named no controller")
        {
            var none = limit.Rediscover("contoso.test", clock, _ => new LocatedController(null, null, "none", null), Ct);
            Assert.Equal(Rediscovery.Forced, none.How);
        }
        else
        {
            using var caller = new CancellationTokenSource();
            Assert.ThrowsAny<OperationCanceledException>(() => limit.Rediscover(
                "contoso.test", clock,
                _ =>
                {
                    caller.Cancel();
                    throw new OperationCanceledException(caller.Token);
                },
                caller.Token));
        }

        // Nothing was refreshed, so the next caller is not told to ask without forcing.
        var next = limit.Rediscover("contoso.test", clock, _ => new LocatedController(Dc2, StandInDomain.Dns, null, null), Ct);
        Assert.Equal(Rediscovery.Forced, next.How);
    }

    [Theory(Timeout = 20000)]
    [InlineData("names a controller")]
    [InlineData("names none")]
    [InlineData("is given up by its caller")]
    [InlineData("is given up by its caller, and its command names a controller all the same")]
    public async Task TheLimit_ACallerThatComesWhileADiscoveryIsUnderWay_WaitsForIt_AndNeverAsksUnforcedMeanwhile(string theOneUnderWay)
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));
        using var underWay = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        using var firstCaller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var givenUp = theOneUnderWay.StartsWith("is given up", StringComparison.Ordinal);
        var namesOne = theOneUnderWay is "names a controller" or "is given up by its caller, and its command names a controller all the same";

        // The first caller's forced discovery, held where a test can end it as it likes. A command its caller gave up
        // either stops or, asked to stop, completes all the same.
        var first = Task.Run(() => limit.Rediscover(
            "contoso.test", clock,
            _ =>
            {
                underWay.Set();
                letGo.Wait(TimeSpan.FromSeconds(15), CancellationToken.None);
                if (!namesOne)
                    firstCaller.Token.ThrowIfCancellationRequested();

                return namesOne
                    ? new LocatedController(Dc2, StandInDomain.Dns, null, null)
                    : new LocatedController(null, null, "none", null);
            },
            firstCaller.Token), Ct);
        Assert.True(underWay.Wait(TimeSpan.FromSeconds(10), Ct), "The first discovery never began.");

        // A second caller, on a thread of its own so that it can be seen to wait.
        var asked = new List<bool>();
        string? handed = null;
        Rediscovery? how = null;
        var waiter = new Thread(() =>
        {
            var second = limit.Rediscover(
                "contoso.test", clock,
                force =>
                {
                    lock (asked)
                        asked.Add(force);
                    return new LocatedController(Account2, StandInDomain.Dns, null, null);
                },
                CancellationToken.None);
            handed = second.Answer.Host;
            how = second.How;
        })
        {
            IsBackground = true,
        };
        waiter.Start();
        await WaitUntil(() => waiter.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), "the second caller is waiting");

        // While the first is under way the second has asked the locator nothing: asked unforced now, it would be
        // handed the controller that is being replaced.
        lock (asked)
            Assert.Empty(asked);

        if (givenUp)
        {
            // Given up, the first caller's discovery is still under way while its command has not returned: forced
            // now, a second discovery could fall inside the window of the first, should that command complete.
            await firstCaller.CancelAsync();
            Assert.False(waiter.Join(TimeSpan.FromMilliseconds(500)), "The second caller went on while the discovery given up had not returned.");
            lock (asked)
                Assert.Empty(asked);
        }

        letGo.Set();

        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)), "The second caller never came back.");
        if (namesOne)
        {
            // Handed what the first named, with no discovery of its own; and the window is started.
            Assert.Equal(Rediscovery.Shared, how);
            Assert.Equal(Dc2, handed);
            Assert.Empty(asked);
            Assert.Equal(Rediscovery.Unforced, limit.Rediscover("contoso.test", clock, _ => new LocatedController(Dc2, StandInDomain.Dns, null, null), Ct).How);
        }
        else
        {
            // The first refreshed nothing, so the second makes the forced discovery itself.
            Assert.Equal(Rediscovery.Forced, how);
            Assert.Equal(Account2, handed);
            Assert.Equal([true], asked);
        }

        if (givenUp && !namesOne)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        else
            Assert.Equal(Rediscovery.Forced, (await first).How);
    }

    [Fact(Timeout = 20000)]
    public async Task TheLimit_ACallerWaitsForADiscoveryUnderWay_OnlyInsideItsOwnTime()
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));
        using var underWay = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        var first = Task.Run(() => limit.Rediscover(
            "contoso.test", clock,
            _ =>
            {
                underWay.Set();
                letGo.Wait(TimeSpan.FromSeconds(15), CancellationToken.None);
                return new LocatedController(Dc2, StandInDomain.Dns, null, null);
            },
            CancellationToken.None), Ct);
        Assert.True(underWay.Wait(TimeSpan.FromSeconds(10), Ct), "The first discovery never began.");

        // A second caller, on a thread of its own so that it can be seen to wait before its time is ended.
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var asked = 0;
        Exception? ended = null;
        var waiter = new Thread(() =>
        {
            try
            {
                limit.Rediscover(
                    "contoso.test", clock,
                    _ =>
                    {
                        Interlocked.Increment(ref asked);
                        return new LocatedController(Account2, StandInDomain.Dns, null, null);
                    },
                    caller.Token);
            }
            catch (OperationCanceledException ex)
            {
                ended = ex;
            }
        })
        {
            IsBackground = true,
        };
        waiter.Start();
        await WaitUntil(() => waiter.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), "the second caller is waiting");

        await caller.CancelAsync();

        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)), "The second caller went on waiting after its time was ended.");
        Assert.NotNull(ended);
        Assert.Equal(0, asked);

        letGo.Set();
        Assert.Equal(Rediscovery.Forced, (await first).How);
    }

    [Theory(Timeout = 20000)]
    [InlineData("names a controller")]
    [InlineData("names none")]
    public async Task TheLimit_ADiscoveryUnderWayForTheWholeWindow_IsWaitedForByNoOne_AndNoOtherIsBegunUntilItReturns(string whenItReturns)
    {
        var clock = new D7Clock();
        var limit = new ForcedRediscoveryLimit(TimeSpan.FromSeconds(60));
        using var underWay = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        var first = Task.Run(() => limit.Rediscover(
            "contoso.test", clock,
            _ =>
            {
                underWay.Set();
                letGo.Wait(TimeSpan.FromSeconds(15), CancellationToken.None);
                return whenItReturns == "names a controller"
                    ? new LocatedController(Dc2, StandInDomain.Dns, null, null)
                    : new LocatedController(null, null, "none", null);
            },
            CancellationToken.None), Ct);
        Assert.True(underWay.Wait(TimeSpan.FromSeconds(10), Ct), "The first discovery never began.");

        // A caller that comes while it is under way waits for it - until it has been under way for the whole window.
        var asked = 0;
        LocatedController Locate(bool force)
        {
            Interlocked.Increment(ref asked);
            return new LocatedController(Account2, StandInDomain.Dns, null, null);
        }

        (LocatedController Answer, Rediscovery How)? waited = null;
        var waiter = new Thread(() => waited = limit.Rediscover("contoso.test", clock, Locate, CancellationToken.None))
        {
            IsBackground = true,
        };
        var timers = clock.TimerCount;
        waiter.Start();
        await WaitUntil(() => clock.TimerCount > timers, "the second caller is waiting");
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(waiter.Join(TimeSpan.FromMilliseconds(300)), "The caller stopped waiting before the window was up.");
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)), "The caller went on waiting for a discovery under way for the whole window.");
        Assert.Equal(Rediscovery.Stalled, waited!.Value.How);
        Assert.Null(waited.Value.Answer.Host);

        // A caller that comes later is not made to wait at all, and begins no discovery of its own.
        var later = limit.Rediscover("contoso.test", clock, Locate, Ct);
        Assert.Equal(Rediscovery.Stalled, later.How);
        Assert.Null(later.Answer.Host);
        Assert.Equal(0, asked);

        // Its command returns at last. One that named a controller starts the window then; one that named none
        // leaves the next caller to force its own.
        letGo.Set();
        Assert.Equal(Rediscovery.Forced, (await first).How);
        var next = limit.Rediscover("contoso.test", clock, Locate, Ct);
        Assert.Equal(whenItReturns == "names a controller" ? Rediscovery.Unforced : Rediscovery.Forced, next.How);
        Assert.Equal(1, asked);
    }

    // ------------------------------------------------------------------ time: slowness and silence are not evidence

    [Fact(Timeout = 30000)]
    public async Task AFirstControllerSilentToTheBound_IsTheOnlyOneAsked_NothingIsRediscovered_AndTheNextReadAsksItAgain()
    {
        var (domain, dc1, _) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var directory = Create(domain, log, clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var sessionsBefore = domain.Sessions.Count;
        var discoveriesBefore = domain.Discoveries.Count;

        // It neither answers nor refuses - and a controller in that state does not answer a fresh discovery either,
        // so a forced one would replace it.
        dc1.Hangs = true;
        dc1.AnswersLocator = false;
        var report = new MembershipReadReport();
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, report, bound.Token);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the first controller.");

        // Fifty-nine seconds of silence: still the one attempt, on the one controller.
        clock.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(100, Ct);
        Assert.False(read.IsCompleted);
        var sessions = domain.Sessions.Skip(sessionsBefore).ToList();
        Assert.Single(sessions);
        Assert.False(sessions[0].StopRequested, "The first attempt was asked to stop before the read's time was up.");

        // The caller's time is up. The read ends as the caller's cancel, which the re-check counts as one failed read.
        await bound.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(sessions[0].StopRequested, "The command still running on the first controller was not asked to stop.");
        await WaitUntil(() => sessions[0].Disposed, "the session is closed");
        await WaitUntil(() => directory.FreeSlots == OperatorMembershipDirectory.MaxConcurrentLookups, "the read's slot is given back");

        Assert.Single(domain.Sessions.Skip(sessionsBefore));
        Assert.Equal($"Asked: {Dc1} for the account, which had not answered yet.", report.Describe());
        Assert.All(domain.Discoveries.Skip(discoveriesBefore), discovery => Assert.False(discovery.Forced));
        Assert.Equal(Dc1, domain.Cached);
        Assert.Empty(log.At(LogLevel.Warning));

        // The next read asks the controller Windows still remembers, and nothing is forced then either.
        using var next = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var hanging = domain.Hanging;
        var again = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, next.Token);
        await WaitUntil(() => domain.Hanging > hanging, "the next read is waiting on its controller");
        clock.Advance(TimeSpan.FromSeconds(59));
        await next.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => again.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.Equal(Dc1, domain.AccountReadServers[^1]);
        Assert.All(domain.Discoveries.Skip(discoveriesBefore), discovery => Assert.False(discovery.Forced));
        Assert.Equal(Dc1, domain.Cached);
    }

    [Theory(Timeout = 30000)]
    [InlineData("no such account")]
    [InlineData("the account disabled")]
    [InlineData("a smaller membership")]
    public async Task AFirstControllerThatIsSlow_AndAnswersAChangeAtFiftySeconds_IsBelieved_AndNoSecondIsAsked(string firstAnswers)
    {
        var (domain, dc1, _) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var directory = Create(domain, log, clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var routeLookups = domain.Calls.Count(c => c.Command == "Get-ADRootDSE");
        var discoveriesBefore = domain.Discoveries.Count;
        var sessionsBefore = domain.Sessions.Count;

        // The change has reached the first controller and not the second, which still holds the account as it was.
        switch (firstAnswers)
        {
            case "no such account":
                dc1.Accounts.Remove(OperatorSid);
                break;
            case "the account disabled":
                dc1.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: false, [GroupA, DomainUsers]);
                break;
            default:
                dc1.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: true, [DomainUsers]);
                break;
        }

        // The first is slow, not silent; a fresh discovery would name the second, which still says "member".
        dc1.Slow = true;
        dc1.AnswersLocator = false;
        var report = new MembershipReadReport();

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, report, Ct);
        await WaitUntil(() => domain.Hanging == 1, "the first controller is being waited for");
        clock.Advance(TimeSpan.FromSeconds(50));
        await Task.Delay(100, Ct);
        Assert.False(read.IsCompleted);
        Assert.Single(domain.Sessions.Skip(sessionsBefore));

        // The first answers at fifty seconds. What it says is the read's result.
        dc1.LetGo();

        if (firstAnswers == "no such account")
        {
            var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(() => read.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Equal(
                $"Asked: {Dc1} for the account, which answered with a failure. "
                + $"{Dc1} answered: The directory lookup for the signed-in account failed: Cannot find an object with identity: '{OperatorSid}' under: 'DC=contoso,DC=test'.",
                ex.Message);

            // A failed read, as any other: the route is forgotten, and the next read finds the domain again.
            StandInDomain.BringUp(dc1);
            dc1.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: true, [GroupA, DomainUsers]);
            await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
            Assert.Equal(routeLookups + 1, domain.Calls.Count(c => c.Command == "Get-ADRootDSE"));
        }
        else
        {
            var membership = await read.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal(firstAnswers != "the account disabled", membership.AccountEnabled);
            // A disabled account is the read's answer from the lookup by SID: its groups are not read.
            var groups = firstAnswers == "the account disabled" ? Array.Empty<string>() : new[] { DomainUsers };
            Assert.Equal(groups.Order(), membership.GroupSids.Order());
        }

        // No second controller was asked, nothing was rediscovered, and what Windows remembers is as it was. (After
        // "no such account" the test makes one more read of its own, in a session of its own.)
        Assert.Equal(firstAnswers == "no such account" ? 2 : 1, domain.Sessions.Count - sessionsBefore);
        Assert.All(domain.AccountReadServers, server => Assert.Equal(Dc1, server));
        Assert.All(domain.Discoveries.Skip(discoveriesBefore), discovery => Assert.False(discovery.Forced));
        Assert.Equal(Dc1, domain.Cached);
        Assert.DoesNotContain(log.Lines, line => line.Message.Contains("second domain controller", StringComparison.Ordinal));
    }

    [Theory(Timeout = 30000)]
    [InlineData(35)]
    [InlineData(55)]
    public async Task AFirstControllerThatIsSlow_AndAnswersAMembershipLate_IsTheReadsAnswer_WithNoSecondControllerAndNoRediscovery(int seconds)
    {
        var (domain, dc1, _) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var directory = Create(domain, log, clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var discoveriesBefore = domain.Discoveries.Count;
        var sessionsBefore = domain.Sessions.Count;
        dc1.Slow = true;
        dc1.AnswersLocator = false;

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        await WaitUntil(() => domain.Hanging == 1, "the controller is being waited for");
        clock.Advance(TimeSpan.FromSeconds(seconds));
        await Task.Delay(100, Ct);
        Assert.False(read.IsCompleted);

        dc1.LetGo();
        var membership = await read.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Single(domain.Sessions.Skip(sessionsBefore));
        Assert.All(domain.AccountReadServers, server => Assert.Equal(Dc1, server));
        Assert.All(domain.Discoveries.Skip(discoveriesBefore), discovery => Assert.False(discovery.Forced));
        Assert.Equal(Dc1, domain.Cached);
        Assert.Empty(log.At(LogLevel.Warning));
    }

    [Theory(Timeout = 30000)]
    [InlineData(2)]
    [InlineData(50)]
    public async Task AFirstControllerWhoseCallFailsAsServerDown_HasASecondAskedInWhatIsLeft_WhoseAnswerIsTheReads(int seconds)
    {
        var (domain, dc1, _) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var directory = Create(domain, log, clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Discoveries.Count;
        var sessionsBefore = domain.Sessions.Count;

        // The first takes a while to say that it cannot be contacted.
        StandInDomain.TakeDown(dc1);
        dc1.Slow = true;

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        await WaitUntil(() => domain.Hanging == 1, "the first controller is being waited for");
        clock.Advance(TimeSpan.FromSeconds(seconds));
        await Task.Delay(50, Ct);
        Assert.Single(domain.Sessions.Skip(sessionsBefore));

        // Its call fails as a server that cannot be contacted: only now is a second controller sought, and its answer
        // is the read's. Nothing is charged.
        dc1.LetGo();
        var membership = await read.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal([false, true], domain.Discoveries.Skip(before).Select(d => d.Forced));
        Assert.Equal(2, domain.Sessions.Count - sessionsBefore);
        Assert.Equal(Dc2, domain.AccountReadServers[^1]);
        Assert.Contains(
            $"domain controller {Dc1}, asked for the account, did not answer (ADServerDownException); a second domain controller is asked",
            Assert.Single(log.At(LogLevel.Warning)), StringComparison.Ordinal);
        Assert.Contains(
            log.At(LogLevel.Information),
            line => line.Contains($"{Dc1} did not answer and domain controller {Dc2} answered", StringComparison.Ordinal));
    }

    [Fact(Timeout = 30000)]
    public async Task AReadThatWaitedForAnotherReadsDiscoveryToItsLimit_SaysTheLimitWasReached_NotThatItDidNotWait()
    {
        var (domain, dc1, _) = TwoControllers();
        var clock = new D7Clock();
        var directory = Create(domain, clock: clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        StandInDomain.TakeDown(dc1);

        // One read's forced discovery is held.
        using var underWay = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        domain.OnCommand = call =>
        {
            if (call.Forced)
            {
                underWay.Set();
                goOn.Wait(TimeSpan.FromSeconds(15), CancellationToken.None);
            }
        };
        var first = Task.Run(() => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct), Ct);
        Assert.True(underWay.Wait(TimeSpan.FromSeconds(10), Ct), "The first read's forced discovery never began.");

        try
        {
            // Another read finds the same controller down and waits for that discovery, for the whole 60 seconds.
            var timers = clock.TimerCount;
            var second = Task.Run(() => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct), Ct);
            await WaitUntil(() => clock.TimerCount > timers, "the second read is waiting for the discovery");
            clock.Advance(OperatorMembershipDirectory.RediscoveryWindow);

            var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(() => second.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Contains(
                $"The pending discovery of a domain controller for {StandInDomain.Dns} did not return within 60 seconds, "
                + "so this read obtained no second domain controller.",
                ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("not waited for", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("available", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            goOn.Set();
        }

        await first.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact(Timeout = 30000)]
    public async Task ALocatorThatDoesNotReturn_IsWaitedFor_AndNothingElseIsAskedOrRediscovered()
    {
        var (domain, _, _) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var directory = Create(domain, log, clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Discoveries.Count;
        var sessionsBefore = domain.Sessions.Count;

        // It is the locator that does not return: no controller was asked, so none has failed to answer.
        domain.HangingDiscoveries = 1;
        var report = new MembershipReadReport();
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, report, bound.Token);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the locator.");
        clock.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(100, Ct);
        Assert.False(read.IsCompleted);

        await bound.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.Single(domain.Sessions.Skip(sessionsBefore));
        Assert.Equal([false], domain.Discoveries.Skip(before).Select(d => d.Forced));
        Assert.Equal("No domain controller had been asked.", report.Describe());
        Assert.Empty(log.At(LogLevel.Warning));
    }

    [Fact(Timeout = 30000)]
    public async Task AnAttemptWhoseCommandNeverReturns_IsNotWaitedForWhenTheReadEnds_AndHoldsTheReadsSlotUntilItDoesReturn()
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
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, bound.Token);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the first controller.");

        // The caller's time is up. The read ends there although its attempt is still where it was.
        await bound.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        var sessions = domain.Sessions.Skip(sessionsBefore).ToList();
        Assert.Single(sessions);
        var abandoned = workers.Tasks[1];
        Assert.True(sessions[0].StopRequested, "The abandoned attempt was not asked to stop.");
        Assert.False(abandoned.IsCompleted, "The abandoned attempt's worker ended although its command had not returned.");
        Assert.False(sessions[0].Disposed, "A session was closed under a command that was still running in it.");

        // The abandoned attempt's worker and session still hold the read's slot, so such attempts cannot pile up.
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups - 1, directory.FreeSlots);

        // When the command does return, its worker closes its session and the slot is given back.
        domain.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(sessions[0].Disposed, "The abandoned attempt's session was left open.");
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups, directory.FreeSlots);
    }

    [Fact(Timeout = 30000)]
    public async Task WhenTheSecondAttemptsCommandNeverReturns_TheReadStillEndsAtItsCallersBound_AsACancel_AndLeavesOneSlotHeld()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var clock = new D7Clock();
        var workers = new RecordingScheduler();
        var directory = new OperatorMembershipDirectory(domain.OpenSession, _ => null) { Clock = clock, WorkerScheduler = workers };
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var sessionsBefore = domain.Sessions.Count;

        // The first cannot be contacted; the second, asked for that reason, never returns.
        StandInDomain.TakeDown(dc1);
        dc2.Hangs = dc2.NeverReturns = true;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, bound.Token);
        await WaitUntil(() => domain.Hanging == 1, "the second attempt is waiting on its controller");
        Assert.False(read.IsCompleted);

        // The caller's bound runs out: the read ends there, as the caller's cancel and as nothing else.
        await bound.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // Two attempts, one after the other, no third; the first had ended; one slot held.
        var sessions = domain.Sessions.Skip(sessionsBefore).ToList();
        Assert.Equal(2, sessions.Count);
        Assert.True(workers.Tasks[1].IsCompleted, "The first attempt was still running when the second began.");
        Assert.True(sessions[1].StopRequested, "The second attempt was not asked to stop.");
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups - 1, directory.FreeSlots);

        domain.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workers.Tasks[2].WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.All(sessions, session => Assert.True(session.Disposed, "A session was left open."));
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups, directory.FreeSlots);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InASecondAttempt_ADomainTheLocatorNamesNoneFor_IsAskedByItsOwnName_OnlyWhereItIsKnownToBeAnotherDomain(bool locatorNamesItsDomain)
    {
        // The route's controller, of the host's own domain, cannot be contacted; another answers the route. For the
        // account's domain - located for the first time in this read - the locator names none.
        var (domain, r1, _, _, _) = TwoDomains();
        domain.LocatorNamesItsDomain = locatorNamesItsDomain;
        StandInDomain.TakeDown(r1);
        domain.OnCommand = call => domain.LocatorFailure =
            call.Command == "Get-ADDomainController" && call.DomainName == StandInDomain.Dns ? StandInDomain.NoneFound : null;
        var log = new RecordingLog();
        var read = Create(domain, log).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        if (locatorNamesItsDomain)
        {
            // The controller that did not answer is of another domain, and the locator said so: Windows cannot pick
            // it for this one, so the account is asked by the domain's own name, as in a first attempt.
            var membership = await read;
            Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
            Assert.Equal([StandInDomain.Dns, StandInDomain.Dns], domain.AccountReadServers);
            Assert.Contains(
                log.At(LogLevel.Warning),
                line => line.Contains($"no domain controller of {StandInDomain.Dns} could be located", StringComparison.Ordinal)
                    && line.Contains("the domain's own name is asked", StringComparison.Ordinal));
        }
        else
        {
            // Nothing says which domain the controller that did not answer is of. The account's domain may be its
            // domain, so its own name is not asked - and the text does not say the locator was asked "again" for it.
            var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(() => read);
            Assert.EndsWith(
                $"The locator named no domain controller of {StandInDomain.Dns} ({StandInDomain.NoneFound.TrimEnd('.')}), "
                + $"and {StandInDomain.Dns} is not known to be another domain than that of {Route1}, which had not answered: "
                + "its own name, where Windows could pick the same domain controller, was not asked.",
                ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(domain.Calls, c => c.Command == "Get-ADUser");
        }

        // Either way only the host's own domain was discovered again.
        Assert.Equal([(null, true)], domain.Discoveries.Where(d => d.Forced).Select(d => (d.DomainName, d.Forced)));
    }

    [Fact(Timeout = 30000)]
    public async Task TheRouteAReadHasOnceHad_StandsForItsSecondAttempt_WhateverAnotherReadsFailureForgetsMeanwhile()
    {
        var (domain, dc1, _) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        StandInDomain.TakeDown(dc1);

        // The read is held between its two attempts: at the forced discovery its second attempt begins with.
        using var between = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var held = false;
        domain.OnCommand = call =>
        {
            if (!call.Forced || held)
                return;

            held = true;
            between.Set();
            goOn.Wait(TimeSpan.FromSeconds(15), CancellationToken.None);
        };
        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.True(between.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached its second attempt.");

        // Meanwhile another read of the same domain fails on a controller's answer, and the shared route is forgotten.
        domain.Cached = Dc2;
        await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(DomainSid + "-9999", StandInDomain.NetBios, Ct));
        domain.Cached = Dc1;
        var routeLookups = domain.Calls.Count(c => c.Command == "Get-ADRootDSE");
        goOn.Set();

        // The read has not lost its route: its second attempt goes straight to the account, on the controller its one
        // forced discovery named.
        var membership = await read.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal(routeLookups, domain.Calls.Count(c => c.Command == "Get-ADRootDSE"));
        Assert.Single(domain.Discoveries, d => d.Forced);
    }

    // ------------------------------------------------------------------ an attempt that outlives its read

    [Theory(Timeout = 30000)]
    [InlineData("the first", "a membership")]
    [InlineData("the first", "no such account")]
    [InlineData("the second", "a membership")]
    [InlineData("the second", "no such account")]
    public async Task AnAttemptThatOutlivesItsRead_AndThenReturnsAnAnswer_ChangesNothing(string outlived, string laterAnswer)
    {
        // Nothing is known of the account's domain yet, so the attempt that outlives its read has the route to learn.
        var (domain, dc1, dc2) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var workers = new RecordingScheduler();
        var directory = new OperatorMembershipDirectory(domain.OpenSession, _ => null, log) { Clock = clock, WorkerScheduler = workers };

        // The one that outlives the read is slow: it answers only when it is let go, whatever its session has been
        // told. For the second to be asked, a call to the first fails as a server that cannot be contacted.
        StandInDomain.Controller late;
        if (outlived == "the first")
        {
            dc1.Slow = true;
            late = dc1;
        }
        else
        {
            StandInDomain.TakeDown(dc1);
            dc2.Slow = true;
            late = dc2;
        }

        var report = new MembershipReadReport();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, report, caller.Token);
        await WaitUntil(() => domain.Hanging == 1, "the slow controller is being waited for");

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        var outliving = workers.Tasks[^1];

        // The read is over. The attempt it left running is where it was, and holds the read's slot.
        Assert.False(outliving.IsCompleted, "The attempt ended although its command had not returned.");
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups - 1, directory.FreeSlots);
        var said = report.Describe();
        var asks = report.Asks;
        var lines = log.Lines.Count;

        // Its command returns at last, with an answer.
        if (laterAnswer == "no such account")
            late.Accounts.Remove(OperatorSid);
        late.LetGo();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => outliving.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // Nothing took anything from it: not the report, not the log and not the route. Its session is closed, and
        // the slot is back.
        Assert.Equal(said, report.Describe());
        Assert.Equal(asks, report.Asks);
        Assert.Equal(lines, log.Lines.Count);
        Assert.All(domain.Sessions, session => Assert.True(session.Disposed, "A session was left open."));
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups, directory.FreeSlots);

        var routeLookups = domain.Calls.Count(c => c.Command == "Get-ADRootDSE");
        StandInDomain.BringUp(dc1);
        late.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: true, [GroupA, DomainUsers]);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.Equal(routeLookups + 1, domain.Calls.Count(c => c.Command == "Get-ADRootDSE"));
    }

    // ------------------------------------------------------------------ two reads, one forced discovery

    [Fact(Timeout = 30000)]
    public async Task TwoReadsWhoseControllerDidNotAnswer_ShareOneForcedDiscovery_AndTheSecondAsksTheLocatorNothingMeanwhile()
    {
        var (domain, dc1, _) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var directory = Create(domain, log, clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        StandInDomain.TakeDown(dc1);

        // The first read's forced discovery is held where it has not yet refreshed what Windows remembers.
        using var underWay = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        domain.OnCommand = call =>
        {
            if (!call.Forced)
                return;

            underWay.Set();
            letGo.Wait(TimeSpan.FromSeconds(15), CancellationToken.None);
        };
        var first = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.True(underWay.Wait(TimeSpan.FromSeconds(10), Ct), "The first read's forced discovery never began.");

        // A second read finds the same controller not answering, and needs the same discovery. Asked unforced now,
        // the locator would hand it the controller that is being replaced.
        var sessionsBefore = domain.Sessions.Count;
        var second = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        await WaitUntil(
            () => domain.Sessions.Count == sessionsBefore + 2
                && domain.Sessions[^1].OpenedOn.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin),
            "the second read is waiting for the discovery under way");
        var waiting = domain.Sessions[^1];
        Assert.DoesNotContain(domain.Calls, c => c.Session == waiting.Id);
        Assert.False(second.IsCompleted);

        letGo.Set();
        var answers = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // One forced discovery served both. The second read asked the locator nothing in its second attempt: it was
        // handed the controller the first read's discovery named, and asked that.
        Assert.All(answers, membership => Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order()));
        Assert.Single(domain.Discoveries, d => d.Forced);
        var asked = domain.Calls.Where(c => c.Session == waiting.Id).ToList();
        Assert.Equal(["Get-ADUser", "Get-ADUser"], asked.Select(c => c.Command));
        Assert.All(asked, call => Assert.Equal(Dc2, call.Server));
        Assert.Contains(
            log.At(LogLevel.Information),
            line => line.Contains("another read was already having Windows discover another domain controller", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ every slot held

    [Fact(Timeout = 30000)]
    public async Task WhenEverySlotIsHeld_AReadGivenUpWhileItWaitsForOne_SaysSo_InItsReportAndInOneWarning()
    {
        var (domain, dc1, _) = TwoControllers();
        var clock = new D7Clock();
        var log = new RecordingLog();
        var directory = Create(domain, log, clock);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        // Four reads whose command never returns, each given up by its caller: every slot stays held.
        dc1.Hangs = dc1.NeverReturns = true;
        using var givenUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var stuck = Enumerable.Range(0, OperatorMembershipDirectory.MaxConcurrentLookups)
            .Select(_ => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, givenUp.Token))
            .ToList();
        await WaitUntil(() => domain.Hanging == OperatorMembershipDirectory.MaxConcurrentLookups, "every slot's command is hanging");
        await givenUp.CancelAsync();
        foreach (var read in stuck)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(0, directory.FreeSlots);
        Assert.Empty(log.At(LogLevel.Warning));

        // Two hundred seconds later a read waits for a slot until its caller's time is up.
        clock.Advance(TimeSpan.FromSeconds(200));
        var callsBefore = domain.Calls.Count;
        var report = new MembershipReadReport();
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, report, bound.Token);
        Assert.False(waiting.IsCompleted);

        // While it waits its report already says what for, so a caller whose time runs out reads the cause whenever
        // it looks - and the age of the oldest slot is the age at that moment.
        const string why = "the read was still waiting for one of the 4 membership-read slots: 4 were held by earlier reads, the oldest for";
        Assert.True(report.Begun);
        Assert.Equal($"No domain controller had been asked, because {why} 200 seconds.", report.Describe());
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal($"No domain controller had been asked, because {why} 260 seconds.", report.Describe());

        await bound.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // It asked nothing, and one warning says why.
        Assert.Equal(callsBefore, domain.Calls.Count);
        Assert.Equal($"No domain controller had been asked, because {why} 260 seconds.", report.Describe());
        Assert.Contains(
            $"given up before it began, because {why} 260 seconds.",
            Assert.Single(log.At(LogLevel.Warning)), StringComparison.Ordinal);

        // When the commands do return, the slots are given back.
        domain.Release();
        await WaitUntil(() => directory.FreeSlots == OperatorMembershipDirectory.MaxConcurrentLookups, "every slot is given back");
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

        var reached = await HeldAtItsCommand_TheCallersCancelCancelsItsToken(domain, ordinal, command);

        Assert.Equal(1, reached.Session);
    }

    [Theory(Timeout = 20000)]
    [InlineData(3, "Get-ADDomainController")]
    [InlineData(4, "Get-ADRootDSE")]
    [InlineData(5, "Get-ADObject")]
    [InlineData(6, "Get-ADDomainController")]
    [InlineData(7, "Get-ADUser")]
    [InlineData(8, "Get-ADUser")]
    public async Task EveryCommandOfTheSecondAttempt_RunsUnderATokenTheCallersCancelCancels(int ordinal, string command)
    {
        // The controller asked for the route cannot be contacted, and the locator does not say its controller's
        // domain. The first attempt is two commands: a discovery and one route lookup. The second, in a session of
        // its own, is six: the forced discovery, the two route lookups, a discovery for the account's domain and the
        // two reads of the account. The one under test is held where it arrives.
        var (domain, dc1, _) = TwoControllers();
        domain.LocatorNamesItsDomain = false;
        StandInDomain.TakeDown(dc1);

        var reached = await HeldAtItsCommand_TheCallersCancelCancelsItsToken(domain, ordinal, command);

        Assert.Equal(2, reached.Session);
        Assert.Equal(ordinal == 3, reached.Forced);
    }

    // Holds the read at its ordinal-th command, cancels the caller's source there, and sees the command's own token
    // cancelled by it; then lets the command go, and sees the read end as cancelled with no command after it.
    private static async Task<StandInDomain.Call> HeldAtItsCommand_TheCallersCancelCancelsItsToken(
        StandInDomain domain, int ordinal, string command)
    {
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
        return reached!;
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

    [Fact]
    public void TheReadsReport_SaysAFailureOfNoRecognisedKindIsTakenAsTheControllersAnswer()
    {
        var report = new MembershipReadReport();
        var ask = report.Asking(Dc1, MembershipAskPurpose.Account);
        report.Settle(ask, MembershipAskState.TakenAsAnswer);

        Assert.Equal($"Asked: {Dc1} for the account, whose failure is taken as its answer.", report.Describe());
    }

    [Fact]
    public void TheReadsReport_SaysWhatAReadThatHasNotStartedIsWaitingFor_AsThingsStandWhenItIsAsked_UntilTheReadStarts()
    {
        var report = new MembershipReadReport();
        var seconds = 10;

        report.Waiting(() => $"the read was still waiting, for {seconds} seconds");

        // The directory has the read, so the report has begun; and the words are made when they are asked for.
        Assert.True(report.Begun);
        Assert.Equal("No domain controller had been asked, because the read was still waiting, for 10 seconds.", report.Describe());
        seconds = 25;
        Assert.Equal("No domain controller had been asked, because the read was still waiting, for 25 seconds.", report.Describe());

        // Once the read starts it is waiting for nothing.
        report.Begin();
        Assert.Equal("No domain controller had been asked.", report.Describe());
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
