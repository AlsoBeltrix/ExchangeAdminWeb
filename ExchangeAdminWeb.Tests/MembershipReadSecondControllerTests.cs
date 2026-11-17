using System.Collections;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The membership read behind the session re-check asks one located domain controller by name, and a read that
/// fails is asked once more, at once, of a different one before it fails.
/// </summary>
/// <remarks>
/// Every answer comes from <see cref="StandInDomain"/>: controllers that answer, fail or hang, behind a locator that
/// hands out its cached controller until it is told to discover again. No runspace is opened and no directory is
/// reached.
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

    // ------------------------------------------------------------------ which server is asked

    [Fact]
    public async Task EveryStepNamesTheControllerTheLocatorNamed_NeverTheDomain()
    {
        var (domain, _, _) = TwoControllers();

        var membership = await Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());

        // One controller of the host's own domain for the route lookups, then one of the account's domain - the DNS
        // root the forest's partitions name - for the two reads. Neither discovery is forced: nothing has failed.
        var discoveries = domain.Discoveries;
        Assert.Equal(2, discoveries.Count);
        Assert.All(discoveries, discovery =>
        {
            Assert.Equal(true, discovery.Parameters["Discover"]);
            Assert.Equal("ADWS", discovery.Parameters["Service"]);
            Assert.Equal("Stop", discovery.Parameters["ErrorAction"]);
            Assert.False(discovery.Forced);
        });
        Assert.False(discoveries[0].Parameters.ContainsKey("DomainName"));
        Assert.Equal(StandInDomain.Dns, discoveries[1].Parameters["DomainName"]);

        var asked = domain.Calls.Where(c => c.Command != "Get-ADDomainController").ToList();
        Assert.Equal(["Get-ADRootDSE", "Get-ADObject", "Get-ADUser", "Get-ADUser"], asked.Select(c => c.Command));
        Assert.All(asked, call => Assert.Equal(Dc1, call.Server));
    }

    [Fact]
    public async Task WithoutADomain_AControllerOfTheHostsOwnDomainIsLocatedAndNamed()
    {
        var (domain, _, _) = TwoControllers();

        await Create(domain).GetMembershipAsync(OperatorSid, null, Ct);

        var discovery = Assert.Single(domain.Discoveries);
        Assert.False(discovery.Parameters.ContainsKey("DomainName"));
        Assert.DoesNotContain(domain.Calls, c => c.Command == "Get-ADRootDSE");
        Assert.Equal([Dc1, Dc1], domain.AccountReadServers);
    }

    // ------------------------------------------------------------------ the first fails, the second answers

    [Fact]
    public async Task TheFirstControllerFails_TheSecondAnswers_TheReadSucceeds_AndBothAreLogged()
    {
        var (domain, dc1, _) = TwoControllers();
        var log = new RecordingLog();
        var directory = Create(domain, log);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;

        // Down for maintenance, and still what the locator's cache hands out.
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
        Assert.Equal(StandInDomain.Dns, calls[2].Parameters["DomainName"]);
        Assert.Equal([Dc2, Dc2], calls.Skip(3).Select(c => c.Server));

        // The failed attempt names the controller asked and why; the answer names both.
        var warning = Assert.Single(log.At(LogLevel.Warning));
        Assert.Contains(Dc1, warning, StringComparison.Ordinal);
        Assert.Contains(StandInDomain.Unreachable, warning, StringComparison.Ordinal);
        var answered = Assert.Single(log.At(LogLevel.Information));
        Assert.Contains($"{Dc1} failed and domain controller {Dc2} answered", answered, StringComparison.Ordinal);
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

        // A fresh command session per attempt, each disposed.
        var sessions = domain.Sessions.Skip(sessionsBefore).ToList();
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, session => Assert.True(session.Disposed, "An attempt's session was left open."));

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
    public async Task TheControllerOfTheRouteLookupsFails_TheSecondAnswersTheRouteAndTheRead()
    {
        // Nothing is cached yet, so the first step is the route lookup - and its controller is the one that is down.
        var (domain, dc1, _) = TwoControllers();
        StandInDomain.TakeDown(dc1);

        var membership = await Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal([Dc1, Dc2], domain.Calls.Where(c => c.Command == "Get-ADRootDSE").Select(c => c.Server));
        Assert.Equal([Dc2], domain.Calls.Where(c => c.Command == "Get-ADObject").Select(c => c.Server));
        Assert.Equal([Dc2, Dc2], domain.AccountReadServers);
        Assert.Equal([false, true, true], domain.Discoveries.Select(d => d.Forced));
    }

    [Fact]
    public async Task TwoControllersThatDisagree_TheAnswerIsTheOneOfTheReadThatSucceeded()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        // The removal has reached dc2 and not dc1; dc1 is the one that fails.
        dc2.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: true, [GroupB, DomainUsers]);
        StandInDomain.TakeDown(dc1);

        var membership = await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);

        Assert.Equal(new[] { DomainUsers, GroupB }.Order(), membership.GroupSids.Order());
    }

    // ------------------------------------------------------------------ both fail

    [Fact]
    public async Task BothControllersFail_TheReadFailsOnce_NamingBoth_AndForgetsTheRoute()
    {
        var (domain, dc1, dc2) = TwoControllers();
        var log = new RecordingLog();
        var directory = Create(domain, log);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;
        var sessionsBefore = domain.Sessions.Count;

        StandInDomain.TakeDown(dc1);
        dc2.Failure = "The server is not operational.";

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.StartsWith("2 domain controllers were asked and both failed.", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"First: {Dc1}: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains(StandInDomain.Unreachable, ex.Message, StringComparison.Ordinal);
        Assert.Contains($"Then: {Dc2}: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains("The server is not operational.", ex.Message, StringComparison.Ordinal);

        // Two attempts and no more: one read of each controller, and never the domain's own name.
        Assert.Equal(2, domain.Sessions.Count - sessionsBefore);
        Assert.Equal([Dc1, Dc2], domain.Calls.Skip(before).Where(c => c.Command == "Get-ADUser").Select(c => c.Server));

        // Each failed attempt is logged with its controller and its reason.
        var warnings = log.At(LogLevel.Warning);
        Assert.Equal(2, warnings.Count);
        Assert.Contains(Dc1, warnings[0], StringComparison.Ordinal);
        Assert.Contains(Dc2, warnings[1], StringComparison.Ordinal);
        Assert.Contains("The server is not operational.", warnings[1], StringComparison.Ordinal);
        Assert.Empty(log.At(LogLevel.Information));

        // As after any failed read, the next one finds the domain again.
        StandInDomain.BringUp(dc1);
        dc2.Failure = null;
        var routeLookups = domain.Calls.Count(c => c.Command == "Get-ADRootDSE");
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        Assert.Equal(routeLookups + 1, domain.Calls.Count(c => c.Command == "Get-ADRootDSE"));
    }

    [Fact]
    public async Task TheLocatorNamesTheFailedControllerAgain_ItIsNotAskedASecondTime()
    {
        var (domain, dc1, _) = TwoControllers();
        var directory = Create(domain);
        await directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct);
        var before = domain.Calls.Count;

        // Its reads fail, yet it still answers a fresh discovery - so the locator, told to look again, names it again.
        dc1.Failure = "The operation returned because the timeout limit was exceeded.";

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.StartsWith("1 domain controller was asked and failed.", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"named {Dc1}, the domain controller that had just failed, so no other was asked", ex.Message, StringComparison.Ordinal);

        var calls = domain.Calls.Skip(before).ToList();
        Assert.Equal(["Get-ADDomainController", "Get-ADUser", "Get-ADDomainController"], calls.Select(c => c.Command));
        Assert.True(calls[2].Forced);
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

        // Discovery was tried twice, the second time afresh; then the read as it was made before: the route lookups
        // with no server, the account's reads against the domain's name - or, with no domain, against none.
        Assert.Equal([false, true], domain.Discoveries.Select(d => d.Forced));
        var asked = domain.Calls.Where(c => c.Command != "Get-ADDomainController").ToList();
        if (netBiosDomain is null)
        {
            Assert.Equal(["Get-ADUser", "Get-ADUser"], asked.Select(c => c.Command));
            Assert.All(asked, call => Assert.Null(call.Server));
        }
        else
        {
            Assert.Equal(["Get-ADRootDSE", "Get-ADObject", "Get-ADUser", "Get-ADUser"], asked.Select(c => c.Command));
            Assert.Equal([null, null, StandInDomain.Dns, StandInDomain.Dns], asked.Select(c => c.Server));
        }

        var warnings = log.At(LogLevel.Warning);
        Assert.Equal(3, warnings.Count);
        Assert.Contains(StandInDomain.NoneFound, warnings[0], StringComparison.Ordinal);
        Assert.Contains("the domain's own name is asked, where Windows picks the controller", warnings[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoControllerCanBeLocated_AndTheDomainsOwnNameFailsToo_IsOneFailure()
    {
        var (domain, dc1, _) = TwoControllers();
        domain.LocatorFailure = StandInDomain.NoneFound;
        dc1.Failure = StandInDomain.Unreachable;

        var ex = await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, Ct));

        Assert.StartsWith("No domain controller could be located.", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Last, by the domain's own name: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains(StandInDomain.Unreachable, ex.Message, StringComparison.Ordinal);
        Assert.Equal(3, domain.Sessions.Count);
        Assert.All(domain.Sessions, session => Assert.True(session.Disposed));
    }

    [Fact]
    public async Task TheFirstDiscoveryFails_TheSecondNamesAController_ItIsAsked()
    {
        // The locator can name no controller the first time it is asked, and can the second.
        var (domain, _, _) = TwoControllers();
        domain.LocatorFailure = StandInDomain.NoneFound;
        domain.FailingDiscoveries = 1;
        var log = new RecordingLog();

        var membership = await Create(domain, log).GetMembershipAsync(OperatorSid, null, Ct);

        Assert.Equal(new[] { DomainUsers, GroupA }.Order(), membership.GroupSids.Order());
        Assert.Equal([false, true], domain.Discoveries.Select(d => d.Forced));

        // The controller the second discovery named is asked by name; the domain's own name is not needed.
        Assert.Equal([Dc1, Dc1], domain.AccountReadServers);
        Assert.Contains(StandInDomain.NoneFound, Assert.Single(log.At(LogLevel.Warning)), StringComparison.Ordinal);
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
        Assert.True(SpinWait.SpinUntil(() => session.Disposed, TimeSpan.FromSeconds(10)), "The session was left open.");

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

        // The worker itself ends as cancelled, whatever the stopped command ended with: the second controller did not
        // fail, the read was given up. Both sessions are closed by then, and nothing was asked after the cancel.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workers.Tasks[1]);
        var sessions = domain.Sessions.Skip(sessionsBefore).ToList();
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, session => Assert.True(session.Disposed, "An attempt's session was left open."));
        Assert.True(sessions[1].StopRequested, "The running command was not stopped.");
        Assert.DoesNotContain(domain.Calls, c => c.Server == StandInDomain.Dns);

        // Only the first controller is said to have failed.
        Assert.Contains(Dc1, Assert.Single(log.At(LogLevel.Warning)), StringComparison.Ordinal);

        // And the domain's route, a fact about the forest, is still known: the next read does not look it up again.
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

        // Nothing is cached, so the command that hangs is the first route lookup.
        var read = directory.GetMembershipAsync(OperatorSid, StandInDomain.NetBios, caller.Token);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The route lookup never started.");
        Assert.Equal("Get-ADRootDSE", domain.Calls[^1].Command);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);

        // The worker itself ends as cancelled: nothing below it turned the cancel into a directory failure, which the
        // re-check would count, and nothing was retried on another controller.
        var worker = Assert.Single(workers.Tasks);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        var session = Assert.Single(domain.Sessions);
        Assert.True(session.StopRequested, "The route lookup was not stopped.");
        Assert.True(session.Disposed, "The session was left open.");
        Assert.Single(domain.Discoveries);
    }

    [Fact(Timeout = 20000)]
    public async Task ARouteLookupTheCancelOvertook_IsNotCachedAsTheDomainsAnswer()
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

    [Fact]
    public async Task EveryCommandOfTheRead_TheDiscoveryAndTheRouteLookupsIncluded_TakesTheCallersToken()
    {
        var (domain, _, _) = TwoControllers();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await Create(domain).GetMembershipAsync(OperatorSid, StandInDomain.NetBios, caller.Token);

        // The stand-in refuses the overload that cannot be stopped, so reaching here means none used it.
        Assert.Equal(6, domain.Calls.Count);
        Assert.All(domain.Calls, call => Assert.Equal(caller.Token, call.Token));
    }

    // ------------------------------------------------------------------ what a read says of itself while it runs

    [Fact]
    public void TheReadsReport_CountsEachAttempt_AndListsEachControllerOnce_InTheOrderFirstAsked()
    {
        var report = new MembershipReadReport();
        Assert.Equal(0, report.Attempts);
        Assert.Empty(report.ControllersAsked);

        // One attempt asks its controller for the route and again for the account; the next asks another.
        report.AttemptStarted();
        report.Asking(Dc1);
        report.Asking(Dc1.ToUpperInvariant());
        report.AttemptStarted();
        report.Asking(Dc2);

        Assert.Equal(2, report.Attempts);
        Assert.Equal([Dc1, Dc2], report.ControllersAsked);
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
    [InlineData("an error record")]
    [InlineData("a throw")]
    [InlineData("no controller")]
    public void TheLocator_ThatCannotNameAController_SaysWhy_AndNeverHandsBackTheDomain(string shape)
    {
        var commands = new ScriptedLocator(shape switch
        {
            "an error record" => () => DirectoryCommandOutcome.Failure("The server is not operational."),
            "a throw" => () => throw new InvalidOperationException("The server is not operational."),
            _ => () => DirectoryCommandOutcome.Success(),
        });

        var (host, error) = DomainControllerLocator.Locate(commands, "contoso.test", rediscover: false, Ct);

        Assert.Null(host);
        Assert.Equal(shape == "no controller" ? "the locator named no domain controller" : "The server is not operational.", error);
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

    private static OperatorMembershipDirectory Create(StandInDomain domain, RecordingLog? log = null) =>
        new(domain.OpenSession, _ => null, log);

    private static DirectoryObject Row(params (string Name, object? Value)[] properties) =>
        new(properties.ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase));

    /// <summary>Runs the read's worker as the default scheduler does, and keeps the task for a test to await.</summary>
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
