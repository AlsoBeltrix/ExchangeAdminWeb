using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A write's permission and authority over stand-ins - an authentication state that holds one operator and an
/// authorization service that answers from a function - for a test of a service that takes one. The real
/// <see cref="WritePermission"/> and <see cref="WriteAuthority"/>, so the service's ask is the shipped ask.
/// </summary>
internal static class WriteAuthorityStandIn
{
    public const string Policy = "StandInPolicy";
    public const string Denied = "Authorization denied.";

    /// <summary>The signed-in operator every stand-in answers with unless told otherwise.</summary>
    public static ClaimsPrincipal Operator() =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "CONTOSO\\operator"), new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid)], "Negotiate"));

    /// <summary>The operator still holds everything, and the target is not protected: the answer of a test that is not about the re-check.</summary>
    public static WriteAuthority Allowing() => Permission(_ => true).ForTarget(TargetProtection.NotProtected);

    /// <summary>The operator no longer holds the policy.</summary>
    public static WriteAuthority Refusing(string denied = Denied) =>
        Permission(_ => false, denied).ForTarget(TargetProtection.NotProtected);

    /// <summary>The authorization service throws: the re-check cannot be made.</summary>
    public static WriteAuthority Throwing(string failure = "the permission could not be read") =>
        Permission(_ => throw new InvalidOperationException(failure)).ForTarget(TargetProtection.NotProtected);

    /// <summary>
    /// A permission that requires <see cref="Policy"/>, of <paramref name="operatorNow"/> as read at each ask, with
    /// <paramref name="holds"/> answering every policy asked.
    /// </summary>
    public static WritePermission Permission(
        Func<string, bool> holds, string denied = Denied, Func<ClaimsPrincipal>? operatorNow = null, CircuitRevocation? revocation = null)
    {
        var signedIn = Operator();
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(operatorNow?.Invoke() ?? signedIn)));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call => Task.FromResult(
                call.ArgAt<ClaimsPrincipal>(0).Identity?.IsAuthenticated == true && holds(call.ArgAt<string>(2))
                    ? AuthorizationResult.Success()
                    : AuthorizationResult.Failed()));
        return new WritePermission(authState, authorization, revocation ?? new CircuitRevocation(), NullLogger.Instance, "a stand-in write")
            .Requiring(Policy, denied);
    }
}
