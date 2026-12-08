using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The vault connection read from the configuration database: the rules each value is held to, the exact sentence each
/// refusal gives, and the save that writes a value only while its row still holds what the page loaded.
/// </summary>
public sealed class VaultConnectionSettingsTests : IDisposable
{
    private const string Token = "https://platform.example.test/identity/api/oauth2/token/xpmplatform";
    private const string Vault = "https://vault.example.test/SecretServer";
    private const string Name = "Example_Platform_Client";

    private readonly TempDir _temp = new();
    private readonly AttributeEditorHarness.SwitchableStore _store;
    private readonly ModuleConfigService _moduleConfig;
    private readonly VaultConnectionSettings _settings;

    public VaultConnectionSettingsTests()
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_temp.Path);
        _store = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_temp.Path));
        _moduleConfig = new ModuleConfigService(new ModuleCatalog(), env, new ModuleConfigRepository(_store), NullLogger<ModuleConfigService>.Instance);
        _settings = new VaultConnectionSettings(_moduleConfig);
    }

    public void Dispose() => _temp.Dispose();

    private void Store(string? token, string? vault, string? name)
    {
        var values = new Dictionary<string, string>();
        if (token is not null)
            values[VaultConnectionSettings.TokenUrlKey] = token;
        if (vault is not null)
            values[VaultConnectionSettings.VaultUrlKey] = vault;
        if (name is not null)
            values[VaultConnectionSettings.CredentialTargetKey] = name;
        _moduleConfig.SaveModuleConfig(VaultConnectionSettings.ModuleKey, values);
    }

    [Fact]
    public void ThreeValidValues_AreTheConnection()
    {
        Store(Token, Vault, Name);

        var read = _settings.Read();

        Assert.Null(read.Refusal);
        Assert.Equal(new VaultConnection(Token, Vault, Name), read.Connection);
    }

    [Fact]
    public void SurroundingSpaces_AreTrimmed()
    {
        Store("  " + Token + " ", "\t" + Vault + "  ", "  " + Name + "  ");

        Assert.Equal(new VaultConnection(Token, Vault, Name), _settings.Read().Connection);
    }

    [Fact]
    public void NothingStored_RefusesNamingTheTokenAddress()
    {
        var read = _settings.Read();

        Assert.Null(read.Connection);
        Assert.Equal("Admin Settings, Vault: Token address is not set. No secret is read until it is.", read.Refusal);
    }

    public static TheoryData<string?, string?, string?, string> Refusals => new()
    {
        // each missing
        { null, Vault, Name, "Admin Settings, Vault: Token address is not set. No secret is read until it is." },
        { "  ", Vault, Name, "Admin Settings, Vault: Token address is not set. No secret is read until it is." },
        { Token, null, Name, "Admin Settings, Vault: Vault address is not set. No secret is read until it is." },
        { Token, "", Name, "Admin Settings, Vault: Vault address is not set. No secret is read until it is." },
        { Token, Vault, null, "Admin Settings, Vault: Stored credential name is not set. No secret is read until it is." },
        { Token, Vault, "   ", "Admin Settings, Vault: Stored credential name is not set. No secret is read until it is." },

        // http
        { "http://platform.example.test/token", Vault, Name, TokenInvalid },
        { Token, "http://vault.example.test", Name, VaultInvalid },

        // relative, or not an address
        { "platform.example.test/token", Vault, Name, TokenInvalid },
        { "/identity/api/oauth2/token", Vault, Name, TokenInvalid },
        { Token, "vault.example.test", Name, VaultInvalid },
        { Token, "https:vault.example.test", Name, VaultInvalid },
        { "ftp://platform.example.test/token", Vault, Name, TokenInvalid },

        // a user name or password in either address
        { "https://someone@platform.example.test/token", Vault, Name, TokenInvalid },
        { "https://someone:pass@platform.example.test/token", Vault, Name, TokenInvalid },
        { Token, "https://someone@vault.example.test", Name, VaultInvalid },
        { Token, "https://:pass@vault.example.test", Name, VaultInvalid },

        // a query or fragment on either address
        { Token, "https://vault.example.test/SecretServer?x=1", Name, VaultInvalid },
        { Token, "https://vault.example.test/SecretServer?", Name, VaultInvalid },
        { Token, "https://vault.example.test/SecretServer#part", Name, VaultInvalid },
        { "https://platform.example.test/token?scope=all", Vault, Name, TokenInvalid },
        { "https://platform.example.test/token#x", Vault, Name, TokenInvalid },
    };

    private const string TokenInvalid =
        "Admin Settings, Vault: Token address must be an absolute https address with no user name, password, query or fragment in it. No secret is read until it is corrected.";

    private const string VaultInvalid =
        "Admin Settings, Vault: Vault address must be an absolute https address with no user name, password, query or fragment in it. No secret is read until it is corrected.";

    [Theory]
    [MemberData(nameof(Refusals))]
    public void AValueMissingOrInvalid_IsRefused_WithItsExactSentence(string? token, string? vault, string? name, string sentence)
    {
        Store(token, vault, name);

        var read = _settings.Read();

        Assert.Null(read.Connection);
        Assert.Equal(sentence, read.Refusal);
        Assert.Equal(sentence, VaultConnectionSettings.Check(token, vault, name).Refusal);
    }

    [Fact]
    public void TheSentences_AreTheOnesThePageAndTheLogsShow()
    {
        Assert.Equal(TokenInvalid, VaultConnectionSettings.TokenUrlInvalid);
        Assert.Equal(VaultInvalid, VaultConnectionSettings.VaultUrlInvalid);
        Assert.Equal(
            "The vault connection could not be read from the configuration database, so no secret is read. Check the database, then Admin Settings, Vault.",
            VaultConnectionSettings.Unreadable);
    }

    [Fact]
    public void AStoreThatCannotBeRead_IsARefusal_NotAnEmptyConnection()
    {
        Store(Token, Vault, Name);
        _store.ReadsFail = true;

        var read = _settings.Read();

        Assert.Null(read.Connection);
        Assert.Equal(VaultConnectionSettings.Unreadable, read.Refusal);
    }

    // ---- the save ----------------------------------------------------------------------------------------

    private static Dictionary<string, string> Values(string? token = null, string? vault = null, string? name = null)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (token is not null)
            values[VaultConnectionSettings.TokenUrlKey] = token;
        if (vault is not null)
            values[VaultConnectionSettings.VaultUrlKey] = vault;
        if (name is not null)
            values[VaultConnectionSettings.CredentialTargetKey] = name;
        return values;
    }

    [Fact]
    public void Save_WritesTheChangedValues_AndTheNextReadIsThem()
    {
        var outcome = _settings.Save(Values(), Values(Token, Vault, Name));

        Assert.Equal(ModuleConfigSaveStatus.Saved, outcome.Status);
        Assert.Equal(new VaultConnection(Token, Vault, Name), _settings.Read().Connection);
    }

    [Fact]
    public void Save_RefusesAKeyChangedSinceThePageLoadedIt_NamingIt_AndWritesNothing()
    {
        Store(Token, Vault, Name);
        var loaded = Values(Token, Vault, Name);

        // Another administrator, or the other instance, changes the vault address after this page loaded.
        _moduleConfig.UpdateModuleValues(VaultConnectionSettings.ModuleKey, Values(vault: "https://other-vault.example.test"));

        var outcome = _settings.Save(loaded, Values(token: "https://platform2.example.test/token", vault: "https://mine.example.test"));

        Assert.Equal(ModuleConfigSaveStatus.ConcurrentChange, outcome.Status);
        Assert.Equal([VaultConnectionSettings.VaultUrlKey], outcome.ConflictingKeys);
        Assert.Equal(new VaultConnection(Token, "https://other-vault.example.test", Name), _settings.Read().Connection);
    }

    [Fact]
    public void Save_ReportsAKeyAlreadyHoldingTheWantedValue_AsAlreadyApplied()
    {
        Store(Token, Vault, Name);
        var loaded = Values(Token, Vault, Name);
        _moduleConfig.UpdateModuleValues(VaultConnectionSettings.ModuleKey, Values(name: "Other_Client"));

        var outcome = _settings.Save(loaded, Values(name: "Other_Client"));

        Assert.Equal(ModuleConfigSaveStatus.NothingToSave, outcome.Status);
        Assert.Equal([VaultConnectionSettings.CredentialTargetKey], outcome.AlreadyApplied);
        Assert.Empty(outcome.ConflictingKeys);
    }

    [Fact]
    public void TheSettingsType_TakesNoConfiguration()
    {
        foreach (var constructor in typeof(VaultConnectionSettings).GetConstructors(
                     System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
        {
            Assert.DoesNotContain(constructor.GetParameters(), p => typeof(IConfiguration).IsAssignableFrom(p.ParameterType));
        }
    }
}
