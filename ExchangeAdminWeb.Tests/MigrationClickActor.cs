using System.Security.Claims;
using ExchangeAdminWeb.Components.Pages;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The accounts a Migration page is opened and clicked under, for the tests that every row and mail of a click names the
/// account the click's first ask read and carries that account's address. The circuit holds <see cref="Current"/> at every
/// read, so a test can change the account while a click runs; the page is handed this client info and a mail stand-in
/// whose calls can be read back.
/// </summary>
internal sealed class MigrationClickActor
{
    /// <summary>The circuit's client info, as the page is handed it: its own address is the circuit's.</summary>
    public ClientInfoService ClientInfo { get; } = new() { IpAddress = ClickActorCases.CircuitAddress };

    /// <summary>The account the circuit holds now.</summary>
    public ClaimsPrincipal Current { get; set; } = RecheckBeforeWriteHarness.SignedIn(ClickActorCases.Clicker, ClickActorCases.ClickerSid);

    /// <summary>The mail stand-in the page is handed.</summary>
    public EmailService Email { get; } = Substitute.For<EmailService>(new ConfigurationBuilder().Build(), NullLogger<EmailService>.Instance);

    /// <summary>
    /// A page set up with no client info of its own is given one whose circuit address is "Unknown" - the address such a
    /// setup leaves the page with when it opened - so a click's address is looked up as it is in the running app.
    /// </summary>
    public static void GiveTheCircuitNoAddress(Migration page) =>
        MigrationStubExchange.Set(page, "ClientInfo", new ClientInfoService { IpAddress = "Unknown" });

    /// <summary>
    /// The page as opened under <see cref="ClickActorCases.Opener"/>, the circuit holding <see cref="ClickActorCases.Clicker"/>
    /// now. With <paramref name="noCircuitAddress"/>, the circuit has no address of its own and each of the three accounts
    /// has the address last seen for it.
    /// </summary>
    public void OpenedByAnotherAccount(Migration page, bool noCircuitAddress = false)
    {
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(Current)));
        MigrationStubExchange.Set(page, "AuthStateProvider", auth);
        MigrationStubExchange.Set(page, "ClientInfo", ClientInfo);
        MigrationStubExchange.Set(page, "Email", Email);
        MigrationStubExchange.Field("currentUser").SetValue(page, ClickActorCases.Opener);
        MigrationStubExchange.Field("clientIpAddress").SetValue(page, noCircuitAddress ? ClickActorCases.OpenerAddress : ClickActorCases.CircuitAddress);
        if (noCircuitAddress)
        {
            ClientInfo.IpAddress = "Unknown";
            ClientInfo.StoreForUser(ClickActorCases.Opener, ClickActorCases.OpenerAddress, "agent");
            ClientInfo.StoreForUser(ClickActorCases.Clicker, ClickActorCases.ClickerAddress, "agent");
            ClientInfo.StoreForUser(ClickActorCases.Other, ClickActorCases.OtherAddress, "agent");
        }

        Current = RecheckBeforeWriteHarness.SignedIn(ClickActorCases.Clicker, ClickActorCases.ClickerSid);
    }

    /// <summary>The circuit comes to hold <see cref="ClickActorCases.Other"/>, as a reconnect under another account does.</summary>
    public void SignInTheOtherAccount() =>
        Current = RecheckBeforeWriteHarness.SignedIn(ClickActorCases.Other, ClickActorCases.OtherSid);

    /// <summary>The circuit holds a signed-in principal with no account SID: an ask reads no account of it.</summary>
    public void SignInWithoutAnAccountSid() => Current = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, "CONTOSO\\no-account-sid")], "Negotiate"));

    /// <summary>The circuit holds the clicking account, whose name throws when it is read.</summary>
    public void SignInWithANameThatThrows() =>
        Current = RecheckBeforeWriteHarness.SignedInWithANameThatThrows(ClickActorCases.ClickerSid);
}
