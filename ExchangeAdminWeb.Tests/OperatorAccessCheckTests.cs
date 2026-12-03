using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The one rule for when the directory is asked about an operator, and the session comparison made on its answer.
/// </summary>
/// <remarks>
/// Every directory answer comes from the stand-in below; nothing here reaches a directory. The access settings are the
/// real services over a throwaway SQLite file. An answer's age is a manual clock; the bounds on a lookup and on a
/// caller's wait are real time, kept short where a test needs one to run out.
/// </remarks>
public class OperatorAccessCheckTests
{
    private const string DomainSid = "S-1-5-21-1000-2000-3000";
    private const string OperatorSid = DomainSid + "-1105";
    private const string OperatorName = @"CONTOSO\operator";
    private const string ColleagueSid = DomainSid + "-1106";
    private const string ColleagueName = @"CONTOSO\colleague";
    private const string DomainUsersSid = DomainSid + "-513";
    private const string SectionGroupSid = DomainSid + "-5001";
    private const string Dc1 = "dc1.contoso.test";

    private static readonly IReadOnlySet<AuthorizationGrant> NothingCaptured = new HashSet<AuthorizationGrant>();

    // ------------------------------------------------------------------ the rule

    [Fact]
    public async Task AUsableAnswer_CostsNoLookup_AndIsGivenAtOnce()
    {
        using var h = new Harness();
        h.Directory.Answers(Member());
        Assert.True((await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct)).IsConfirmed);

