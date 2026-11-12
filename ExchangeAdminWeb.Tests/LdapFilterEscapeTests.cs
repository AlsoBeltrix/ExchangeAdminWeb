using System.Text;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The one escaper every LDAP filter value goes through: the five characters RFC 4515 names become a backslash and two hex
/// digits, and every other character is left exactly as it is.
/// </summary>
public class LdapFilterEscapeTests
{
    [Theory]
    [InlineData('\\', @"\5c")]
    [InlineData('*', @"\2a")]
    [InlineData('(', @"\28")]
    [InlineData(')', @"\29")]
    [InlineData('\0', @"\00")]
    public void EachSpecialCharacter_BecomesItsHexEscape(char special, string expected)
    {
        Assert.Equal(expected, ProtectedPrincipalService.EscapeLdapFilter(special.ToString()));
        Assert.Equal("a" + expected + "b", ProtectedPrincipalService.EscapeLdapFilter("a" + special + "b"));
    }

    [Fact]
    public void EveryOtherUtf16CodeUnit_IsLeftAsItIs()
    {
        var unchanged = 0;
        for (var code = 0; code <= 0xFFFF; code++)
        {
            var c = (char)code;
            if (c is '\\' or '*' or '(' or ')' or '\0')
                continue;

            Assert.Equal(c.ToString(), ProtectedPrincipalService.EscapeLdapFilter(c.ToString()));
            unchanged++;
        }

        Assert.Equal(65531, unchanged);
    }

    [Fact]
    public void TheWholeCharacterTableInOneValue_EscapesOnlyTheFive()
    {
        var input = new StringBuilder();
        var expected = new StringBuilder();
        for (var code = 0; code <= 0xFFFF; code++)
        {
            var c = (char)code;
            input.Append(c);
            expected.Append(code switch
            {
                0x5C => @"\5c",
                0x2A => @"\2a",
                0x28 => @"\28",
                0x29 => @"\29",
                0x00 => @"\00",
                _ => c.ToString(),
            });
        }

        var escaped = ProtectedPrincipalService.EscapeLdapFilter(input.ToString());

        Assert.Equal(expected.ToString(), escaped);
        Assert.Equal(65536 + 5 * 2, escaped.Length);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("O'Brien, Pat <pat@contoso.test> & co = 1/2 | !~ $x", "O'Brien, Pat <pat@contoso.test> & co = 1/2 | !~ $x")]
    [InlineData("Zürich 東京", "Zürich 東京")]
    [InlineData(@"\2a", @"\5c2a")]
    [InlineData(@"\\", @"\5c\5c")]
    [InlineData("*)(sAMAccountName=*", @"\2a\29\28sAMAccountName=\2a")]
    [InlineData("CN=Smith\\, Jo (Contractor)*\0,OU=x", @"CN=Smith\5c, Jo \28Contractor\29\2a\00,OU=x")]
    public void WholeValues_ArePinned(string input, string expected)
    {
        Assert.Equal(expected, ProtectedPrincipalService.EscapeLdapFilter(input));
    }
}
