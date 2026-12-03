using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Middleware;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// aud-a29g: a page request is confirmed against the directory before the page is prerendered, so a
/// principal the revalidation refuses never gets the page - not its HTML, and not its initialization.
/// </summary>
/// <remarks>
/// <para>
/// The end-to-end tests start a real ASP.NET Core host on a loopback port with the app's own
/// middleware and a probe page that is what every page of the app is: a routed component declaring
/// InteractiveServer, prerendered by <c>MapRazorComponents</c> during the request, whose
/// <c>OnInitialized</c> leaves a mark. So "no page body and no OnInitialized side effect" is observed,
/// not inferred. The pipeline order is the production one; that Program.cs keeps it is the tripwire's
/// job.
/// </para>
/// <para>
/// Every directory answer comes from a substitute <see cref="IOperatorMembershipDirectory"/>; nothing
/// here reaches Active Directory. The access settings are the real services over a throwaway SQLite
/// file, and time is a manual clock.
/// </para>
/// </remarks>
public class PageRequestRevalidationTests
{
    internal const string ProbeRoute = "/aud-a29g-probe";
    private const string NotAPageRoute = "/aud-a29g-not-a-page";
    private const string NotAPageBody = "not a page";

    private const string DomainSid = "S-1-5-21-1000-2000-3000";
    private const string OperatorSid = DomainSid + "-1105";
    private const string OperatorName = @"CONTOSO\operator";
    private const string ColleagueSid = DomainSid + "-1106";
    private const string ColleagueName = @"CONTOSO\colleague";
    private const string DomainUsersSid = DomainSid + "-513";
    private const string SectionGroupSid = DomainSid + "-5001";
    private const string LaterGrantedGroupSid = DomainSid + "-5005";

    // For the tests that hold a directory read open while other steps run (aud-a29k): far above any
    // stall a loaded host has shown (about 10 s), so only a genuine hang can time them out.
    private static readonly TimeSpan SlowReadLookupTimeout = TimeSpan.FromMinutes(2);

    // ------------------------------------------------------------------ the page request, end to end

    [Theory]
    [InlineData(CircuitRevocationReason.MembershipChanged)]
    [InlineData(CircuitRevocationReason.AccountDisabled)]
    public async Task ARefusedPrincipal_GetsNoPageBodyAndThePageNeverInitializes(CircuitRevocationReason reason)
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        if (reason == CircuitRevocationReason.MembershipChanged)
            h.DirectoryReturns(enabled: true, DomainUsersSid);
        else
            h.DirectoryReturns(enabled: false, SectionGroupSid, DomainUsersSid);

        // The token still carries the section's group - the stale ticket this finding is about.
        await using var host = await h.StartHostAsync(Operator(SectionGroupSid, DomainUsersSid));
        var (status, body, cacheControl) = await host.GetAsync(ProbeRoute);

        Assert.True(status == HttpStatusCode.Forbidden, h.Log.Explain($"Expected 403, got {(int)status}."));
        Assert.DoesNotContain(PageRequestProbePage.Body, body, StringComparison.Ordinal);
        Assert.DoesNotContain("<!--Blazor:", body, StringComparison.Ordinal);
        Assert.Equal(0, h.Effects.Initialized);

        Assert.Contains(PageRequestRefusalMessages.Title, body, StringComparison.Ordinal);
        Assert.Contains(WebUtility.HtmlEncode(PageRequestRefusalMessages.For(reason)), body, StringComparison.Ordinal);
        Assert.Equal("no-store", cacheControl);

        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("SessionRevalidation", audit.GetProperty("action").GetString());
        Assert.Equal("Authentication", audit.GetProperty("category").GetString());
        Assert.Equal("Failed", audit.GetProperty("result").GetString());
        Assert.Equal("operator", audit.GetProperty("user").GetString());
        Assert.Equal(OperatorName, audit.GetProperty("target").GetString());
        Assert.Equal("127.0.0.1", audit.GetProperty("ip").GetString());
        Assert.Equal(reason.ToString(), audit.GetProperty("reason").GetString());
        Assert.Equal("PageRequest", audit.GetProperty("trigger").GetString());
        if (reason == CircuitRevocationReason.MembershipChanged)
            Assert.Equal(new[] { SectionGroupSid }, RemovedSids(audit));
        else
            Assert.False(audit.TryGetProperty("removedGroupSids", out _));

        Assert.Single(h.Log.Warnings, w => w.Contains("Page request for " + OperatorName + " refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheRefusalAuditLineNamesThePage_WithoutItsQueryString()
    {
        // aud-a29i. Several refused requests from one operator must be told apart by the page they
        // asked for - but the query string, where a page's search terms would be, stays out of the row.
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        await using var host = await h.StartHostAsync(Operator(SectionGroupSid, DomainUsersSid), pathBase: "/probe-base");

        var (status, _, _) = await host.GetAsync("/probe-base" + ProbeRoute + "?lookup=typed-by-the-operator");

        Assert.True(status == HttpStatusCode.Forbidden, h.Log.Explain($"Expected 403, got {(int)status}."));
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("/probe-base" + ProbeRoute, audit.GetProperty("path").GetString());
        Assert.DoesNotContain("typed-by-the-operator", audit.GetRawText(), StringComparison.Ordinal);

        // Every field the row had before is still there.
        Assert.Equal("SessionRevalidation", audit.GetProperty("action").GetString());
        Assert.Equal("PageRequest", audit.GetProperty("trigger").GetString());
        Assert.Equal("MembershipChanged", audit.GetProperty("reason").GetString());
        Assert.Equal(new[] { SectionGroupSid }, RemovedSids(audit));
        Assert.Equal(OperatorName, audit.GetProperty("target").GetString());
    }

    [Fact]
    public void TheAuditPath_IsThePathBaseAndPath_EncodedAndBounded()
    {
        var request = new DefaultHttpContext().Request;
        request.PathBase = "/ExchangeAdminWeb";
        request.Path = "/risky-users";
        request.QueryString = new QueryString("?upn=someone");

        Assert.Equal("/ExchangeAdminWeb/risky-users", PageRequestRevalidationMiddleware.AuditPath(request));

        // A character that could break a log line arrives encoded; a long path is cut and marked.
        request.Path = "/line\nbreak/" + new string('x', 400);
        var bounded = PageRequestRevalidationMiddleware.AuditPath(request);

        Assert.StartsWith("/ExchangeAdminWeb/line%0Abreak/xxx", bounded, StringComparison.Ordinal);
        Assert.Equal(PageRequestRevalidationMiddleware.MaxAuditPathLength, bounded.Length);
        Assert.EndsWith("...", bounded, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', bounded);
        Assert.DoesNotContain('?', bounded);
    }

    [Fact]
    public async Task AnAcceptedPrincipal_GetsThePagePrerendered()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);

        await using var host = await h.StartHostAsync(Operator(SectionGroupSid, DomainUsersSid));
        var (status, body, _) = await host.GetAsync(ProbeRoute);

        Assert.True(status == HttpStatusCode.OK, h.Log.Explain($"Expected 200, got {(int)status}."));
        Assert.Contains(PageRequestProbePage.Body, body, StringComparison.Ordinal);

        // Prerendered as an interactive island - the path every page of the app takes - and initialized
        // exactly once, by that prerender.
        Assert.Contains("<!--Blazor:", body, StringComparison.Ordinal);
        Assert.Equal(1, h.Effects.Initialized);

        _ = h.Directory.Received(1).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
        Assert.Empty(h.AuditEvents());
    }

    [Theory]
    [InlineData("the directory")]
    [InlineData("the access settings")]
    public async Task AnAccessCheckThatCannotRun_RefusesThePage(string unreadable)
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        if (unreadable == "the directory")
        {
            h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken)
                .ThrowsAsync(new DirectoryUnavailableException("no domain controller answered"));
        }
        else
        {
            h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
            h.DropTable("section_access");
        }

        await using var host = await h.StartHostAsync(Operator(SectionGroupSid, DomainUsersSid));
        var (status, body, _) = await host.GetAsync(ProbeRoute);

        // Fail closed: no read possible is no page, and the operator is told so in neutral words.
        Assert.True(status == HttpStatusCode.Forbidden, h.Log.Explain($"Expected 403, got {(int)status}."));
        Assert.DoesNotContain(PageRequestProbePage.Body, body, StringComparison.Ordinal);
        Assert.Equal(0, h.Effects.Initialized);
        Assert.Contains(WebUtility.HtmlEncode(PageRequestRefusalMessages.Unverified), body, StringComparison.Ordinal);