        h.Clock.Advance(h.Options.Interval - TimeSpan.FromSeconds(1));
        var answer = h.Check.AnswerAsync(OperatorSid, OperatorName, "Test", Ct);
        Assert.True(answer.IsCompletedSuccessfully, "A usable answer was not given at once.");
        var check = await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct);

        Assert.False((await answer).IsUnverified);
        Assert.True(check.IsConfirmed);
        Assert.Same(h.Check.RecordedAnswerFor(OperatorSid), check.Answer);
        Assert.Equal(1, h.Directory.Calls);
    }

    [Fact]
    public async Task AnAgedAnswer_CostsExactlyOneLookup()
    {
        using var h = new Harness();
        h.Directory.Answers(Member(), Member());
        Assert.True((await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct)).IsConfirmed);
        var first = h.Check.RecordedAnswerFor(OperatorSid);

        h.Clock.Advance(h.Options.Interval);
        Assert.True((await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct)).IsConfirmed);
        Assert.True((await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct)).IsConfirmed);

        Assert.Equal(2, h.Directory.Calls);
        Assert.NotSame(first, h.Check.RecordedAnswerFor(OperatorSid));
        // Each lookup started is logged once, with the account and who asked.
        Assert.Equal(2, h.Log.Informations.Count(line =>
            line.Contains("Directory lookup started for " + OperatorName + " (Test)", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TwoCallersAtOnce_CostOneLookup_AndBothGetItsOutcome()
    {
        using var h = new Harness();
        var held = h.Directory.Holds();

        var first = h.Check.AnswerAsync(OperatorSid, OperatorName, "First", Ct);
        var second = h.Check.AnswerAsync(OperatorSid, OperatorName, "Second", Ct);
        await h.Directory.WaitForCallsAsync(1);
        held.SetResult(Member());

        var a = await first;
        var b = await second;

        Assert.False(a.IsUnverified);
        Assert.Same(a.Answer, b.Answer);
        Assert.Equal(1, h.Directory.Calls);
    }

    [Fact]
    public async Task AFailedLookup_IsUnverifiedForEveryWaiter_NoneStartsASecond_TheAnswerStays_AndTheNextCallLooksUpAgain()
    {
        using var h = new Harness();
        h.Directory.Answers(Member());
        Assert.True((await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct)).IsConfirmed);
        var recorded = h.Check.RecordedAnswerFor(OperatorSid);
        h.Clock.Advance(h.Options.Interval);

        var held = h.Directory.Holds();
        h.Directory.Fails("no domain controller answered (stand-in)");
        var first = h.Check.AnswerAsync(OperatorSid, OperatorName, "First", Ct);
        var second = h.Check.AnswerAsync(OperatorSid, OperatorName, "Second", Ct);
        await h.Directory.WaitForCallsAsync(2);
        held.SetException(new DirectoryUnavailableException("no domain controller answered (stand-in)"));

        var a = await first;
        var b = await second;

        Assert.True(a.IsUnverified);
        Assert.True(b.IsUnverified);
        Assert.Contains("no domain controller answered", a.Detail, StringComparison.Ordinal);
        Assert.Equal(a.Detail, b.Detail);
        await Task.Delay(100, Ct);
        Assert.Equal(2, h.Directory.Calls);
        Assert.Same(recorded, h.Check.RecordedAnswerFor(OperatorSid));

        var next = await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct);
        Assert.Equal(AccessCheckOutcome.Unverified, next.Outcome);
        Assert.Equal(3, h.Directory.Calls);
        Assert.Same(recorded, h.Check.RecordedAnswerFor(OperatorSid));
    }

    [Fact]
    public async Task TenFailedLookupsInARow_AreTenUnverified_AndNothingElse()
    {
        using var h = new Harness();
        h.Directory.FailsAlways("no domain controller answered (stand-in)");

        var results = new List<AccessCheckResult>();
        for (var i = 0; i < 10; i++)
            results.Add(await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct));

        Assert.All(results, result =>
        {
            Assert.Equal(AccessCheckOutcome.Unverified, result.Outcome);
            Assert.Null(result.RefusalReason);
            Assert.Equal("Unverified", result.AuditReason);
            Assert.Null(result.Answer);
        });
        Assert.Equal(10, h.Directory.Calls);
        Assert.Empty(h.Check.RecordedAccountSids);
        Assert.Equal(10, h.Log.Warnings.Count(line => line.Contains("lookup for " + OperatorName + " failed", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ACallerThatCancels_DoesNotStopTheLookup_WhichRecords()
    {
        using var h = new Harness();
        var held = h.Directory.HoldsHonouringItsToken();
        using var caller = new CancellationTokenSource();

        var waiting = h.Check.AnswerAsync(OperatorSid, OperatorName, "Test", caller.Token);
        await h.Directory.WaitForCallsAsync(1);
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.False(h.Directory.Tokens.Single().IsCancellationRequested, "The lookup's token was cancelled with the caller's.");

        held.SetResult(Member());
        await WaitUntilAsync(() => h.Check.RecordedAnswerFor(OperatorSid) is not null);
        Assert.NotNull(h.Check.UsableAnswerFor(OperatorSid));
    }

    [Fact]
    public async Task AnAnswerIsAgedFromItsLookupsStart_AtTheExactBoundary()
    {
        using var h = new Harness();
        var held = h.Directory.Holds();
        h.Directory.Answers(Member());

        var waiting = h.Check.AnswerAsync(OperatorSid, OperatorName, "Test", Ct);
        await h.Directory.WaitForCallsAsync(1);
        h.Clock.Advance(TimeSpan.FromSeconds(10));     // the directory takes ten seconds to answer
        held.SetResult(Member());
        Assert.False((await waiting).IsUnverified);

        // One tick short of an interval after the lookup STARTED: still usable.
        h.Clock.Advance(h.Options.Interval - TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));
        Assert.NotNull(h.Check.UsableAnswerFor(OperatorSid));
        Assert.False((await h.Check.AnswerAsync(OperatorSid, OperatorName, "Test", Ct)).IsUnverified);
        Assert.Equal(1, h.Directory.Calls);

        // Exactly one interval after it started: not usable, and the next decision looks up.
        h.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.Null(h.Check.UsableAnswerFor(OperatorSid));
        Assert.False((await h.Check.AnswerAsync(OperatorSid, OperatorName, "Test", Ct)).IsUnverified);
        Assert.Equal(2, h.Directory.Calls);
    }

    [Fact]
    public async Task WithAThirtySecondInterval_ALookupThatReturnsAfterThirtySeconds_IsRecorded_AndItsWaitersAreUnverified()
    {
        var secondJoined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new Harness(interval: TimeSpan.FromSeconds(30), joined: askedBy =>
        {
            if (askedBy == "Second")
                secondJoined.TrySetResult();
        });
        var held = h.Directory.Holds();

        var first = h.Check.AnswerAsync(OperatorSid, OperatorName, "First", Ct);
        await h.Directory.WaitForCallsAsync(1);
        var second = h.Check.CheckAsync(Operator(), NothingCaptured, "Second", Ct);
        await secondJoined.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        h.Clock.Advance(TimeSpan.FromSeconds(45));
        held.SetResult(Member());

        var a = await first;
        var b = await second;

        Assert.True(a.IsUnverified);
        Assert.Contains("45 seconds after its lookup started", a.Detail, StringComparison.Ordinal);
        Assert.Equal(AccessCheckOutcome.Unverified, b.Outcome);
        Assert.Equal(1, h.Directory.Calls);
        Assert.NotNull(h.Check.RecordedAnswerFor(OperatorSid));
        Assert.Null(h.Check.UsableAnswerFor(OperatorSid));
    }

    [Fact]
    public async Task ACallersWait_IsBoundedFromItsOwnArrival_AndCarriesTheLookupsReport()
    {
        // The controller is asked and never answers, and the command ignores its token. The lookup ends at its own bound;
        // a caller that arrived while it ran waits for that lookup and no other, and says which controller was asked.
        using var h = new Harness(lookupTimeout: TimeSpan.FromSeconds(2));
        h.Directory.HangsAfterAsking(Dc1);

        var first = h.Check.AnswerAsync(OperatorSid, OperatorName, "First", Ct);
        await h.Directory.WaitForCallsAsync(1);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        var arrived = Stopwatch.StartNew();
        var second = await h.Check.CheckAsync(Operator(), NothingCaptured, "Second", Ct);
        arrived.Stop();
        var a = await first;

        Assert.True(a.IsUnverified);
        Assert.Equal(AccessCheckOutcome.Unverified, second.Outcome);
        Assert.Equal(
            $"The directory did not answer within 2 seconds. Asked: {Dc1} for the account, which had not answered yet.", a.Detail);
        Assert.Equal(a.Detail, second.Detail);
        Assert.True(arrived.Elapsed < TimeSpan.FromSeconds(2.5), $"The late caller waited {arrived.Elapsed.TotalSeconds:0.0} s.");
        Assert.Equal(1, h.Directory.Calls);
        Assert.Empty(h.Check.RecordedAccountSids);
    }

    [Fact]
    public async Task AReadThatIgnoresItsCancellation_KeepsTheAccountReserved_SoFiveMoreReloadsStartNoOtherRead()
    {
        // The directory read never returns and ignores its token, so it keeps its directory slot. Every reload is still
        // answered Unverified at its own bound, and none of them starts a second read for the account.
        using var h = new Harness(lookupTimeout: TimeSpan.FromSeconds(1));
        h.Directory.HangsAfterAsking(Dc1);

        var first = await h.Check.CheckPageRequestAsync(Operator(), Ct);
        var reloads = new List<AccessCheckResult>();
        for (var i = 0; i < 5; i++)
            reloads.Add(await h.Check.CheckPageRequestAsync(Operator(), Ct));

        Assert.Equal(AccessCheckOutcome.Unverified, first.Outcome);
        Assert.All(reloads, reload => Assert.Equal(AccessCheckOutcome.Unverified, reload.Outcome));
        Assert.Equal(1, h.Directory.Calls);
        Assert.Empty(h.Check.RecordedAccountSids);
    }

    [Fact]
    public async Task ALookupHeldPastItsBoundBeforeItsReadStarts_AsksNothing_AndRecordsNothing()
    {
        // The lookup's one bound runs from its creation: a worker that starts late has nothing left, and an answer it
        // could still get would be published after the bound.
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new Harness(lookupTimeout: TimeSpan.FromSeconds(1), beforeRead: () => worker.Task);
        h.Directory.AnswersAlways(Member());

        var waited = await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        worker.SetResult();
        await WaitUntilAsync(() => h.Log.Warnings.Any(line => line.Contains("lookup for " + OperatorName + " failed", StringComparison.Ordinal)));

        Assert.Equal(AccessCheckOutcome.Unverified, waited.Outcome);
        Assert.Equal(0, h.Directory.Calls);
        Assert.Null(h.Check.RecordedAnswerFor(OperatorSid));

        // The next decision looks up, under a bound of its own.
        Assert.True((await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct)).IsConfirmed);
        Assert.Equal(1, h.Directory.Calls);
    }

    [Theory]
    [InlineData("its bound runs out")]
    [InlineData("the caller goes")]
    public async Task APreparationThatOutlastsTheCaller_StartsNoLookup(string how)
    {
        // The configured group name's translation blocks, the way a stalled name lookup does.
        using var translating = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        var translated = 0;
        using var h = new Harness(lookupTimeout: TimeSpan.FromSeconds(1), adminGroups: [@"CONTOSO\Exchange Admins"]);
        h.Directory.AnswersAlways(Member());
        h.Directory.Translate = _ =>
        {
            translating.Set();
            released.Wait(TimeSpan.FromSeconds(15));
            Interlocked.Increment(ref translated);
            return null;
        };
        using var caller = new CancellationTokenSource();

        var check = h.Check.CheckAsync(Operator(), NothingCaptured, "Test", caller.Token);
        Assert.True(translating.Wait(TimeSpan.FromSeconds(15), Ct), "The translation was never reached.");
        if (how == "the caller goes")
        {
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        }
        else
        {
            var result = await check;
            Assert.Equal(AccessCheckOutcome.Unverified, result.Outcome);
            Assert.Contains("preparation", result.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("did not answer", result.Detail, StringComparison.Ordinal);
        }

        released.Set();
        await WaitUntilAsync(() => Volatile.Read(ref translated) == 1);
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);

        Assert.Equal(0, h.Directory.Calls);
        Assert.DoesNotContain(h.Log.Informations, line => line.Contains("Directory lookup started", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ the session comparison

    [Fact]
    public async Task TwoOverlappingReloadsOnARecordedRefusal_ShareOneReread_AndBothGetItsOutcome()
    {
        // B takes the recorded refusal while A's re-read runs, and reaches its own re-read only after A's has failed: it
        // takes that lookup's outcome, and starts no other.
        var bAtItsReread = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letBGoOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rereads = 0;
        using var h = new Harness(beforeReread: () =>
        {
            if (Interlocked.Increment(ref rereads) == 1)
                return Task.CompletedTask;
            bAtItsReread.TrySetResult();
            return letBGoOn.Task;
        });
        h.Directory.Answers(Membership(enabled: true, DomainUsersSid));
        Assert.Equal(AccessCheckOutcome.Refused, (await h.Check.CheckAsync(Operator(), NothingCaptured, "Tab", Ct)).Outcome);
        var held = h.Directory.Holds();
        h.Directory.Answers(Member());

        var a = h.Check.CheckPageRequestAsync(Operator(), Ct);
        await h.Directory.WaitForCallsAsync(2);
        var b = h.Check.CheckPageRequestAsync(Operator(), Ct);
        await bAtItsReread.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        held.SetException(new DirectoryUnavailableException("no domain controller answered (stand-in)"));
        var first = await a;
        letBGoOn.SetResult();
        var second = await b;

        Assert.Equal(AccessCheckOutcome.Unverified, first.Outcome);
        Assert.Equal(AccessCheckOutcome.Unverified, second.Outcome);
        Assert.Equal(first.Detail, second.Detail);
        Assert.Equal(2, h.Directory.Calls);
    }

    [Fact]
    public async Task ARecordedRefusal_RefusesATabsCheckWithoutALookup_AndAPageRequestLooksUpAgain()
    {
        using var h = new Harness();
        h.Directory.Answers(Membership(enabled: true, DomainUsersSid), Member());

        var refused = await h.Check.CheckAsync(Operator(), NothingCaptured, "Tab", Ct);
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        var again = await h.Check.CheckAsync(Operator(), NothingCaptured, "Tab", Ct);

        Assert.Equal(CircuitRevocationReason.MembershipChanged, refused.RefusalReason);
        Assert.Equal(new[] { SectionGroupSid }, refused.RemovedGroupSids);
        Assert.Equal("MembershipChanged", refused.AuditReason);
        Assert.Equal(CircuitRevocationReason.MembershipChanged, again.RefusalReason);
        Assert.Equal(1, h.Directory.Calls);

        // Access given back inside the interval: the page request reads again rather than refuse on the recorded answer.
        var page = await h.Check.CheckPageRequestAsync(Operator(), Ct);
        Assert.True(page.IsConfirmed);
        Assert.Equal(2, h.Directory.Calls);
        Assert.True((await h.Check.CheckAsync(Operator(), NothingCaptured, "Tab", Ct)).IsConfirmed);
        Assert.Equal(2, h.Directory.Calls);
    }

    [Fact]
    public async Task ADisabledAccount_IsRefused()
    {
        using var h = new Harness();
        h.Directory.Answers(Membership(enabled: false, SectionGroupSid, DomainUsersSid));

        var result = await h.Check.CheckAsync(Operator(), NothingCaptured, "Tab", Ct);

        Assert.Equal(AccessCheckOutcome.Refused, result.Outcome);
        Assert.Equal(CircuitRevocationReason.AccountDisabled, result.RefusalReason);
        Assert.Empty(result.RemovedGroupSids);
    }

    [Fact]
    public async Task ARemovedGrant_RefusesWithoutALookup()
    {
        using var h = new Harness();
        h.Directory.Answers(Member());
        var captured = new HashSet<AuthorizationGrant>
        {
            new(AuthorizationGroupInventory.SectionAccessSource + "CalendarPermissions", SectionGroupSid),
        };

        var result = await h.Check.CheckAsync(Operator(), captured, "Tab", Ct);

        Assert.Equal(AccessCheckOutcome.Refused, result.Outcome);
        Assert.Equal(CircuitRevocationReason.GrantRemoved, result.RefusalReason);
        Assert.Equal(new[] { SectionGroupSid }, result.RemovedGroupSids);
        Assert.Equal(0, h.Directory.Calls);
    }

    [Theory]
    [InlineData("no account SID")]
    [InlineData("an unreadable settings store")]
    [InlineData("a group name that cannot be translated")]
    [InlineData("a static group the directory cannot attest to")]
    [InlineData("a directory that answers nothing")]
    [InlineData("an unexpected exception from the directory")]
    [InlineData("an unexpected exception from the sign-in")]
    public async Task EachCauseThatMeansTheCheckCannotBeMade_IsUnverified(string cause)
    {
        var adminGroups = cause switch
        {
            "a group name that cannot be translated" => new[] { @"CONTOSO\Exchange Admins" },
            "a static group the directory cannot attest to" => new[] { "S-1-5-32-544" },
            _ => Array.Empty<string>(),
        };
        using var h = new Harness(adminGroups: adminGroups);
        h.Directory.Answers(Member());
        var user = Operator();
        switch (cause)
        {
            case "no account SID":
                user = Principal(null, OperatorName, SectionGroupSid, DomainUsersSid);
                break;
            case "an unreadable settings store":
                h.DropTable("section_access");
                break;
            case "a group name that cannot be translated":
                h.Directory.Translate = _ => throw new DirectoryUnavailableException("the name could not be translated (stand-in)");
                break;
            case "a static group the directory cannot attest to":
                user = Operator("S-1-5-32-544");
                break;
            case "a directory that answers nothing":
                h.Directory.Reset();
                h.Directory.Answers((OperatorDirectoryMembership)null!);
                break;
            case "an unexpected exception from the directory":
                h.Directory.Reset();
                h.Directory.Fails("unexpected (stand-in)", unexpected: true);
                break;
            default:
                user = new ThrowingPrincipal(Operator());
                break;
        }

        var result = await h.Check.CheckAsync(user, NothingCaptured, "Test", Ct);
        var page = await h.Check.CheckPageRequestAsync(user, Ct);

        Assert.Equal(AccessCheckOutcome.Unverified, result.Outcome);
        Assert.Equal(AccessCheckOutcome.Unverified, page.Outcome);
        Assert.Null(result.RefusalReason);
        Assert.Equal("Unverified", result.AuditReason);
        Assert.False(string.IsNullOrWhiteSpace(result.Detail));
        Assert.Empty(h.Check.RecordedAccountSids);
    }

    [Fact]
    public async Task NothingToConfirm_RecordsNothing_AndALaterCheckThatHoldsAGrantLooksUp()
    {
        using var h = new Harness();
        h.Directory.Answers(Member());

        var nothing = await h.Check.CheckAsync(Operator(DomainUsersSid), NothingCaptured, "Tab", Ct);

        Assert.True(nothing.IsConfirmed);
        Assert.True(nothing.NothingToConfirm);
        Assert.Null(nothing.Answer);
        Assert.Empty(nothing.Grants);
        Assert.Equal(0, h.Directory.Calls);
        Assert.Empty(h.Check.RecordedAccountSids);
        Assert.Null(h.Check.UsableAnswerFor(OperatorSid));

        var holding = await h.Check.CheckAsync(Operator(), NothingCaptured, "Tab", Ct);

        Assert.True(holding.IsConfirmed);
        Assert.False(holding.NothingToConfirm);
        Assert.NotNull(holding.Answer);
        Assert.Equal(1, h.Directory.Calls);
    }

    [Fact]
    public async Task AConfirmation_CarriesTheGrantsItConfirmed()
    {
        using var h = new Harness();
        h.Directory.Answers(Member());

        var result = await h.Check.CheckAsync(Operator(), NothingCaptured, "Tab", Ct);

        Assert.True(result.IsConfirmed);
        Assert.Contains(new AuthorizationGrant(AuthorizationGroupInventory.SectionAccessSource + "MailboxPermissions", SectionGroupSid), result.Grants);
    }

    [Fact]
    public async Task AnExpiredAnswer_IsSweptOutWhenAnotherAccountsAnswerIsRecorded_AndOneInsideTheIntervalSurvives()
    {
        // Each account has its own answer, so a lookup sent with the wrong account's SID would show in the decisions.
        using var h = new Harness();
        h.Directory.AnswersFor[OperatorSid] = Member();
        h.Directory.AnswersFor[ColleagueSid] = Membership(enabled: false, SectionGroupSid, DomainUsersSid);

        Assert.True((await h.Check.CheckAsync(Operator(), NothingCaptured, "Test", Ct)).IsConfirmed);
        h.Clock.Advance(h.Options.Interval - TimeSpan.FromSeconds(1));
        Assert.Equal(CircuitRevocationReason.AccountDisabled, (await h.Check.CheckAsync(Colleague(), NothingCaptured, "Test", Ct)).RefusalReason);
        Assert.Equal(new[] { OperatorSid, ColleagueSid }, h.Check.RecordedAccountSids.Order(StringComparer.Ordinal));
        Assert.True(h.Check.RecordedAnswerFor(OperatorSid)!.Membership.AccountEnabled);

        // The operator's answer is now one interval old; the colleague's next lookup is recorded and sweeps it out.
        h.Clock.Advance(h.Options.Interval);
        Assert.Equal(CircuitRevocationReason.AccountDisabled, (await h.Check.CheckAsync(Colleague(), NothingCaptured, "Test", Ct)).RefusalReason);

        Assert.Equal(new[] { ColleagueSid }, h.Check.RecordedAccountSids);
        Assert.Equal(new[] { OperatorSid, ColleagueSid, ColleagueSid }, h.Directory.Sids);
    }

    // ------------------------------------------------------------------ helpers

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ClaimsPrincipal Operator() => Operator(SectionGroupSid, DomainUsersSid);

    private static ClaimsPrincipal Operator(params string[] groupSids) => Principal(OperatorSid, OperatorName, groupSids);

    private static ClaimsPrincipal Colleague() => Principal(ColleagueSid, ColleagueName, SectionGroupSid, DomainUsersSid);

    private static ClaimsPrincipal Principal(string? accountSid, string name, params string[] groupSids)
    {
        var identity = new ClaimsIdentity("Negotiate", ClaimTypes.Name, ClaimTypes.Role);
        identity.AddClaim(new Claim(ClaimTypes.Name, name));
        if (accountSid is not null)
            identity.AddClaim(new Claim(ClaimTypes.PrimarySid, accountSid));
        foreach (var sid in groupSids)
            identity.AddClaim(new Claim(ClaimTypes.GroupSid, sid));
        return new ClaimsPrincipal(identity);
    }

    private static OperatorDirectoryMembership Member() => Membership(enabled: true, SectionGroupSid, DomainUsersSid);

    private static OperatorDirectoryMembership Membership(bool enabled, params string[] groupSids) =>
        new(new HashSet<string>(groupSids, StringComparer.OrdinalIgnoreCase), enabled);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met within 15 seconds.");
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>A signed-in principal whose claims throw when they are looked up.</summary>
    private sealed class ThrowingPrincipal(ClaimsPrincipal user)
        : ClaimsPrincipal(user.Identities.Select(identity => new ThrowingIdentity(identity)).ToList())
    {
        public override Claim? FindFirst(string type) => throw new InvalidOperationException("claims unreadable (stand-in)");
    }

    /// <summary>An identity whose account SID throws when it is looked up.</summary>
    private sealed class ThrowingIdentity(ClaimsIdentity identity) : ClaimsIdentity(identity)
    {
        public override IEnumerable<Claim> FindAll(string type) =>
            type == ClaimTypes.PrimarySid ? throw new InvalidOperationException("claims unreadable (stand-in)") : base.FindAll(type);
    }

    /// <summary>A clock that moves only when told to.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>
    /// The directory stand-in: each call takes the next scripted behaviour, or the standing one. Counts calls and keeps
    /// the token each was given.
    /// </summary>
    private sealed class StandInDirectory : IReportingOperatorMembershipDirectory
    {
        private readonly ConcurrentQueue<Func<MembershipReadReport, CancellationToken, Task<OperatorDirectoryMembership>>> _next = new();
        private Func<MembershipReadReport, CancellationToken, Task<OperatorDirectoryMembership>>? _always;
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ConcurrentQueue<CancellationToken> Tokens { get; } = new();

        /// <summary>The account SID each call was sent, in order.</summary>
        public ConcurrentQueue<string> Sids { get; } = new();

        /// <summary>A standing answer per account SID, taken before anything scripted.</summary>
        public ConcurrentDictionary<string, OperatorDirectoryMembership> AnswersFor { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Func<string, string?> Translate { get; set; } = _ => null;

        public void Reset()
        {
            _next.Clear();
            _always = null;
        }

        public void Answers(params OperatorDirectoryMembership[] answers)
        {
            foreach (var answer in answers)
                _next.Enqueue((_, _) => Task.FromResult(answer));
        }

        public void AnswersAlways(OperatorDirectoryMembership answer) => _always = (_, _) => Task.FromResult(answer);

        public void Fails(string message, bool unexpected = false) =>
            _next.Enqueue((_, _) => throw (unexpected ? new InvalidOperationException(message) : new DirectoryUnavailableException(message)));

        public void FailsAlways(string message) => _always = (_, _) => throw new DirectoryUnavailableException(message);

        public TaskCompletionSource<OperatorDirectoryMembership> Holds()
        {
            var held = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
            _next.Enqueue((_, _) => held.Task);
            return held;
        }

        public TaskCompletionSource<OperatorDirectoryMembership> HoldsHonouringItsToken()
        {
            var held = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
            _next.Enqueue((_, token) => held.Task.WaitAsync(token));
            return held;
        }

        public void HangsAfterAsking(string controller) => _next.Enqueue((report, _) =>
        {
            report.Begin();
            report.Asking(controller, MembershipAskPurpose.Account);
            return new TaskCompletionSource<OperatorDirectoryMembership>().Task;
        });

        public async Task WaitForCallsAsync(int calls)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (Calls < calls)
            {
                Assert.True(DateTime.UtcNow < deadline, $"The directory was not asked {calls} time(s) within 15 seconds.");
                await Task.Delay(10, Ct);
            }
        }

        public Task<OperatorDirectoryMembership> GetMembershipAsync(
            string userSid, string? netBiosDomain, MembershipReadReport report, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Tokens.Enqueue(cancellationToken);
            Sids.Enqueue(userSid);
            if (AnswersFor.TryGetValue(userSid, out var forAccount))
                return Task.FromResult(forAccount);

            var behaviour = _next.TryDequeue(out var next) ? next : _always;
            if (behaviour is null)
                throw new InvalidOperationException("The directory stand-in was asked more often than the test scripted.");

            return behaviour(report, cancellationToken);
        }

        public Task<OperatorDirectoryMembership> GetMembershipAsync(
            string userSid, string? netBiosDomain, CancellationToken cancellationToken) =>
            GetMembershipAsync(userSid, netBiosDomain, new MembershipReadReport(), cancellationToken);

        public string? TranslateGroupName(string groupName) => Translate(groupName);
    }

    /// <summary>Information and warning lines, for the tests that count what was logged.</summary>
    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<OperatorAccessCheck>
    {
        private readonly ConcurrentQueue<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> _entries = new();

        public IReadOnlyList<string> Informations => Of(Microsoft.Extensions.Logging.LogLevel.Information);

        public IReadOnlyList<string> Warnings => Of(Microsoft.Extensions.Logging.LogLevel.Warning);

        private IReadOnlyList<string> Of(Microsoft.Extensions.Logging.LogLevel level) =>
            _entries.Where(e => e.Level == level).Select(e => e.Text).ToList();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed class Harness : IDisposable
    {
        private readonly TempDir _temp = new();
        private readonly SqliteConfigStore _store;
        private readonly SectionAccessService _sectionAccess;

        public Harness(
            TimeSpan? interval = null, TimeSpan? lookupTimeout = null, string[]? adminGroups = null, Func<Task>? beforeRead = null,
            Func<Task>? beforeReread = null, Action<string>? joined = null)
        {
            var settings = new Dictionary<string, string?>();
            for (var i = 0; i < (adminGroups?.Length ?? 0); i++)
                settings[$"Security:AdminGroups:{i}"] = adminGroups![i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var env = Substitute.For<IWebHostEnvironment>();
            env.ContentRootPath.Returns(_temp.Path);

            _store = TestConfigStore.Create(_temp.Path);
            _sectionAccess = new SectionAccessService(
                config, NullLogger<SectionAccessService>.Instance, env, new ModuleCatalog(), new SectionAccessRepository(_store));
            var moduleAdmins = new ModuleAdminService(env, new ModuleAdminRepository(_store), NullLogger<ModuleAdminService>.Instance);
            Grant("MailboxPermissions", SectionGroupSid);

            Options = new CircuitRevalidationOptions(interval ?? TimeSpan.FromMinutes(5), lookupTimeout ?? TimeSpan.FromSeconds(30));
            Check = new OperatorAccessCheck(Directory, new AuthorizationGroupInventory(_sectionAccess, moduleAdmins, Directory), Options, Log)
            {
                Clock = Clock,
                BeforeRead = beforeRead,
                BeforeReread = beforeReread,
                JoinedALookup = joined,
            };
        }

        public StandInDirectory Directory { get; } = new();

        public ManualClock Clock { get; } = new();

        public ListLogger Log { get; } = new();

        public CircuitRevalidationOptions Options { get; }

        public OperatorAccessCheck Check { get; }

        public void Grant(string section, params string[] groups)
        {
            _sectionAccess.TryGetSectionAccess(out var all, out _);
            all[section] = groups;
            _sectionAccess.SaveSectionAccess(all);
        }

        /// <summary>Damages the store the way a clobbered or half-migrated file does: the table is gone.</summary>
        public void DropTable(string table) =>
            _store.Write((connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"DROP TABLE {table};";
                command.ExecuteNonQuery();
            });

        public void Dispose() => _temp.Dispose();
    }
}
