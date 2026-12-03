using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The accounts a page and a click are made under, for the tests that every row and mail of a click names the account the
/// click's first ask read and carries that account's address: the page opened under one account, the click made under
/// another, and a third the circuit can come to hold while the click runs.
/// </summary>
internal static class ClickActorCases
{
    public const string Opener = @"CONTOSO\opened-the-page";
    public const string OpenerAddress = "10.0.0.7";
    public const string Clicker = @"CONTOSO\clicked";
    public const string ClickerSid = "S-1-5-21-1000-2000-3000-4004";
    public const string ClickerAddress = "10.0.0.8";
    public const string Other = @"CONTOSO\someone-else";
    public const string OtherSid = "S-1-5-21-1000-2000-3000-5005";
    public const string OtherAddress = "10.0.0.9";

    /// <summary>The circuit's own address, as the harness hands each page.</summary>
    public const string CircuitAddress = "10.0.0.5";

    /// <summary>
    /// The page opened under <see cref="Opener"/>, and the circuit holds <see cref="Clicker"/> now. With
    /// <paramref name="noCircuitAddress"/>, the circuit has no address of its own and each of the three accounts has the
    /// address last seen for it.
    /// </summary>
    public static void OpenedByAnotherAccount(RecheckBeforeWriteHarness h, object page, bool noCircuitAddress = false) =>
        OpenedByAnotherAccount(h.ClientInfo, page, noCircuitAddress, () => h.SignInAs(Clicker, ClickerSid));

    /// <summary>As the harness' overload, for a page whose test sets its own client info and signs the clicker in itself.</summary>
    public static void OpenedByAnotherAccount(ClientInfoService clientInfo, object page, bool noCircuitAddress, Action signInTheClicker)
    {
        RecheckBeforeWriteHarness.SetField(page, "currentUser", Opener);
        RecheckBeforeWriteHarness.SetField(page, "clientIpAddress", noCircuitAddress ? OpenerAddress : CircuitAddress);
        if (noCircuitAddress)
        {
            clientInfo.IpAddress = "Unknown";
            clientInfo.StoreForUser(Opener, OpenerAddress, "agent");
            clientInfo.StoreForUser(Clicker, ClickerAddress, "agent");
            clientInfo.StoreForUser(Other, OtherAddress, "agent");
        }

        signInTheClicker();
    }

    /// <summary>What an audit row's user field says of <paramref name="account"/>: its name without the domain.</summary>
    public static string RowUser(string account) => account[(account.IndexOf('\\') + 1)..];

    /// <summary>
    /// Every audit row the click wrote, and every administrator notification it sent, names <paramref name="account"/>
    /// (Unknown when null) and carries <paramref name="address"/>. There is at least one row.
    /// </summary>
    public static void AssertEveryRecordNames(RecheckBeforeWriteHarness h, string? account, string address) =>
        AssertEveryRecordNames(h.AuditRows(), h.Email, account, address);

    /// <summary>As the harness' overload, over the rows and the mail stand-in a page's own test keeps.</summary>
    public static void AssertEveryRecordNames(IEnumerable<System.Text.Json.JsonElement> rows, EmailService email, string? account, string address)
    {
        var all = rows.ToList();
        Assert.NotEmpty(all);
        foreach (var row in all)
        {
            Assert.Equal(account is null ? "Unknown" : RowUser(account), RecheckBeforeWriteHarness.Text(row, "user"));
            Assert.Equal(address, RecheckBeforeWriteHarness.Text(row, "ip"));
        }

        foreach (var mail in NSubstitute.SubstituteExtensions.ReceivedCalls(email)
            .Where(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)))
        {
            Assert.Equal(account ?? "Unknown", mail.GetArguments()[0]);
            Assert.Equal(address, mail.GetArguments()[1]);
        }
    }
}