        // Recorded under its own reason, never one that means the directory said no.
        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("Unverified", audit.GetProperty("reason").GetString());
        Assert.Equal("PageRequest", audit.GetProperty("trigger").GetString());
        Assert.False(audit.TryGetProperty("removedGroupSids", out _));
        Assert.Single(h.Log.Warnings, w => w.Contains("Page request for " + OperatorName + " refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnexpectedExceptionInTheCheck_RefusesThePageAsUnverified()
    {
        // A sign-in whose claims cannot be read throws where the check reads its account SID: a failure nothing anticipated.
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);

        await using var host = await h.StartHostAsync(new UnreadableClaimsPrincipal(Operator(SectionGroupSid, DomainUsersSid)));
        var (status, body, _) = await host.GetAsync(ProbeRoute);

        Assert.True(status == HttpStatusCode.Forbidden, h.Log.Explain($"Expected 403, got {(int)status}."));
        Assert.DoesNotContain(PageRequestProbePage.Body, body, StringComparison.Ordinal);
        Assert.Equal(0, h.Effects.Initialized);
        Assert.Contains(WebUtility.HtmlEncode(PageRequestRefusalMessages.Unverified), body, StringComparison.Ordinal);

        var audit = Assert.Single(h.AuditEvents()).RootElement;
        Assert.Equal("Unverified", audit.GetProperty("reason").GetString());
        Assert.Equal("PageRequest", audit.GetProperty("trigger").GetString());
        Assert.Contains(UnreadableClaimsPrincipal.Failure, audit.GetProperty("error").GetString(), StringComparison.Ordinal);
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    /// <summary>A signed-in principal whose claims throw when they are looked up.</summary>
    private sealed class UnreadableClaimsPrincipal(ClaimsPrincipal user)
        : ClaimsPrincipal(user.Identities.Select(identity => new UnreadableIdentity(identity)).ToList())
    {
        public const string Failure = "The sign-in's claims could not be read (stand-in).";

        public override Claim? FindFirst(string type) => throw new InvalidOperationException(Failure);
    }

    /// <summary>An identity whose account SID throws when it is looked up.</summary>
    private sealed class UnreadableIdentity(ClaimsIdentity identity) : ClaimsIdentity(identity)
    {
        public override IEnumerable<Claim> FindAll(string type) =>
            type == ClaimTypes.PrimarySid ? throw new InvalidOperationException(UnreadableClaimsPrincipal.Failure) : base.FindAll(type);
    }

    [Fact]
    public async Task TheRecordedAnswerIsReusedInsideTheInterval()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        await using var host = await h.StartHostAsync(Operator(SectionGroupSid, DomainUsersSid));

        var first = await host.GetAsync(ProbeRoute);
        h.Clock.Advance(h.Options.Interval - TimeSpan.FromSeconds(1));
        var second = await host.GetAsync(ProbeRoute);

        // Both rendered; the second was confirmed by the first's answer, without a read of its own.
        Assert.True(first.Status == HttpStatusCode.OK && second.Status == HttpStatusCode.OK, h.Log.Explain("Expected two 200s."));
        Assert.Equal(2, h.Effects.Initialized);
        _ = h.Directory.Received(1).GetMembershipAsync(AnySid, AnyDomain, AnyToken);

        // One interval after that read started, its answer confirms nothing any more.
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        var third = await host.GetAsync(ProbeRoute);

        Assert.Equal(HttpStatusCode.OK, third.Status);
        Assert.Equal(3, h.Effects.Initialized);
        _ = h.Directory.Received(2).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task TheOffSwitch_LetsEveryPageThroughWithoutReadingAnything()
    {
        using var h = new Harness(enabled: false);
        h.Grant("MailboxPermissions", SectionGroupSid);

        // Enabled, this answer would refuse the page.
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        await using var host = await h.StartHostAsync(Operator(SectionGroupSid, DomainUsersSid));
        var (status, body, _) = await host.GetAsync(ProbeRoute);

        Assert.True(status == HttpStatusCode.OK, h.Log.Explain($"Expected 200, got {(int)status}."));
        Assert.Contains(PageRequestProbePage.Body, body, StringComparison.Ordinal);
        Assert.Equal(1, h.Effects.Initialized);
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
        h.Directory.DidNotReceiveWithAnyArgs().TranslateGroupName(default!);
        Assert.Empty(h.AuditEvents());
    }

    [Fact]
    public async Task ARequestThatRendersNoPage_IsNotChecked()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);
        await using var host = await h.StartHostAsync(Operator(SectionGroupSid, DomainUsersSid));

        // The same principal a page would be refused for; this endpoint is not a page.
        var (status, body, _) = await host.GetAsync(NotAPageRoute);

        Assert.True(status == HttpStatusCode.OK, h.Log.Explain($"Expected 200, got {(int)status}."));
        Assert.Equal(NotAPageBody, body);
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
        Assert.Empty(h.AuditEvents());
    }

