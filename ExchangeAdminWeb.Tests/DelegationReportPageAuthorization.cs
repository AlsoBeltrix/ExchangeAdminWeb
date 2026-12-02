using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using NSubstitute;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The Delegation Report page's own permission ask, for the tests that drive its handler: the signed-in operator, and an
/// authorization service that answers the report's policy as <paramref name="answer"/> says - granted unless told otherwise.
/// </summary>
internal static class DelegationReportPageAuthorization
{
    /// <summary>How many times the report's policy was asked, per page given to <see cref="Answer"/>.</summary>
    public sealed class Asks
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        internal void Add() => Interlocked.Increment(ref _count);
    }

    public static Asks Answer(object page, Func<Task<AuthorizationResult>>? answer = null)
    {
        var asks = new Asks();
        var state = new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"CONTOSO\operator")], "test")));
        var provider = Substitute.For<AuthenticationStateProvider>();
        provider.GetAuthenticationStateAsync().Returns(Task.FromResult(state));

        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), "DelegationReport")
            .Returns(_ =>
            {
                asks.Add();
                return answer?.Invoke() ?? Task.FromResult(AuthorizationResult.Success());
            });

        Set(page, "AuthStateProvider", provider);
        Set(page, "AuthorizationService", authorization);
        return asks;
    }
}
