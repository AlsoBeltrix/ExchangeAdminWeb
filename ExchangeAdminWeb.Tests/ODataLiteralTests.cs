using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The one OData string literal, and the requests the two modules that use it send for a value holding an apostrophe, a
/// hash, a plus, a space, a percent sign and a letter outside ASCII. The requests are written out whole.
/// </summary>
public sealed class ODataLiteralTests
{
    private const string Typed = "O'Brien #1+a b%c\u00e9";
    private const string Escaped = "O%27%27Brien%20%231%2Ba%20b%25c%C3%A9";

    [Theory]
    [InlineData("", "''")]
    [InlineData("plain", "'plain'")]
    [InlineData("'", "'%27%27'")]
    [InlineData("a''b", "'a%27%27%27%27b'")]
    [InlineData("a&b=c/d?e", "'a%26b%3Dc%2Fd%3Fe'")]
    [InlineData(Typed, "'" + Escaped + "'")]
    public void String_DoublesAQuoteThenPercentEscapesTheValueOnly(string value, string expected)
    {
        Assert.Equal(expected, ODataLiteral.String(value));
    }

    [Fact]
    public void Defender_MachinesRequest_ForTheSampleValue()
    {
        var url = DefenderEndpointDeviceService.BuildMachinesUrl(
            new DefenderDeviceFilters { OnboardingStatus = "", OsPlatform = Typed, DeviceNameStartsWith = Typed },
            DefenderLastSeenRange.Between(null, null),
            10);

        Assert.Equal(
            $"/api/machines?$filter=osPlatform%20eq%20'{Escaped}'%20and%20startswith(computerDnsName,'{Escaped}')&$top=10",
            url);
    }

    [Fact]
    public void Intune_SearchRequests_ForTheSampleValue()
    {
        const string head = "/deviceManagement/managedDevices?$top=25&$select=" + IntuneDeviceService.SelectFields + "&$filter=";

        Assert.Equal(head + $"startswith(deviceName,'{Escaped}')", IntuneDeviceService.BuildDeviceNameSearchUrl(Typed, 25));
        Assert.Equal(head + $"startswith(userPrincipalName,'{Escaped}')", IntuneDeviceService.BuildUserPrincipalNameSearchUrl(Typed, 25));
        Assert.Equal(head + $"serialNumber%20eq%20'{Escaped}'", IntuneDeviceService.BuildSerialNumberSearchUrl(Typed, 25));
    }
}