    [Fact]
    public async Task AnUnauthenticatedRequest_IsNotChecked()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, DomainUsersSid);

        // Nothing to confirm: an anonymous principal carries no group. (In the app every page also
        // requires authorization, so such a request never reaches a page there.)
        await using var host = await h.StartHostAsync(user: null);
        var (status, body, _) = await host.GetAsync(ProbeRoute);

        Assert.True(status == HttpStatusCode.OK, h.Log.Explain($"Expected 200, got {(int)status}."));
        Assert.Contains(PageRequestProbePage.Body, body, StringComparison.Ordinal);
        _ = h.Directory.DidNotReceive().GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    // ------------------------------------------------------------------ the recorded answers

    [Fact]
    public async Task ARecordedAnswerNeverRefuses_RestoredAccessIsSeenAtTheNextRequest()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            Task.FromResult(Membership(enabled: true, DomainUsersSid)),
            Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)));
        var user = Operator(SectionGroupSid, DomainUsersSid);

        var refused = await h.AccessCheck.CheckPageRequestAsync(user, Ct);

        // Access restored inside the interval. The recorded answer would refuse, so it is read again.
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        var restored = await h.AccessCheck.CheckPageRequestAsync(user, Ct);
        var again = await h.AccessCheck.CheckPageRequestAsync(user, Ct);

        Assert.Equal(CircuitRevocationReason.MembershipChanged, refused.RefusalReason);
        Assert.True(restored.IsConfirmed);
        Assert.True(again.IsConfirmed);
        _ = h.Directory.Received(2).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task ARecordedAnswerIsComparedWithTheSettingsAsTheyAreNow()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);

        // The token still carries a group the directory no longer has, which no setting grants yet.
        var user = Operator(SectionGroupSid, LaterGrantedGroupSid, DomainUsersSid);
        Assert.True((await h.AccessCheck.CheckPageRequestAsync(user, Ct)).IsConfirmed);

        // Granting it makes it consulted. An answer - not a verdict - was recorded, so the next request
        // compares the group too, and the refusal it leads to is a fresh read's.
        h.Grant("CalendarPermissions", LaterGrantedGroupSid);
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        var verdict = await h.AccessCheck.CheckPageRequestAsync(user, Ct);

        Assert.Equal(CircuitRevocationReason.MembershipChanged, verdict.RefusalReason);
        Assert.Equal(new[] { LaterGrantedGroupSid }, verdict.RemovedGroupSids);
        _ = h.Directory.Received(2).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task TheCircuitChecksNeverUseARecordedAnswer()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var user = Operator(SectionGroupSid, DomainUsersSid);

        Assert.True((await h.AccessCheck.CheckPageRequestAsync(user, Ct)).IsConfirmed);

        // aud-a29b's interval loop and aud-a29c's open check read the directory every time, however
        // fresh the recorded answer - here a page request's, which the two share - is.
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        ((Microsoft.AspNetCore.Components.Authorization.IHostEnvironmentAuthenticationStateProvider)provider)
            .SetAuthenticationState(Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(user)));

        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.True(await provider.CheckAtCircuitOpenAsync());

        _ = h.Directory.Received(3).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
        Assert.False(revocation.IsRevoked);
    }

    [Fact]
    public async Task AReadByACircuitCheck_ConfirmsTheNextPageRequests_WithoutALookup()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var user = Operator(SectionGroupSid, DomainUsersSid);

        using var provider = h.Provider(new CircuitRevocation());
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));

        // The two checks share every answer: the tab's read confirms the page requests inside its interval.
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True((await h.AccessCheck.CheckPageRequestAsync(user, Ct)).IsConfirmed);
        Assert.True((await h.AccessCheck.CheckPageRequestAsync(user, Ct)).IsConfirmed);
        _ = h.Directory.Received(1).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task APageRequestsConfirmation_IsWhatATabWhoseReadFails_FallsBackOn()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            _ => throw new DirectoryUnavailableException("no domain controller answered"));
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.True((await h.AccessCheck.CheckPageRequestAsync(user, Ct)).IsConfirmed);
        h.Clock.Advance(TimeSpan.FromSeconds(10));

        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.False(revocation.IsRevoked);
        Assert.Equal(1, h.Revalidator.FallbackCount);
    }

    [Fact]
    public async Task ATabsCheckThatSeesTheAccountDisabled_RefusesTheNextPageRequestInsideTheInterval_BeforeThePageInitialises()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            Task.FromResult(Membership(enabled: false, SectionGroupSid, DomainUsersSid)));
        var user = Operator(SectionGroupSid, DomainUsersSid);
        await using var host = await h.StartHostAsync(user);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(ProbeRoute)).Status);
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.AccountDisabled, revocation.Reason);

        // Well inside the interval of the page request's own confirmation: the tab's newer answer is the one decided on.
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        var (status, body, _) = await host.GetAsync(ProbeRoute);

        Assert.True(status == HttpStatusCode.Forbidden, h.Log.Explain($"Expected 403, got {(int)status}."));
        Assert.Contains(WebUtility.HtmlEncode(PageRequestRefusalMessages.For(CircuitRevocationReason.AccountDisabled)), body, StringComparison.Ordinal);
        Assert.Equal(1, h.Effects.Initialized);
        var page = Assert.Single(h.AuditEvents(), audit => audit.RootElement.GetProperty("trigger").GetString() == "PageRequest");
        Assert.Equal("AccountDisabled", page.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task APageRequestThatSeesTheAccountDisabled_EndsATabWhoseNextReadFails_NotKeptOnItsOlderAnswer()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            _ => Task.FromResult(Membership(enabled: false, SectionGroupSid, DomainUsersSid)),
            _ => throw new DirectoryUnavailableException("no domain controller answered"));
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        // The tab's answer has aged out for a page request, and is still inside the window the tab may fall back on.
        h.Clock.Advance(h.Options.Interval);
        var page = await h.AccessCheck.CheckPageRequestAsync(user, Ct);
        Assert.Equal(CircuitRevocationReason.AccountDisabled, page.RefusalReason);
        h.Clock.Advance(TimeSpan.FromSeconds(5));

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.AccountDisabled, revocation.Reason);
        _ = h.Directory.Received(3).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task AFailedRead_FallsBackToTheRecordedAnswer_AndTheSessionIsKept()
    {
        // sweep-c item 15. A read that failed forgot the account's answer, so one failed lookup ended the session. Now the
        // answer read moments before stands in for it, and is counted.
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            _ => throw new DirectoryUnavailableException("no domain controller answered"));
        var user = Operator(SectionGroupSid, DomainUsersSid);

        Assert.True((await h.AccessCheck.CheckPageRequestAsync(user, Ct)).IsConfirmed);

        // The directory stops answering; the tab's interval check finds out first, and keeps its session.
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.False(revocation.IsRevoked);
        Assert.Equal(1, h.Revalidator.FallbackCount);

        // Inside the interval of the good answer, which was kept: the page is confirmed without a read.
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True((await h.AccessCheck.CheckPageRequestAsync(user, Ct)).IsConfirmed);
        _ = h.Directory.Received(2).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task AHungDirectory_WithAnAnswerFromTheLastCheck_KeepsTheSession()
    {
        // The 10-30 shape: ADWS held a call for two minutes. The tab's previous check, one interval ago, recorded an answer;
        // this check's read never answers and times out - the session stays, from that answer.
        using var h = new Harness(lookupTimeout: TimeSpan.FromMilliseconds(300));
        h.Grant("MailboxPermissions", SectionGroupSid);
        var hung = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            _ => hung.Task);
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        h.Clock.Advance(h.Options.Interval);
        var kept = await provider.ValidateAsync(user, "Interval", Ct);

        Assert.True(kept);
        Assert.False(revocation.IsRevoked);
        Assert.Equal(1, h.Revalidator.FallbackCount);
    }

    [Fact]
    public async Task AHungDirectory_WithNoAnswerRecorded_EndsTheSession()
    {
        using var h = new Harness(lookupTimeout: TimeSpan.FromMilliseconds(300));
        h.Grant("MailboxPermissions", SectionGroupSid);
        var hung = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(_ => hung.Task);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.False(await provider.ValidateAsync(Operator(SectionGroupSid, DomainUsersSid), "CircuitOpened", Ct));

        Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);
        Assert.Equal(0, h.Revalidator.FallbackCount);
    }

    [Fact]
    public async Task AReadThatSucceedsAfterTheChecksBoundSettledIt_RecordsNothing_AndTheNextPageRequestReadsAgain()
    {
        // No answer recorded yet. The check's read is slow, and its bound settles the check as failed; the directory's
        // "member" then arrives, its continuation running on as the answer is delivered.
        using var h = new Harness(lookupTimeout: TimeSpan.FromMilliseconds(300));
        h.Grant("MailboxPermissions", SectionGroupSid);
        var late = new TaskCompletionSource<OperatorDirectoryMembership>();
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => late.Task,
            _ => throw new DirectoryUnavailableException("no domain controller answered"));
        var user = Operator(SectionGroupSid, DomainUsersSid);

        var refused = await h.AccessCheck.CheckPageRequestAsync(user, Ct);
        Assert.Equal(AccessCheckOutcome.Unverified, refused.Outcome);

        // The lookup's own bound runs from its creation, just after the caller's: the answer comes once that has ended too.
        for (var i = 0; i < 500 && !h.AccessCheck.LookupEndedAndReadHeldFor(OperatorSid); i++)
            await Task.Delay(10, Ct);
        Assert.True(h.AccessCheck.LookupEndedAndReadHeldFor(OperatorSid), "The lookup did not end at its bound.");
        late.SetResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid));

        // The lookup ended at its bound and published nothing, so the next page request is not confirmed from it: it
        // reads, and the directory's failure refuses it.
        Assert.Empty(h.AccessCheck.RecordedAccountSids);
        var next = await h.AccessCheck.CheckPageRequestAsync(user, Ct);
        Assert.Equal(AccessCheckOutcome.Unverified, next.Outcome);
        Assert.Empty(h.AccessCheck.RecordedAccountSids);
        _ = h.Directory.Received(2).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Theory]
    [InlineData("the answer takes the lock first")]
    [InlineData("the timeout takes the lock first")]
    public async Task AnAnswerAtTheChecksBound_WithItsTimeoutPendingToo_IsOneFailedRead_ChargedOnce(string order)
    {
        // A check with an answer recorded by the previous one. The next check's "member" comes once its time is up,
        // while its timeout is waiting to settle it as well: whichever takes the lock first, the check is one failed
        // read - the late answer is not recorded and does not start the count again - so the check after it, failing
        // too, is the second in a row and ends the session.
        using var h = new Harness(lookupTimeout: TimeSpan.FromMilliseconds(300));
        var gates = new SettlingGates(h);
        h.Grant("MailboxPermissions", SectionGroupSid);
        var recorded = Membership(enabled: true, SectionGroupSid, DomainUsersSid);
        var late = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(recorded),
            _ => late.Task,
            _ => throw new DirectoryUnavailableException("no domain controller answered"));
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var captured = new HashSet<AuthorizationGrant>();

        Assert.True((await h.Revalidator.RevalidateAsync(user, captured, Ct)).IsValid);

        gates.Armed = true;
        var racing = h.Revalidator.RevalidateAsync(user, captured, Ct);
        await WaitForReadsAsync(h, 2);

        // The check's time is up when the answer comes; then both paths are at the lock, and each is let go in turn.
        h.Clock.Advance(h.Options.LookupTimeout);
        late.SetResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid, LaterGrantedGroupSid));
        var verdict = await gates.SettleAsync(racing, order == "the answer takes the lock first");

        Assert.True(verdict.IsValid);
        Assert.True(verdict.FromRecordedAnswer);
        Assert.Equal(1, h.Revalidator.FallbackCount);
        Assert.Same(recorded, h.Revalidator.RecordedMembershipFor(OperatorSid));

        var next = await h.Revalidator.RevalidateAsync(user, captured, Ct);
        Assert.Equal(CircuitRevocationReason.LookupFailed, next.Reason);
        Assert.Equal(2, h.Revalidator.FallbackCount);
    }

    [Theory]
    [InlineData("the answer takes the lock first")]
    [InlineData("the timeout takes the lock first")]
    public async Task ADisabledAnswerThatCameInTime_EndsTheSession_ThoughItsPublicationWaitedPastTheBound(string order)
    {
        // A check with an "enabled" answer recorded by the previous one. The next check's "disabled" comes just inside
        // its time, and its publication waits for the lock until the time is up: whichever path takes the lock first,
        // the denial is the check's result, never a fallback to the older answer.
        using var h = new Harness(lookupTimeout: TimeSpan.FromMilliseconds(300));
        var gates = new SettlingGates(h);
        h.Grant("MailboxPermissions", SectionGroupSid);
        var late = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            _ => late.Task);
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var captured = new HashSet<AuthorizationGrant>();

        Assert.True((await h.Revalidator.RevalidateAsync(user, captured, Ct)).IsValid);

        gates.Armed = true;
        var racing = h.Revalidator.RevalidateAsync(user, captured, Ct);
        await WaitForReadsAsync(h, 2);

        h.Clock.Advance(h.Options.LookupTimeout - TimeSpan.FromMilliseconds(1));
        late.SetResult(Membership(enabled: false, SectionGroupSid, DomainUsersSid));
        var verdict = await gates.SettleAsync(racing, order == "the answer takes the lock first");

        Assert.Equal(CircuitRevocationReason.AccountDisabled, verdict.Reason);
        Assert.False(verdict.FromRecordedAnswer);
        Assert.Equal(0, h.Revalidator.FallbackCount);
        Assert.False(h.Revalidator.RecordedMembershipFor(OperatorSid)!.AccountEnabled);
    }

    // Holds both paths that can settle one check at the lock, then - once the check's time is up - lets them go one
    // at a time, each seen to finish before the next. Every gate fails the test if it expires.
    private sealed class SettlingGates
    {
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
        private readonly Harness _h;
        private readonly Dictionary<CircuitMembershipRevalidator.SettlingPath, (ManualResetEventSlim Waiting, ManualResetEventSlim Release, ManualResetEventSlim Settled)> _gates = new()
        {
            [CircuitMembershipRevalidator.SettlingPath.Publication] = (new(), new(), new()),
            [CircuitMembershipRevalidator.SettlingPath.Timeout] = (new(), new(), new()),
        };
        private volatile bool _expired;
        private volatile bool _armed;

        public SettlingGates(Harness h)
        {
            _h = h;
            h.BeforeSettling = path =>
            {
                if (!Armed)
                    return;

                _gates[path].Waiting.Set();
                if (!_gates[path].Release.Wait(Limit))
                    _expired = true;
            };
            h.AfterSettling = path =>
            {
                if (Armed)
                    _gates[path].Settled.Set();
            };
        }

        public bool Armed
        {
            get => _armed;
            set => _armed = value;
        }

        public async Task<MembershipRevalidationResult> SettleAsync(Task<MembershipRevalidationResult> racing, bool answerFirst)
        {
            var publication = CircuitMembershipRevalidator.SettlingPath.Publication;
            var timeout = CircuitMembershipRevalidator.SettlingPath.Timeout;
            Assert.True(_gates[publication].Waiting.Wait(Limit, Ct), "The answer's publication did not come to the lock.");
            Assert.True(_gates[timeout].Waiting.Wait(Limit, Ct), "The check's timeout did not come to the lock.");

            // Both are held; the check's time is now up, whenever the answer came.
            _h.Clock.Advance(_h.Options.LookupTimeout);
            foreach (var path in answerFirst ? new[] { publication, timeout } : new[] { timeout, publication })
            {
                _gates[path].Release.Set();
                Assert.True(_gates[path].Settled.Wait(Limit, Ct), $"The {path} path did not finish settling.");
            }

            var verdict = await racing.WaitAsync(Limit, Ct);
            Armed = false;
            Assert.False(_expired, "A settling path was held until its gate expired.");
            return verdict;
        }
    }

    [Fact]
    public async Task TwoFailedChecksInARow_EndTheSession()
    {
        // The window holds the previous check's answer, never one two checks old: a directory that stays down ends the
        // session at its second failed check, as the interval bound means.
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            _ => throw new DirectoryUnavailableException("no domain controller answered"));
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        h.Clock.Advance(h.Options.Interval);
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        h.Clock.Advance(h.Options.Interval);

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);
    }

    [Fact]
    public async Task TwoFailedChecksInARow_EndTheSession_WithAThirtySecondIntervalAndASixtySecondTimeout()
    {
        // rev-b5. The supported shortest interval with the longest timeout: the recorded answer's window is 30 + 60 + 60 =
        // 150 s, so the answer read at t=0 is still inside it at t=30, 60, 90 and 120. Two failed checks in a row end the
        // session all the same - the second, at t=60.
        using var h = new Harness(lookupTimeout: TimeSpan.FromSeconds(60), interval: TimeSpan.FromSeconds(30));
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            _ => throw new DirectoryUnavailableException("no domain controller answered"));
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        h.Clock.Advance(h.Options.Interval);
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));   // the first failure: the recorded answer stands in
        Assert.Equal(1, h.Revalidator.FallbackCount);
        h.Clock.Advance(h.Options.Interval);

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));  // the second in a row: the session ends
        Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);
    }

    [Fact]
    public async Task AFreshReadBetweenTwoFailures_StartsTheCountAgain()
    {
        using var h = new Harness(lookupTimeout: TimeSpan.FromSeconds(60), interval: TimeSpan.FromSeconds(30));
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            _ => throw new DirectoryUnavailableException("no domain controller answered"),
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            _ => throw new DirectoryUnavailableException("no domain controller answered"));
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        foreach (var _ in Enumerable.Range(0, 3))
        {
            h.Clock.Advance(h.Options.Interval);
            Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        }
        Assert.False(revocation.IsRevoked);
    }

    // ------------------------------------------------------------------ a read asks a second domain controller before it fails

    private const string OperatorDn = "CN=Operator,OU=Staff,DC=contoso,DC=test";
    private const string Dc1 = "dc1.contoso.test";
    private const string Dc2 = "dc2.contoso.test";

    // The re-check over the real membership read and a stand-in domain of two controllers. Nothing is substituted between
    // the check and the controllers, so what is counted is what the read itself reports. The read's own clock - the
    // window between forced rediscoveries, and how long a slot has been held - is a stand-in the test moves.
    private static (Harness Harness, StandInDomain Domain, StandInDomain.Controller Dc1, StandInDomain.Controller Dc2, D7Clock ReadClock)
        TwoControllers(TimeSpan lookupTimeout)
    {
        var domain = new StandInDomain();
        var dc1 = domain.Add(Dc1);
        var dc2 = domain.Add(Dc2);
        domain.WithAccount(OperatorSid, OperatorDn, enabled: true, SectionGroupSid, DomainUsersSid);

        var readClock = new D7Clock();
        var harness = new Harness(
            lookupTimeout: lookupTimeout, interval: TimeSpan.FromSeconds(30),
            directory: new OperatorMembershipDirectory(domain.OpenSession, _ => null) { Clock = readClock });
        harness.Grant("MailboxPermissions", SectionGroupSid);
        return (harness, domain, dc1, dc2, readClock);
    }

    // The server each directory command so far named, in order: the discoveries, which name none, left out.
    private static IReadOnlyList<string?> Asked(StandInDomain domain) =>
        domain.Calls.Where(c => c.Command != "Get-ADDomainController").Select(c => c.Server).ToList();

    [Fact]
    public async Task ARead_TheSecondControllerAnswered_IsAnAnswer_AndChargesNoFailedRead()
    {
        var (h, domain, dc1, dc2, readClock) = TwoControllers(SlowReadLookupTimeout);
        using var harness = h;
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        // Down for maintenance, and still the controller the locator hands out: this check's read is not answered by
        // it and is answered by the other.
        StandInDomain.TakeDown(dc1);
        h.Clock.Advance(h.Options.Interval);
        var recovered = await h.TabCheckAsync(user);

        Assert.True(recovered.IsValid);
        Assert.False(recovered.FromRecordedAnswer, "The recorded answer stood in for a read the second controller had answered.");
        Assert.Equal(0, h.Revalidator.FallbackCount);
        Assert.Equal([Dc1, Dc1, Dc1, Dc2, Dc2], domain.AccountReadServers);

        // Nothing was charged for it. The next read is answered by neither controller and is the FIRST failed read in
        // a row: the session is kept. Had the recovered read been charged, this one would be the second and would end it.
        dc1.AnswersLocator = true;
        dc2.Down = true;
        h.Clock.Advance(h.Options.Interval);
        readClock.Advance(OperatorMembershipDirectory.RediscoveryWindow);

        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.False(revocation.IsRevoked);
        Assert.Equal(1, h.Revalidator.FallbackCount);
        Assert.Empty(h.AuditEvents());
    }

    [Fact]
    public async Task ARead_NeitherControllerAnswered_IsOneFailedRead_AndTheSecondSuchReadInARowEndsTheSession()
    {
        var (h, domain, dc1, dc2, readClock) = TwoControllers(SlowReadLookupTimeout);
        using var harness = h;
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        var before = Asked(domain).Count;

        // The controller the locator hands out is down, and the one a fresh discovery names cannot be contacted either.
        StandInDomain.TakeDown(dc1);
        dc2.Down = true;
        h.Clock.Advance(h.Options.Interval);

        // One read, both controllers asked, neither answered: ONE failed read. The recorded answer stands in, the session is kept.
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.False(revocation.IsRevoked);
        Assert.Equal(1, h.Revalidator.FallbackCount);
        Assert.Empty(h.AuditEvents());
        Assert.Equal([Dc1, Dc2], Asked(domain).Skip(before));

        // The next read is answered by neither again - the second failed read in a row - and the session ends, as two
        // failed reads in a row ended it before a second controller was ever asked.
        dc1.AnswersLocator = true;
        h.Clock.Advance(h.Options.Interval);
        readClock.Advance(OperatorMembershipDirectory.RediscoveryWindow);

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);
        Assert.Equal([Dc1, Dc2, Dc2, Dc1], Asked(domain).Skip(before));

        // The audit line of the ended session says which controllers the failed read asked, for what, and that
        // neither answered - with each one's own failure in full.
        var error = Assert.Single(h.AuditEvents()).RootElement.GetProperty("error").GetString();
        Assert.Contains("could not be read for 2 access re-checks in a row", error, StringComparison.Ordinal);
        Assert.Contains(
            $"Asked: {Dc2} for the route to the account's domain, which did not answer; {Dc1} for the route to the account's domain, which did not answer.",
            error, StringComparison.Ordinal);
        Assert.Contains($"{Dc2} did not answer: ", error, StringComparison.Ordinal);
        Assert.Contains($"{Dc1} did not answer: ", error, StringComparison.Ordinal);
        Assert.Contains(StandInDomain.Unreachable, error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARead_NeitherControllerAnswered_WithNoAnswerToStandIn_EndsTheSession_NeverAsStillAMember()
    {
        var (h, domain, dc1, dc2, _) = TwoControllers(SlowReadLookupTimeout);
        using var harness = h;
        StandInDomain.TakeDown(dc1);
        dc2.Down = true;
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.False(await provider.ValidateAsync(Operator(SectionGroupSid, DomainUsersSid), "CircuitOpened", Ct));

        Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);
        Assert.Equal(0, h.Revalidator.FallbackCount);
        var error = Assert.Single(h.AuditEvents()).RootElement.GetProperty("error").GetString();
        Assert.Contains(
            $"Asked: {Dc1} for the route to the account's domain, which did not answer; {Dc2} for the route to the account's domain, which did not answer.",
            error, StringComparison.Ordinal);

        // Both were asked, each once, and the domain's own name never: a controller that was asked had not answered.
        Assert.Equal([Dc1, Dc2], domain.Calls.Where(c => c.Command == "Get-ADRootDSE").Select(c => c.Server));
        Assert.DoesNotContain(domain.Calls, c => c.Command == "Get-ADUser");
    }

    [Fact]
    public async Task ADeletedAccount_TheFirstControllerSaysSo_IsAFailedRead_AndASecondThatStillHoldsItNeverKeepsTheSessionOpen()
    {
        var (h, domain, dc1, dc2, _) = TwoControllers(SlowReadLookupTimeout);
        using var harness = h;
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        var before = domain.Calls.Count;

        // The account is deleted. The controller the locator hands out knows; the other has not heard yet, and would
        // still answer for the account with every group it had - and a fresh discovery, were one made, would name it.
        dc1.Accounts.Remove(OperatorSid);
        Assert.True(dc2.Accounts.ContainsKey(OperatorSid));
        domain.Discovers = call => call.Forced ? Dc2 : null;

        // "No such account" is the read's failure, as it always was: the first is forgiven from the recorded answer,
        // the second in a row ends the session.
        h.Clock.Advance(h.Options.Interval);
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(1, h.Revalidator.FallbackCount);
        h.Clock.Advance(h.Options.Interval);

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);

        // The second controller was never asked, and nothing was told to discover again.
        var calls = domain.Calls.Skip(before).ToList();
        Assert.DoesNotContain(calls, c => c.Server == Dc2);
        Assert.DoesNotContain(calls, c => c.Forced);

        // The audit line says what happened: the controller answered.
        var error = Assert.Single(h.AuditEvents()).RootElement.GetProperty("error").GetString();
        Assert.Contains($"{Dc1} answered: ", error, StringComparison.Ordinal);
        Assert.Contains("Cannot find an object with identity", error, StringComparison.Ordinal);
        Assert.DoesNotContain("did not answer", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADisabledAccount_TheFirstControllerSaysSoAndThenCannotBeContacted_EndsTheSession_AfterAFailedReadAsWell()
    {
        var (h, domain, dc1, dc2, _) = TwoControllers(SlowReadLookupTimeout);
        using var harness = h;
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        // One failed read is already charged: forgiven from the recorded answer.
        dc1.AnswersWith = "A local error has occurred.";
        h.Clock.Advance(h.Options.Interval);
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(1, h.Revalidator.FallbackCount);
        dc1.AnswersWith = null;
        var before = domain.Calls.Count;

        // The account is disabled. The first controller says so to the lookup by SID and then cannot be contacted for the
        // group read; the second has not heard, and would answer enabled and a member.
        dc1.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: false, [SectionGroupSid, DomainUsersSid]);
        domain.OnCommand = call =>
        {
            if (call.Command == "Get-ADUser" && call.Server == Dc1 && call.Parameters.ContainsKey("SearchBase"))
                StandInDomain.TakeDown(dc1);
        };
        h.Clock.Advance(h.Options.Interval);

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.AccountDisabled, revocation.Reason);
        Assert.Equal(1, h.Revalidator.FallbackCount);
        var calls = domain.Calls.Skip(before).ToList();
        Assert.DoesNotContain(calls, c => c.Server == Dc2);
        Assert.DoesNotContain(calls, c => c.Forced);
        Assert.True(dc2.Accounts[OperatorSid].Enabled);
    }

    [Theory(Timeout = 30000)]
    [InlineData("a membership")]
    [InlineData("no such account")]
    public async Task TheAccountsGroupReadHeldPastTheChecksBound_ChangesNothingWhenItReturns(string lateAnswer)
    {
        var (h, domain, dc1, _, _) = TwoControllers(TimeSpan.FromSeconds(2));
        using var harness = h;
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        // The final account command - the group read - is held past the check's bound.
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        domain.OnCommand = call =>
        {
            if (call.Command == "Get-ADUser" && call.Parameters.ContainsKey("SearchBase"))
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(20), CancellationToken.None);
            }
        };
        h.Clock.Advance(h.Options.Interval);

        var check = provider.ValidateAsync(user, "Interval", Ct);
        Assert.True(held.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the group read.");

        // The bound settles the check: one failed read, forgiven from the recorded answer.
        Assert.True(await check.WaitAsync(TimeSpan.FromSeconds(15), Ct));
        Assert.Equal(1, h.Revalidator.FallbackCount);

        // Then the held command returns, with the account as it was or with no such account.
        domain.OnCommand = null;
        if (lateAnswer == "no such account")
            dc1.Accounts.Remove(OperatorSid);
        release.Set();
        var directory = Assert.IsType<OperatorMembershipDirectory>(h.Directory);
        while (directory.FreeSlots != OperatorMembershipDirectory.MaxConcurrentLookups)
            await Task.Delay(10, Ct);

        // Nothing changed: no further charge, and no fresh answer to confirm a page with. (A moment is given for a late
        // answer that did get through to show itself.) The tab's next check reads, and a failed read there is the second
        // in a row.
        for (var i = 0; i < 50 && h.Revalidator.FallbackCount == 1; i++)
            await Task.Delay(10, Ct);
        Assert.Equal(1, h.Revalidator.FallbackCount);
        Assert.Null(h.AccessCheck.UsableAnswerFor(OperatorSid));
        dc1.AnswersWith = "A local error has occurred.";
        var before = domain.Calls.Count;
        var page = await h.TabCheckAsync(user);

        Assert.Equal(CircuitRevocationReason.LookupFailed, page.Reason);
        Assert.Contains("could not be read for 2 access re-checks in a row", page.Detail, StringComparison.Ordinal);
        Assert.True(domain.Calls.Count > before, "The tab's check was decided without a read.");
    }

    [Fact(Timeout = 30000)]
    public async Task AFirstControllerThatStaysSilent_TimesTheCheckOut_AsOneFailedRead_AndTwoInARowEndTheSession_WithNothingRediscovered()
    {
        // The check's own time is short and real; the read's clock, which bounds the window between forced
        // rediscoveries, is the stand-in the test moves - past where any second controller could have been sought.
        var (h, domain, dc1, _, readClock) = TwoControllers(TimeSpan.FromSeconds(3));
        using var harness = h;
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        var discoveries = domain.Discoveries.Count;

        // The controller the locator hands out neither answers nor refuses, and a fresh discovery would name the
        // other - which still holds the account as it was.
        dc1.Hangs = true;
        dc1.AnswersLocator = false;
        h.Clock.Advance(h.Options.Interval);

        var check = provider.ValidateAsync(user, "Interval", Ct);
        Assert.True(domain.Hung.Wait(TimeSpan.FromSeconds(10), Ct), "The read never reached the first controller.");
        readClock.Advance(TimeSpan.FromSeconds(59));

        // The check's own bound ends it: one failed read, forgiven from the recorded answer as the first in a row.
        Assert.True(await check.WaitAsync(TimeSpan.FromSeconds(15), Ct));
        Assert.False(revocation.IsRevoked);
        Assert.Equal(1, h.Revalidator.FallbackCount);

        // Nothing was rediscovered, so what Windows remembers is as it was, and no other controller was asked.
        Assert.All(domain.Discoveries.Skip(discoveries), discovery => Assert.False(discovery.Forced));
        Assert.Equal(Dc1, domain.Cached);
        Assert.DoesNotContain(Dc2, domain.AccountReadServers);

        // The next check asks the same controller, which is still silent: the second failed read in a row ends the
        // session, as before a second controller was ever asked. (Moments later, so the recorded answer is still within
        // the fallback window and what ends the session is the count, not the answer's age.)
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        readClock.Advance(OperatorMembershipDirectory.RediscoveryWindow);
        Assert.False(await provider.ValidateAsync(user, "Interval", Ct).WaitAsync(TimeSpan.FromSeconds(15), Ct));
        Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);
        var error = Assert.Single(h.AuditEvents()).RootElement.GetProperty("error").GetString();
        Assert.Contains("could not be read for 2 access re-checks in a row", error, StringComparison.Ordinal);
        Assert.Contains($"The directory did not answer within 3 seconds. Asked: {Dc1} for the account, which had not answered yet.", error, StringComparison.Ordinal);
        Assert.All(domain.Discoveries.Skip(discoveries), discovery => Assert.False(discovery.Forced));
        Assert.Equal(Dc1, domain.Cached);
        Assert.DoesNotContain(Dc2, domain.AccountReadServers);
    }

    [Theory(Timeout = 30000)]
    [InlineData("no such account")]
    [InlineData("the account disabled")]
    [InlineData("a group the session came through taken away")]
    public async Task ASlowFirstController_DecidesTheCheck_AndASecondThatStillSaysMemberIsNeverAsked(string firstAnswers)
    {
        var (h, domain, dc1, _, readClock) = TwoControllers(SlowReadLookupTimeout);
        using var harness = h;
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        // The change has reached the controller the locator hands out, which is slow; the other has not heard of it
        // and still holds the account as it was.
        switch (firstAnswers)
        {
            case "no such account":
                dc1.Accounts.Remove(OperatorSid);
                break;
            case "the account disabled":
                dc1.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: false, [SectionGroupSid, DomainUsersSid]);
                break;
            default:
                dc1.Accounts[OperatorSid] = new StandInDomain.Account(OperatorDn, Enabled: true, [DomainUsersSid]);
                break;
        }

        dc1.Slow = true;
        dc1.AnswersLocator = false;
        var discoveries = domain.Discoveries.Count;
        h.Clock.Advance(h.Options.Interval);

        var check = provider.ValidateAsync(user, "Interval", Ct);
        while (domain.Hanging < 1)
            await Task.Delay(10, Ct);
        readClock.Advance(TimeSpan.FromSeconds(50));
        await Task.Delay(100, Ct);
        Assert.False(check.IsCompleted);

        // The first answers fifty seconds in, and what it says decides the check. No other controller was asked.
        dc1.LetGo();
        var kept = await check.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.DoesNotContain(Dc2, domain.AccountReadServers);
        Assert.All(domain.Discoveries.Skip(discoveries), discovery => Assert.False(discovery.Forced));

        if (firstAnswers == "no such account")
        {
            // One failed read, forgiven from the recorded answer. Nothing was rediscovered for it, so the next check
            // asks the same controller Windows remembers - nothing here sets it - and that is the second failed read
            // in a row, which ends the session.
            Assert.True(kept);
            Assert.Equal(1, h.Revalidator.FallbackCount);
            Assert.Equal(Dc1, domain.Cached);
            h.Clock.Advance(h.Options.Interval);
            readClock.Advance(OperatorMembershipDirectory.RediscoveryWindow);

            Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
            Assert.DoesNotContain(Dc2, domain.AccountReadServers);
            Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);
            var error = Assert.Single(h.AuditEvents()).RootElement.GetProperty("error").GetString();
            Assert.Contains("could not be read for 2 access re-checks in a row", error, StringComparison.Ordinal);
            Assert.Contains($"{Dc1} answered: ", error, StringComparison.Ordinal);
        }
        else
        {
            Assert.False(kept);
            Assert.Equal(
                firstAnswers == "the account disabled" ? CircuitRevocationReason.AccountDisabled : CircuitRevocationReason.MembershipChanged,
                revocation.Reason);
            Assert.Equal(0, h.Revalidator.FallbackCount);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task WhenTheSecondControllersCommandNeverReturns_TheCheckStillEndsAtItsBound_AndTheReadIsCountedOnce()
    {
        var (h, domain, dc1, dc2, _) = TwoControllers(TimeSpan.FromSeconds(3));
        using var harness = h;
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));

        // The first cannot be contacted, so a second is asked; its command never returns, asked to stop or not.
        StandInDomain.TakeDown(dc1);
        dc2.Hangs = dc2.NeverReturns = true;
        h.Clock.Advance(h.Options.Interval);

        var check = provider.ValidateAsync(user, "Interval", Ct);
        while (domain.Hanging < 1 && !check.IsCompleted)
            await Task.Delay(10, Ct);

        // The check's own bound ends it, whatever its read is waiting on: one failed read, forgiven from the recorded
        // answer and counted once - not once for each attempt.
        Assert.True(await check.WaitAsync(TimeSpan.FromSeconds(15), Ct));
        Assert.False(revocation.IsRevoked);
        Assert.Equal(1, h.Revalidator.FallbackCount);

        // One slot is held for the read's attempts until their commands return; then it is given back and every
        // session is closed.
        var directory = Assert.IsType<OperatorMembershipDirectory>(h.Directory);
        Assert.Equal(OperatorMembershipDirectory.MaxConcurrentLookups - 1, directory.FreeSlots);
        domain.Release();
        while (directory.FreeSlots != OperatorMembershipDirectory.MaxConcurrentLookups)
            await Task.Delay(10, Ct);
        Assert.All(domain.Sessions, session => Assert.True(session.Disposed, "A session was left open."));
    }

    [Fact(Timeout = 30000)]
    public async Task TheChecksOneTimeBoundCoversBothAttempts_AndATimedOutCheckSaysWhichControllersItsReadHadAsked()
    {
        // The first controller cannot be contacted, and says so at once; the second neither answers nor refuses.
        var (h, domain, dc1, dc2, _) = TwoControllers(TimeSpan.FromSeconds(2));
        using var harness = h;
        StandInDomain.TakeDown(dc1);
        dc2.Hangs = true;
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.False(await provider.ValidateAsync(Operator(SectionGroupSid, DomainUsersSid), "CircuitOpened", Ct));

        // The check ended at its one time bound, and says how far its read got in the words a failed read uses.
        Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);
        Assert.Equal(
            $"The directory did not answer within 2 seconds. Asked: {Dc1} for the route to the account's domain, which did not answer; "
            + $"{Dc2} for the route to the account's domain, which had not answered yet.",
            Assert.Single(h.AuditEvents()).RootElement.GetProperty("error").GetString());

        // The bound stopped the command that was hanging, and nothing was asked after it: no third attempt, and no
        // session left open.
        while (!domain.Sessions.All(session => session.Disposed))
            await Task.Delay(10, Ct);
        Assert.Equal(2, domain.Sessions.Count);
        Assert.True(domain.Sessions[1].StopRequested, "The hanging command was not stopped when the check's time ran out.");
        Assert.DoesNotContain(domain.Calls, c => c.Server == StandInDomain.Dns);
    }

    [Fact(Timeout = 30000)]
    public async Task WhenEveryReadSlotIsHeldByACommandThatNeverReturns_ACheckSaysThatNothingWasAsked_AndWhy()
    {
        var (h, domain, dc1, _, readClock) = TwoControllers(TimeSpan.FromSeconds(2));
        using var harness = h;
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var captured = new HashSet<AuthorizationGrant>();
        Assert.True((await h.Revalidator.RevalidateAsync(user, captured, Ct)).IsValid);

        // Four checks whose read's command never returns: each ends at its bound, and its read's slot stays held.
        dc1.Hangs = dc1.NeverReturns = true;
        var stuck = Enumerable.Range(0, OperatorMembershipDirectory.MaxConcurrentLookups)
            .Select(_ => h.Revalidator.RevalidateAsync(user, captured, Ct))
            .ToList();
        await Task.WhenAll(stuck).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        var directory = Assert.IsType<OperatorMembershipDirectory>(h.Directory);
        Assert.Equal(0, directory.FreeSlots);

        // A hundred seconds later a check's read waits for a slot for the whole of the check's time. What the check
        // says is not that the directory did not answer and no more: nothing was asked, and it says why.
        readClock.Advance(TimeSpan.FromSeconds(100));
        var verdict = await h.Revalidator.RevalidateAsync(user, captured, Ct).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        Assert.Contains(
            "The directory did not answer within 2 seconds. No domain controller had been asked, because the read was still waiting "
            + "for one of the 4 membership-read slots: 4 were held by earlier reads, the oldest for 100 seconds.",
            verdict.Detail, StringComparison.Ordinal);

        domain.Release();
        while (directory.FreeSlots != OperatorMembershipDirectory.MaxConcurrentLookups)
            await Task.Delay(10, Ct);
    }

    // ------------------------------------------------------------------ rev-e1: page requests share the session's count

    private static Harness ThirtySecondIntervalSixtySecondTimeout() =>
        new(lookupTimeout: TimeSpan.FromSeconds(60), interval: TimeSpan.FromSeconds(30));

    private static Func<NSubstitute.Core.CallInfo, Task<OperatorDirectoryMembership>> Answers() =>
        _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid));

    private static Func<NSubstitute.Core.CallInfo, Task<OperatorDirectoryMembership>> Fails() =>
        _ => throw new DirectoryUnavailableException("no domain controller answered");

    [Fact]
    public async Task ReloadsWhileTheDirectoryIsDown_EachFailedLookupRefusesThePage_WithNoOlderAnswerStandingIn()
    {
        // A page request whose lookup fails is refused at once: no older answer stands in for it and no failure is counted.
        using var h = ThirtySecondIntervalSixtySecondTimeout();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Answers(), Fails(), Fails());
        await using var host = await h.StartHostAsync(Operator(SectionGroupSid, DomainUsersSid));

        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(ProbeRoute)).Status);
        h.Clock.Advance(h.Options.Interval);
        var first = await host.GetAsync(ProbeRoute);       // the answer has aged out and its lookup fails: refused
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        var (status, body, _) = await host.GetAsync(ProbeRoute);   // and again, by its own lookup

        Assert.True(first.Status == HttpStatusCode.Forbidden, h.Log.Explain($"Expected 403, got {(int)first.Status}."));
        Assert.True(status == HttpStatusCode.Forbidden, h.Log.Explain($"Expected 403, got {(int)status}."));
        Assert.Contains(WebUtility.HtmlEncode(PageRequestRefusalMessages.Unverified), body, StringComparison.Ordinal);
        Assert.Equal(1, h.Effects.Initialized);
        _ = h.Directory.Received(3).GetMembershipAsync(AnySid, AnyDomain, AnyToken);

        var audits = h.AuditEvents().Select(audit => audit.RootElement).ToList();
        Assert.Equal(2, audits.Count);
        Assert.All(audits, audit => Assert.Equal("Unverified", audit.GetProperty("reason").GetString()));
        Assert.All(audits, audit => Assert.Equal("PageRequest", audit.GetProperty("trigger").GetString()));
        Assert.All(audits, audit => Assert.DoesNotContain("in a row", audit.GetRawText(), StringComparison.Ordinal));

        // The good answer read first is still the account's, aged out, as the failed lookups left it.
        Assert.NotNull(h.AccessCheck.RecordedAnswerFor(OperatorSid));
        Assert.Null(h.AccessCheck.UsableAnswerFor(OperatorSid));
    }

    [Fact]
    public async Task ReloadsWithAFreshReadBetweenFailures_EachFailureIsUnverified_AndTheFreshReadConfirms()
    {
        // A page request is never forgiven a failed lookup, and no failure is counted: each one is refused on its own.
        using var h = ThirtySecondIntervalSixtySecondTimeout();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Answers(), Fails(), Answers(), Fails(), Fails());
        var user = Operator(SectionGroupSid, DomainUsersSid);

        Assert.True((await h.AccessCheck.CheckPageRequestAsync(user, Ct)).IsConfirmed);
        h.Clock.Advance(h.Options.Interval);
        Assert.Equal(AccessCheckOutcome.Unverified, (await h.AccessCheck.CheckPageRequestAsync(user, Ct)).Outcome);
        h.Clock.Advance(h.Options.Interval);
        var fresh = await h.AccessCheck.CheckPageRequestAsync(user, Ct);
        Assert.True(fresh.IsConfirmed);
        h.Clock.Advance(h.Options.Interval);
        Assert.Equal(AccessCheckOutcome.Unverified, (await h.AccessCheck.CheckPageRequestAsync(user, Ct)).Outcome);
        h.Clock.Advance(TimeSpan.FromSeconds(1));

        var second = await h.AccessCheck.CheckPageRequestAsync(user, Ct);
        Assert.Equal(AccessCheckOutcome.Unverified, second.Outcome);
        Assert.DoesNotContain("in a row", second.Detail, StringComparison.Ordinal);
        Assert.Same(fresh.Answer, h.AccessCheck.RecordedAnswerFor(OperatorSid));
        _ = h.Directory.Received(5).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task APageRequestsFailedLookup_IsNotChargedToTheCircuit_WhoseNextFailureIsItsFirstInARow()
    {
        // The page request shares the circuit's answers but not its count: the tab's check answers, the reload's own lookup
        // (the tab's answer having aged out for it) fails and the page is refused, and the tab's next failed check is
        // still only its first in a row.
        using var h = ThirtySecondIntervalSixtySecondTimeout();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Answers(), Fails(), Fails());
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);
        await using var host = await h.StartHostAsync(Operator(SectionGroupSid, DomainUsersSid));

        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        h.Clock.Advance(h.Options.Interval);

        var (status, _, _) = await host.GetAsync(ProbeRoute);

        Assert.True(status == HttpStatusCode.Forbidden, h.Log.Explain($"Expected 403, got {(int)status}."));
        Assert.Equal(0, h.Effects.Initialized);
        Assert.Equal("Unverified", Assert.Single(h.AuditEvents()).RootElement.GetProperty("reason").GetString());

        h.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.False(revocation.IsRevoked);
        Assert.Equal(1, h.Revalidator.FallbackCount);
    }

    [Fact]
    public async Task APageRequestFailureThenTwoCircuitFailures_EndsTheSessionOnTheSecondOfThose()
    {
        // The page request's failed lookup is refused on its own and charged to no tab; the tab's own two in a row end it.
        using var h = ThirtySecondIntervalSixtySecondTimeout();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Answers(), Fails(), Fails(), Fails());
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        h.Clock.Advance(h.Options.Interval);
        Assert.Equal(AccessCheckOutcome.Unverified, (await h.AccessCheck.CheckPageRequestAsync(user, Ct)).Outcome);
        h.Clock.Advance(TimeSpan.FromSeconds(5));

        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.False(revocation.IsRevoked);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);
    }

    [Fact]
    public async Task ANewCircuit_DoesNotStartTheCountAgain()
    {
        // rev-e1. The count was the circuit provider's, so a reload's new circuit began at zero.
        using var h = ThirtySecondIntervalSixtySecondTimeout();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Answers(), Fails(), Fails());
        var user = Operator(SectionGroupSid, DomainUsersSid);
        using var firstTab = h.Provider(new CircuitRevocation());

        Assert.True(await firstTab.ValidateAsync(user, "CircuitOpened", Ct));
        h.Clock.Advance(h.Options.Interval);
        Assert.True(await firstTab.ValidateAsync(user, "Interval", Ct));
        h.Clock.Advance(TimeSpan.FromSeconds(5));

        var revocation = new CircuitRevocation();
        using var reloaded = h.Provider(revocation);
        Assert.False(await reloaded.ValidateAsync(user, "CircuitOpened", Ct));
        Assert.Equal(CircuitRevocationReason.LookupFailed, revocation.Reason);
    }

    [Fact]
    public async Task AfterTwoFailedTabReads_AReloadInsideTheAnswersInterval_IsConfirmedFromIt_WithoutARead()
    {
        // The page request follows the one rule, which counts no failures: the tabs' two failed reads end their sessions
        // under the circuit's own count, and change nothing recorded, so a reload inside the interval of the last answer
        // is confirmed from it.
        using var h = ThirtySecondIntervalSixtySecondTimeout();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Answers(), Fails(), Fails(), Fails());
        var user = Operator(SectionGroupSid, DomainUsersSid);

        Assert.True((await h.AccessCheck.CheckPageRequestAsync(user, Ct)).IsConfirmed);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        using var tab = h.Provider(new CircuitRevocation());
        Assert.True(await tab.ValidateAsync(user, "Interval", Ct));
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        using var newTab = h.Provider(new CircuitRevocation());
        Assert.False(await newTab.ValidateAsync(user, "CircuitOpened", Ct));
        h.Clock.Advance(TimeSpan.FromSeconds(1));

        var reload = await h.AccessCheck.CheckPageRequestAsync(user, Ct);

        Assert.True(reload.IsConfirmed, reload.Detail);
        _ = h.Directory.Received(3).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task TwoTabsHeldByOneStall_AreChargedOnce()
    {
        // rev-e1. Several tabs of one session read at the same moment and fail together: that is one outage, and is forgiven
        // once, as a single tab's failure is (sweep-c item 15). The next read that fails after it is the second in a row.
        using var h = new Harness(lookupTimeout: SlowReadLookupTimeout, interval: TimeSpan.FromSeconds(30));
        h.Grant("MailboxPermissions", SectionGroupSid);
        var stall = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Answers(), _ => stall.Task, _ => stall.Task, Fails());
        var user = Operator(SectionGroupSid, DomainUsersSid);
        using var tabA = h.Provider(new CircuitRevocation());
        using var tabB = h.Provider(new CircuitRevocation());

        Assert.True(await tabA.ValidateAsync(user, "CircuitOpened", Ct));
        h.Clock.Advance(h.Options.Interval);
        var a = tabA.ValidateAsync(user, "Interval", Ct);
        var b = tabB.ValidateAsync(user, "Interval", Ct);
        await WaitForReadsAsync(h, 3);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        stall.SetException(new DirectoryUnavailableException("no domain controller answered"));

        Assert.True(await a);
        Assert.True(await b);
        h.Clock.Advance(h.Options.Interval);

        Assert.Equal(CircuitRevocationReason.LookupFailed, (await h.TabCheckAsync(user)).Reason);
    }

    [Fact]
    public async Task AFailureOfAReadOlderThanTheAnswer_IsNotCharged()
    {
        // rev-e1. The directory answered a read that started after this one: its failure is not a failure in a row.
        using var h = new Harness(lookupTimeout: SlowReadLookupTimeout, interval: TimeSpan.FromSeconds(30));
        h.Grant("MailboxPermissions", SectionGroupSid);
        var slow = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Answers(), _ => slow.Task, Answers(), Fails());
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var tab = h.Provider(revocation);

        Assert.True(await tab.ValidateAsync(user, "CircuitOpened", Ct));
        h.Clock.Advance(h.Options.Interval);
        var early = h.TabCheckAsync(user);
        await WaitForReadsAsync(h, 2);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await tab.ValidateAsync(user, "Interval", Ct));            // answered, after the slow read started
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        slow.SetException(new DirectoryUnavailableException("no domain controller answered"));
        Assert.True((await early).IsValid);
        h.Clock.Advance(h.Options.Interval);

        Assert.True(await tab.ValidateAsync(user, "Interval", Ct));            // the first failed read in a row
        Assert.False(revocation.IsRevoked);
    }

    [Fact]
    public async Task AnAnswerFromAReadThatStartedBeforeAFailure_DoesNotStartTheCountAgain()
    {
        // rev-e1. A slow read that started before a failed one, answering after it, is no sign the directory answered after
        // that failure: its answer replaces the recorded one but carries the count on.
        using var h = new Harness(lookupTimeout: SlowReadLookupTimeout, interval: TimeSpan.FromSeconds(30));
        h.Grant("MailboxPermissions", SectionGroupSid);
        var slow = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Answers(), _ => slow.Task, Fails(), Fails());
        var user = Operator(SectionGroupSid, DomainUsersSid);
        using var tab = h.Provider(new CircuitRevocation());

        Assert.True((await h.TabCheckAsync(user)).IsValid);
        h.Clock.Advance(h.Options.Interval);
        var early = h.TabCheckAsync(user);
        await WaitForReadsAsync(h, 2);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await tab.ValidateAsync(user, "Interval", Ct));            // the first failed read
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        slow.SetResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid));
        Assert.True((await early).IsValid);
        h.Clock.Advance(h.Options.Interval);

        Assert.Equal(CircuitRevocationReason.LookupFailed, (await h.TabCheckAsync(user)).Reason);
    }

    [Fact]
    public async Task ARealDenial_StillEndsTheSessionAtOnce_WhateverWasRecorded()
    {
        // A fresh read that answers is the directory's word: an answer recorded before, which would confirm, never overrides it.
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)),
            _ => Task.FromResult(Membership(enabled: true, DomainUsersSid)));
        var user = Operator(SectionGroupSid, DomainUsersSid);
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.True(await provider.ValidateAsync(user, "CircuitOpened", Ct));
        h.Clock.Advance(TimeSpan.FromSeconds(10));

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(CircuitRevocationReason.MembershipChanged, revocation.Reason);
        Assert.Equal(0, h.Revalidator.FallbackCount);
    }

    [Fact]
    public async Task ARecordedDenial_IsNotForgiven_WhenTheNextReadFails()
    {
        // The fallback compares the recorded answer as a fresh one: a removal it carries refuses, with its own reason.
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => Task.FromResult(Membership(enabled: true, DomainUsersSid)),
            _ => throw new DirectoryUnavailableException("no domain controller answered"));
        var user = Operator(SectionGroupSid, DomainUsersSid);

        Assert.Equal(CircuitRevocationReason.MembershipChanged, (await h.TabCheckAsync(user)).Reason);
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        var verdict = await h.TabCheckAsync(user);

        Assert.Equal(CircuitRevocationReason.MembershipChanged, verdict.Reason);
        Assert.True(verdict.FromRecordedAnswer);
    }

    [Fact]
    public async Task AFailureBeforeTheDirectoryIsAsked_NeverFallsBack()
    {
        // Only the directory's failure is forgiven: a store that cannot be read is no answer about the account at all.
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);
        var user = Operator(SectionGroupSid, DomainUsersSid);
        Assert.True((await h.TabCheckAsync(user)).IsValid);

        h.DropTable("section_access");
        var revocation = new CircuitRevocation();
        using var provider = h.Provider(revocation);

        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));
        Assert.Equal(0, h.Revalidator.FallbackCount);
    }

    [Fact]
    public async Task AnAnswerFromAReadThatStartedEarlier_DoesNotReplaceALaterOne()
    {
        // Holds a read open across a whole circuit check: under the default 10 s a stall on a loaded
        // host timed the early check out (aud-a29k).
        using var h = new Harness(lookupTimeout: SlowReadLookupTimeout);
        h.Grant("MailboxPermissions", SectionGroupSid);
        var slow = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => slow.Task,
            _ => Task.FromResult(Membership(enabled: true, DomainUsersSid)));
        var user = Operator(SectionGroupSid, DomainUsersSid);

        // A page request's read starts; before it answers, the tab's interval check reads and finds the
        // operator removed.
        var early = h.AccessCheck.CheckPageRequestAsync(user, Ct);
        await WaitForReadsAsync(h, 1);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        using var provider = h.Provider(new CircuitRevocation());
        Assert.False(await provider.ValidateAsync(user, "Interval", Ct));

        // The early read then answers with what the directory said before the removal. It must not displace
        // the later answer, and its own request is decided on the later answer too, not on the older one.
        slow.SetResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid));
        Assert.Equal(CircuitRevocationReason.MembershipChanged, (await early).RefusalReason);

        // So the next page request is not confirmed by the stale answer: the later one would refuse, so
        // the request reads again, and is refused.
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        var next = await h.AccessCheck.CheckPageRequestAsync(user, Ct);

        Assert.Equal(CircuitRevocationReason.MembershipChanged, next.RefusalReason);
        _ = h.Directory.Received(3).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task AFailureOfAReadThatStartedEarlier_DoesNotForgetALaterAnswer()
    {
        // Holds a read open across a circuit check, which a stall over the default 10 s would time out
        // (aud-a29k).
        using var h = new Harness(lookupTimeout: SlowReadLookupTimeout);
        h.Grant("MailboxPermissions", SectionGroupSid);
        var slow = new TaskCompletionSource<OperatorDirectoryMembership>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(
            _ => slow.Task,
            _ => Task.FromResult(Membership(enabled: true, SectionGroupSid, DomainUsersSid)));
        var user = Operator(SectionGroupSid, DomainUsersSid);

        var early = h.TabCheckAsync(user);
        await WaitForReadsAsync(h, 1);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        using var provider = h.Provider(new CircuitRevocation());
        Assert.True(await provider.ValidateAsync(user, "Interval", Ct));

        // The early read fails after the later one answered: the later answer stays.
        slow.SetException(new DirectoryUnavailableException("no domain controller answered"));
        // sweep-c item 15: and the early read, failing, falls back to that later answer rather than refusing.
        var earlyVerdict = await early;
        Assert.True(earlyVerdict.IsValid);
        Assert.True(earlyVerdict.FromRecordedAnswer);

        h.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await h.AccessCheck.CheckPageRequestAsync(user, Ct)).IsConfirmed);
        _ = h.Directory.Received(2).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    [Fact]
    public async Task AnExpiredAnswer_IsSweptOutWhenAnotherAccountsAnswerIsRecorded()
    {
        // aud-a29j. An operator who never comes back must not be held for the app pool's life.
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);

        Assert.True((await h.TabCheckAsync(Operator(SectionGroupSid, DomainUsersSid))).IsValid);
        Assert.Equal(new[] { OperatorSid }, h.Revalidator.RecordedAccountSids);

        // One fallback window after the operator's read started, a colleague's read is recorded.
        // sweep-c item 15: answers are kept to the fallback window, the longest any is used.
        h.Clock.Advance(h.Revalidator.FallbackWindow);
        Assert.True((await h.TabCheckAsync(Colleague(SectionGroupSid, DomainUsersSid))).IsValid);

        Assert.Equal(new[] { ColleagueSid }, h.Revalidator.RecordedAccountSids);
    }

    [Fact]
    public async Task AnAnswerStillInsideTheInterval_SurvivesTheSweep()
    {
        using var h = new Harness();
        h.Grant("MailboxPermissions", SectionGroupSid);
        h.DirectoryReturns(enabled: true, SectionGroupSid, DomainUsersSid);

        Assert.True((await h.TabCheckAsync(Operator(SectionGroupSid, DomainUsersSid))).IsValid);
        h.Clock.Advance(h.Options.Interval - TimeSpan.FromSeconds(1));
        Assert.True((await h.TabCheckAsync(Colleague(SectionGroupSid, DomainUsersSid))).IsValid);

        Assert.Equal(new[] { OperatorSid, ColleagueSid }, h.Revalidator.RecordedAccountSids.Order(StringComparer.Ordinal));

        // And it still confirms the operator's next page without a read.
        Assert.True((await h.AccessCheck.CheckPageRequestAsync(Operator(SectionGroupSid, DomainUsersSid), Ct)).IsConfirmed);
        _ = h.Directory.Received(2).GetMembershipAsync(AnySid, AnyDomain, AnyToken);
    }

    // ------------------------------------------------------------------ wording and wiring

    [Fact]
    public void EveryRefusalReasonHasItsOwnPlainMessage_AndThePageIsStandalone()
    {
        var reasons = new[]
        {
            CircuitRevocationReason.MembershipChanged,
            CircuitRevocationReason.AccountDisabled,
            CircuitRevocationReason.LookupFailed,
        };
        var messages = reasons.Select(PageRequestRefusalMessages.For).ToList();

        Assert.Equal(messages.Count, messages.Distinct(StringComparer.Ordinal).Count());
        Assert.All(messages, m => Assert.Contains("Active Directory", m, StringComparison.Ordinal));
        Assert.All(messages, m => Assert.DoesNotContain("S-1-", m, StringComparison.Ordinal));

        // No app markup, no script, so nothing in it can start a circuit; a full reload re-authenticates.
        var page = PageRequestRevalidationMiddleware.RefusalPage(PageRequestRefusalMessages.Unverified);
        Assert.DoesNotContain("<script", page, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(new Regex(@"<a [^>]*data-enhance-nav=""false""[^>]*>Reload</a>"), page);
        Assert.Contains(WebUtility.HtmlEncode(SessionEndedMessages.ReloadAdvice), page, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgramCs_ChecksPageRequestsAfterAuthorizationAndBeforeTheComponentsRender()
    {
        var program = RazorSyntax.CodeView(File.ReadAllText(Path.Combine(RepoRoot(), "Program.cs")));

        var authorization = program.IndexOf("app.UseAuthorization()", StringComparison.Ordinal);
        var pageLoad = program.IndexOf("app.UseMiddleware<PageLoadMiddleware>()", StringComparison.Ordinal);
        var check = program.IndexOf("app.UseMiddleware<PageRequestRevalidationMiddleware>()", StringComparison.Ordinal);
        var components = program.IndexOf("app.MapRazorComponents<App>()", StringComparison.Ordinal);

        Assert.True(check >= 0, "Program.cs no longer checks page requests before they render (aud-a29g).");
        Assert.True(authorization >= 0 && check > authorization,
            "The page-request check must run after UseAuthorization, so a request the page's policy denies costs no directory read.");
        Assert.True(pageLoad >= 0 && check > pageLoad,
            "The page-request check must run inside PageLoadMiddleware's scope, so a page waiting on it is reported as loading.");
        Assert.True(components > check,
            "The page-request check must run before the components endpoint, which prerenders the page.");
        Assert.Single(Regex.Matches(program, @"UseMiddleware<PageRequestRevalidationMiddleware>\(\)"));
    }

    // ------------------------------------------------------------------ helpers

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string AnySid => Arg.Any<string>();

    private static string? AnyDomain => Arg.Any<string?>();

    private static CancellationToken AnyToken => Arg.Any<CancellationToken>();

    private static ClaimsPrincipal Operator(params string[] groupSids) => Principal(OperatorSid, OperatorName, groupSids);

    private static ClaimsPrincipal Colleague(params string[] groupSids) => Principal(ColleagueSid, ColleagueName, groupSids);

    private static ClaimsPrincipal Principal(string accountSid, string name, string[] groupSids)
    {
        var identity = new ClaimsIdentity("Negotiate", ClaimTypes.Name, ClaimTypes.Role);
        identity.AddClaim(new Claim(ClaimTypes.Name, name));
        identity.AddClaim(new Claim(ClaimTypes.PrimarySid, accountSid));
        foreach (var sid in groupSids)
            identity.AddClaim(new Claim(ClaimTypes.GroupSid, sid));
        return new ClaimsPrincipal(identity);
    }

    private static OperatorDirectoryMembership Membership(bool enabled, params string[] groupSids) =>
        new(new HashSet<string>(groupSids, StringComparer.OrdinalIgnoreCase), enabled);

    private static string[] RemovedSids(JsonElement audit) =>
        audit.GetProperty("removedGroupSids").EnumerateArray().Select(e => e.GetString() ?? "").ToArray();

    // The revalidator moves each check off the caller's thread, so a read is made a moment after the
    // call returns its task. Waits until the directory has been asked this many times - for as long as
    // the harness lets a check take (aud-a29k), so a stall the check itself would absorb cannot fail
    // the wait instead.
    private static async Task WaitForReadsAsync(Harness h, int reads)
    {
        var limit = h.Options.LookupTimeout;
        var deadline = DateTime.UtcNow + limit;
        while (h.Directory.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IOperatorMembershipDirectory.GetMembershipAsync)) < reads)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The directory was not asked {reads} time(s) within {limit.TotalSeconds:0} seconds.");
            await Task.Delay(10, Ct);
        }
    }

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

    /// <summary>A clock that moves only when told to, for the interval.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>The host's warnings and errors, so a failing assertion can say what the server said.</summary>
    private sealed class HostLog : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Text)> _entries = new();

        public IReadOnlyList<string> Warnings =>
            _entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Text).ToList();

        public string Explain(string message) =>
            message + " Server log: " + string.Join(" | ", _entries.Select(e => $"{e.Level}: {e.Text}"));

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                _entries.Enqueue((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception)));
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Signs every request in as the principal the test chose, or as nobody.</summary>
    private sealed class ProbeSignIn(ClaimsPrincipal? user)
    {
        public const string Scheme = "Probe";

        public ClaimsPrincipal? User { get; } = user;
    }

    private sealed class ProbeAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ProbeSignIn signIn)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(signIn.User is { } user
                ? AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name))
                : AuthenticateResult.NoResult());
    }

    private sealed class ProbeHost(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public async Task<(HttpStatusCode Status, string Body, string? CacheControl)> GetAsync(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.ParseAdd("text/html");
            using var response = await client.SendAsync(request, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            return (response.StatusCode, body, response.Headers.CacheControl?.ToString());
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly TempDir _temp = new();
        private CircuitMembershipRevalidator? _revalidator;
        private OperatorAccessCheck? _accessCheck;

        public Harness(
            bool enabled = true, TimeSpan? lookupTimeout = null, TimeSpan? interval = null, IOperatorMembershipDirectory? directory = null)
        {
            Directory = directory ?? Substitute.For<IOperatorMembershipDirectory>();

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Audit:LogRoot"] = _temp.Path,
                ["Audit:RotationPeriod"] = "daily",
            }).Build();
            var env = Substitute.For<IWebHostEnvironment>();
            env.ContentRootPath.Returns(_temp.Path);

            Store = TestConfigStore.Create(_temp.Path);
            SectionAccess = new SectionAccessService(
                config, NullLogger<SectionAccessService>.Instance, env, new ModuleCatalog(), new SectionAccessRepository(Store));
            ModuleAdmins = new ModuleAdminService(env, new ModuleAdminRepository(Store), NullLogger<ModuleAdminService>.Instance);

            var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
            Audit = new AuditService(log, new OperationTraceService(config, log));
            Options = new CircuitRevalidationOptions(interval ?? TimeSpan.FromMinutes(5), lookupTimeout ?? TimeSpan.FromSeconds(10), enabled);
        }

        public SqliteConfigStore Store { get; }

        public SectionAccessService SectionAccess { get; }

        public ModuleAdminService ModuleAdmins { get; }

        /// <summary>A substitute unless the test gave the harness a directory of its own.</summary>
        public IOperatorMembershipDirectory Directory { get; }

        public AuditService Audit { get; }

        public CircuitRevalidationOptions Options { get; }

        public ManualClock Clock { get; } = new();

        public PageRequestProbeEffects Effects { get; } = new();

        public HostLog Log { get; } = new();

        /// <summary>One per test, as the singleton is one per app: the recorded answers live in it.</summary>
        public CircuitMembershipRevalidator Revalidator =>
            _revalidator ??= new CircuitMembershipRevalidator(
                Directory, new AuthorizationGroupInventory(SectionAccess, ModuleAdmins, Directory), Options, accessCheck: AccessCheck)
            { Clock = Clock, BeforeSettling = BeforeSettling, AfterSettling = AfterSettling };

        /// <summary>The page request's check, one per test as the singleton is one per app; its answers are its own.</summary>
        public OperatorAccessCheck AccessCheck =>
            _accessCheck ??= new OperatorAccessCheck(
                Directory, new AuthorizationGroupInventory(SectionAccess, ModuleAdmins, Directory), Options)
            { Clock = Clock };

        /// <summary>Set before the revalidator is first used, to hold one settling path while the other settles.</summary>
        public Action<CircuitMembershipRevalidator.SettlingPath>? BeforeSettling { get; set; }

        /// <summary>Set before the revalidator is first used, to see each settling path finish.</summary>
        public Action<CircuitMembershipRevalidator.SettlingPath>? AfterSettling { get; set; }

        /// <summary>The circuit's own check, as an open tab makes it, with nothing captured.</summary>
        public Task<MembershipRevalidationResult> TabCheckAsync(ClaimsPrincipal user) =>
            Revalidator.RevalidateAsync(user, new HashSet<AuthorizationGrant>(), TestContext.Current.CancellationToken);

        public MembershipRevalidatingAuthenticationStateProvider Provider(CircuitRevocation revocation) =>
            new(NullLoggerFactory.Instance, Revalidator, revocation, Options, Audit, new ClientInfoService { IpAddress = "192.0.2.10" },
                AccessCheck, new CircuitAccessNotice());

        public void Grant(string section, params string[] groups)
        {
            SectionAccess.TryGetSectionAccess(out var all, out _);
            all[section] = groups;
            SectionAccess.SaveSectionAccess(all);
        }

        public void DirectoryReturns(bool enabled, params string[] groupSids) =>
            Directory.GetMembershipAsync(AnySid, AnyDomain, AnyToken).Returns(Task.FromResult(Membership(enabled, groupSids)));

        /// <summary>Damages the store the way a clobbered or half-migrated file does: the table is gone.</summary>
        public void DropTable(string table) =>
            Store.Write((connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"DROP TABLE {table};";
                command.ExecuteNonQuery();
            });

        /// <summary>
        /// A host with the production order - authentication, authorization, the page-request check,
        /// antiforgery, the components endpoint - over the probe app, and one endpoint that is not a page.
        /// </summary>
        public async Task<ProbeHost> StartHostAsync(ClaimsPrincipal? user, string? pathBase = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(PageRequestProbeApp).Assembly.GetName().Name,
                ContentRootPath = _temp.Path,
                EnvironmentName = Environments.Production,
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(Log);

            builder.Services.AddAuthentication(ProbeSignIn.Scheme)
                .AddScheme<AuthenticationSchemeOptions, ProbeAuthenticationHandler>(ProbeSignIn.Scheme, null);
            builder.Services.AddAuthorization();
            builder.Services.AddRazorComponents().AddInteractiveServerComponents();
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.Services.AddSingleton(new ProbeSignIn(user));
            builder.Services.AddSingleton(Effects);
            builder.Services.AddSingleton(Options);
            builder.Services.AddSingleton(AccessCheck);
            builder.Services.AddSingleton(Audit);

            var app = builder.Build();

            // As Program.cs does with Application:PathBase, before everything else.
            if (pathBase is not null)
                app.UsePathBase(pathBase);

            app.UseAuthentication();
            app.UseAuthorization();
            app.UseMiddleware<PageRequestRevalidationMiddleware>();
            app.UseAntiforgery();
            app.MapRazorComponents<PageRequestProbeApp>().AddInteractiveServerRenderMode();
            app.MapGet(NotAPageRoute, () => NotAPageBody);

            await app.StartAsync(Ct);
            return new ProbeHost(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }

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

        public void Dispose() => _temp.Dispose();
    }
}

