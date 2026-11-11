using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>The one builder of a PowerShell credential from a vault secret's user name, password and domain.</summary>
public class VaultCredentialTests
{
    [Fact]
    public void ABareName_IsQualifiedWithTheSecretsDomain()
    {
        var credential = VaultCredential.ToPSCredential("svc-directory", "pw", "CONTOSO");

        Assert.Equal(@"CONTOSO\svc-directory", credential.UserName);
    }

    [Theory]
    [InlineData(@"FABRIKAM\svc-directory")]
    [InlineData("svc-directory@contoso.test")]
    public void ANameThatIsAlreadyQualified_IsLeftAsGiven(string username)
    {
        var credential = VaultCredential.ToPSCredential(username, "pw", "CONTOSO");

        Assert.Equal(username, credential.UserName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankDomain_LeavesTheNameAsGiven_NeverALeadingBackslash(string? domain)
    {
        var credential = VaultCredential.ToPSCredential("svc-directory", "pw", domain!);

        Assert.Equal("svc-directory", credential.UserName);
    }

    [Fact]
    public void ThePassword_IsCarriedWhole_AndReadOnly()
    {
        const string password = @"p@ss \w0rd'""";

        var credential = VaultCredential.ToPSCredential("svc-directory", password, "CONTOSO");

        Assert.Equal(password, credential.GetNetworkCredential().Password);
        Assert.True(credential.Password.IsReadOnly());
    }
}
