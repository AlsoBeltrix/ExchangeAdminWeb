using System.Security.Claims;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The permission a page hands Emergency Disable, for a test of the run itself: every policy it asks passes, for the
/// operator a test names - a servicer, an anonymous principal - or a signed-in operator when it names none.
/// </summary>
internal static class EmergencyDisablePermission
{
    public const string OperatorSid = "S-1-5-21-1000-2000-3000-1001";

    /// <param name="atEachAsk">Run as each ask is answered: where a test changes what a write meets while its ask is held.</param>
    public static WritePermission Granting(ClaimsPrincipal? asOperator = null, Action? atEachAsk = null)
    {
        var principal = WithAnAccount(asOperator
            ?? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"EXAMPLE\operator")], "Negotiate")));
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(principal)));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(_ =>
            {
                atEachAsk?.Invoke();
                return Task.FromResult(AuthorizationResult.Success());
            });
        return new WritePermission(authState, authorization, new ExchangeAdminWeb.Authorization.CircuitRevocation(),
            NullLogger.Instance, "an emergency disable").Requiring("EmergencyDisable", "Authorization denied.");
    }

    /// <summary>A run whose every write's ask passes, for a test that calls one of its steps alone.</summary>
    public static EmergencyDisableService.DisableRunAuthority GrantingRun() =>
        new(Granting().ForTarget(TargetProtection.NotProtected));

    // A signed-in principal is held to its account SID: one a test built without one is given one.
    private static ClaimsPrincipal WithAnAccount(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true || principal.FindFirst(ClaimTypes.PrimarySid) is not null)
            return principal;

        var identity = new ClaimsIdentity(principal.Claims, principal.Identity.AuthenticationType);
        identity.AddClaim(new Claim(ClaimTypes.PrimarySid, OperatorSid));
        return new ClaimsPrincipal(identity);
    }
}