/// <summary>
/// The probe app's root component (aud-a29g tests): a router and nothing else, as the app's own
/// <c>App</c> / <c>Routes</c> pair is. Public, because <c>MapRazorComponents</c> finds pages among an
/// assembly's exported types.
/// </summary>
public sealed class PageRequestProbeApp : ComponentBase
{
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenElement(0, "html");
        builder.OpenElement(1, "body");
        builder.OpenComponent<Router>(2);
        builder.AddComponentParameter(3, nameof(Router.AppAssembly), typeof(PageRequestProbeApp).Assembly);
        builder.AddComponentParameter(4, nameof(Router.Found), (RenderFragment<RouteData>)(routeData => inner =>
        {
            inner.OpenComponent<RouteView>(0);
            inner.AddComponentParameter(1, nameof(RouteView.RouteData), routeData);
            inner.CloseComponent();
        }));
        builder.CloseComponent();
        builder.CloseElement();
        builder.CloseElement();
    }
}

/// <summary>
/// The probe page: routed, InteractiveServer with prerendering - what every page of the app declares -
/// and its initialization leaves a mark a test can count.
/// </summary>
[Route(PageRequestRevalidationTests.ProbeRoute)]
[PrerenderedInteractiveServer]
public sealed class PageRequestProbePage : ComponentBase
{
    public const string Body = "aud-a29g probe page, rendered";

    [Inject]
    public PageRequestProbeEffects Effects { get; set; } = default!;

    protected override void OnInitialized() => Effects.RecordInitialized();

    protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, Body);
}

/// <summary>What <c>@rendermode InteractiveServer</c> compiles to: the render mode, prerendering on.</summary>
public sealed class PrerenderedInteractiveServerAttribute : RenderModeAttribute
{
    public override IComponentRenderMode Mode => RenderMode.InteractiveServer;
}

/// <summary>Counts the probe page's initializations - the side effect a refused request must not have.</summary>
public sealed class PageRequestProbeEffects
{
    private int _initialized;

    public int Initialized => Volatile.Read(ref _initialized);

    public void RecordInitialized() => Interlocked.Increment(ref _initialized);
}
