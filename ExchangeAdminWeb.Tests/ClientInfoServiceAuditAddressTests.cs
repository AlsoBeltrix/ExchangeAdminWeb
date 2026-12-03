using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The one address an audit row records for the account it names: the circuit's own address when it has one; otherwise
/// the address last seen for that account; otherwise "Unknown" - never another account's.
/// </summary>
public sealed class ClientInfoServiceAuditAddressTests
{
    // The cache keyed by user name is shared by every instance: each test names accounts of its own.
    private static string Account(string who) => $"CONTOSO\\{who}-{Guid.NewGuid():N}";

    [Fact]
    public void TheCircuitsOwnAddress_Wins_OverTheAddressCachedForTheAccount()
    {
        var account = Account("clicker");
        var info = new ClientInfoService { IpAddress = "10.0.0.1" };
        info.StoreForUser(account, "10.0.0.2", "agent");

        Assert.Equal("10.0.0.1", info.AuditAddressFor(account));
        Assert.Equal("10.0.0.1", info.AuditAddressFor(null));
    }

    [Fact]
    public void WithNoCircuitAddress_TheAddressCachedForTheGivenAccountIsTaken_NotAnothers()
    {
        var opener = Account("opener");
        var clicker = Account("clicker");
        var info = new ClientInfoService();
        info.StoreForUser(opener, "10.0.0.7", "agent");
        info.StoreForUser(clicker, "10.0.0.8", "agent");

        Assert.Equal("10.0.0.8", info.AuditAddressFor(clicker));
        Assert.Equal("10.0.0.7", info.AuditAddressFor(opener));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void WithNoCircuitAddress_AndNoAccountName_ItIsUnknown(string? account)
    {
        var info = new ClientInfoService();
        info.StoreForUser(Account("someone"), "10.0.0.9", "agent");

        Assert.Equal("Unknown", info.AuditAddressFor(account));
    }

    [Fact]
    public void WithNoCircuitAddress_AnAccountWithNoEntry_IsUnknown()
    {
        var info = new ClientInfoService();

        Assert.Equal("Unknown", info.AuditAddressFor(Account("never-seen")));
    }
}
