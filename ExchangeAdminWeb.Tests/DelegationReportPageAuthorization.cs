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

    /// <param name="page">The page whose ask is answered.</param>
    /// <param name="answer">The answer to the report's policy; granted when not given.</param>
    /// <param name="signedIn">What the circuit's authentication state gives at the ask; the operator when not given.</param>
    /// <param name="clientInfo">The circuit's client info; one whose own address is 10.0.0.5 when not given.</param>
    public static Asks Answer(object page, Func<Task<AuthorizationResult>>? answer = null,
        Func<Task<AuthenticationState>>? signedIn = null, ExchangeAdminWeb.Services.ClientInfoService? clientInfo = null)
    {
        var asks = new Asks();
        var state = new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"CONTOSO\operator")], "test")));
        var provider = Substitute.For<AuthenticationStateProvider>();
        provider.GetAuthenticationStateAsync().Returns(_ => signedIn?.Invoke() ?? Task.FromResult(state));

        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), "DelegationReport")
            .Returns(_ =>
            {
                asks.Add();
                return answer?.Invoke() ?? Task.FromResult(AuthorizationResult.Success());
            });

        Set(page, "AuthStateProvider", provider);
        Set(page, "AuthorizationService", authorization);
        Set(page, "ClientInfo", clientInfo ?? new ExchangeAdminWeb.Services.ClientInfoService { IpAddress = "10.0.0.5" });
        return asks;
    }
}
