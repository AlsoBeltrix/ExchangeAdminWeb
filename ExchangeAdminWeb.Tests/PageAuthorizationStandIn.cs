using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The sign-in and the policy answers a page handler asks for before its work, for a test that drives the
/// handler by reflection and is about something other than the permission: an operator every policy allows.
/// Both answers are completed tasks, so the handler is suspended at no await it was not suspended at before.
/// A test of the permission itself uses the real policies (<see cref="JobAuthorizationStores.Policies"/>).
/// </summary>
internal static class PageAuthorizationStandIn
{
    /// <summary>The signed-in operator a page is given when the test names none.</summary>
    public static ClaimsPrincipal Operator { get; } =
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"CONTOSO\operator"), new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid)], "Negotiate"));

    /// <summary>Signs <paramref name="user"/> in on <paramref name="page"/> and allows every policy it asks about.</summary>
    public static void AllowEveryPolicy(object page, ClaimsPrincipal? user = null)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());

        SignIn(page, user ?? Operator, authorization);

        // Every policy allows, so the page's own check passed when it opened: a page that guards its handlers on that
        // check is driven past it, as it is once open.
        page.GetType()
            .GetField("authChecked", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(page, true);
    }

    /// <summary>Signs <paramref name="user"/> in on <paramref name="page"/>, its policy checks answered by <paramref name="authorization"/>.</summary>
    public static void SignIn(object page, ClaimsPrincipal user, IAuthorizationService authorization)
    {
        var signIn = Substitute.For<AuthenticationStateProvider>();
        signIn.GetAuthenticationStateAsync().Returns(Task.FromResult(new AuthenticationState(user)));

        SubmittedValueHarness.Set(page, "AuthStateProvider", signIn);
        SubmittedValueHarness.Set(page, "AuthorizationService", authorization);

        // A page that asks through the shared re-check is handed its circuit's revocation mark as well: one never revoked.
        page.GetType()
            .GetProperty("Revocation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(page, new ExchangeAdminWeb.Authorization.CircuitRevocation());
    }
}
