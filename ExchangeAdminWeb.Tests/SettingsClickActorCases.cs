using System.Text.Json;
using Microsoft.AspNetCore.Components;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The click-actor cases of <see cref="ClickActorCases"/>, over <see cref="SettingsPageHarness"/>: the settings pages
/// keep no page-load address of their own, and the harness signs its operators in through its own principal.
/// </summary>
internal static class SettingsClickActorCases
{
    /// <summary>
    /// The page opened under <see cref="ClickActorCases.Opener"/>, and the circuit holds <see cref="ClickActorCases.Clicker"/>
    /// now. The circuit's own address is <see cref="ClickActorCases.CircuitAddress"/>; with <paramref name="noCircuitAddress"/>
    /// it has none, and each of the three accounts has the address last seen for it.
    /// </summary>
    public static void OpenedByAnotherAccount(SettingsPageHarness h, ComponentBase page, Type declaring, bool noCircuitAddress = false)
    {
        SettingsPageHarness.SetField(page, declaring, "currentUser", ClickActorCases.Opener);
        h.ClientInfo.IpAddress = noCircuitAddress ? "Unknown" : ClickActorCases.CircuitAddress;
        if (noCircuitAddress)
        {
            h.ClientInfo.StoreForUser(ClickActorCases.Opener, ClickActorCases.OpenerAddress, "agent");
            h.ClientInfo.StoreForUser(ClickActorCases.Clicker, ClickActorCases.ClickerAddress, "agent");
            h.ClientInfo.StoreForUser(ClickActorCases.Other, ClickActorCases.OtherAddress, "agent");
        }

        h.CurrentOperator = SettingsPageHarness.SignedIn(ClickActorCases.Clicker, ClickActorCases.ClickerSid);
    }

    /// <summary>The circuit holds a signed-in principal that carries no account SID, so an ask names no account it read.</summary>
    public static void SignInWithoutAnAccountSid(SettingsPageHarness h) =>
        h.CurrentOperator = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "CONTOSO\\no-account-sid")], "test"));

    /// <summary>The circuit holds the clicker's account, whose name throws when it is read.</summary>
    public static void SignInWithANameThatThrows(SettingsPageHarness h) =>
        h.CurrentOperator = RecheckBeforeWriteHarness.SignedInWithANameThatThrows(ClickActorCases.ClickerSid);

    /// <summary>
    /// Once the click's first ask has read the operator (as its <paramref name="firstAskCalls"/>-th policy is asked), the
    /// circuit comes to hold <see cref="ClickActorCases.Other"/>, which holds every policy the clicker did.
    /// </summary>
    public static void AnotherAccountAfterTheFirstAsk(SettingsPageHarness h, int firstAskCalls = 1)
    {
        var calls = 0;
        h.Asking = _ =>
        {
            if (++calls == firstAskCalls)
                h.CurrentOperator = SettingsPageHarness.SignedIn(ClickActorCases.Other, ClickActorCases.OtherSid);
        };
    }

    /// <summary>
    /// Every audit row the click wrote names <paramref name="account"/> (Unknown when null) and carries
    /// <paramref name="address"/>. There is at least one row.
    /// </summary>
    public static void AssertEveryRowNames(IEnumerable<JsonElement> rows, string? account, string address)
    {
        var all = rows.ToList();
        Assert.NotEmpty(all);
        foreach (var row in all)
        {
            Assert.Equal(account is null ? "Unknown" : ClickActorCases.RowUser(account), SettingsRecheck.Text(row, "user"));
            Assert.Equal(address, SettingsRecheck.Text(row, "ip"));
        }
    }
}
