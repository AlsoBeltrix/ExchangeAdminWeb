using System.Net;
using System.Text;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The vault client: it logs in to the Delinea Platform only, asks for the connection at every secret read before
/// anything kept and before the credential store, refuses a read - null, never an exception - while the connection
/// cannot be used, reads nothing when it is built, and records how its last read ended.
/// </summary>
/// <remarks>
/// The real client over a handler that records every request whole and answers from this fixture. No vault, token
/// endpoint, directory or Graph is reached; the addresses are example.test, and the stored login is handed in.
/// </remarks>
public sealed class DelineaVaultClientTests : IDisposable
{
    private const string VaultUrl = "https://vault.example.test/SecretServer";
    private const string PlatformTokenUrl = "https://platform.example.test/identity/api/oauth2/token/xpmplatform";
    private const string Token = "fixture-token-not-for-any-log";
    private const string SecretValue = "fixture-secret-value-not-for-any-log";
    private const string BodyMarker = "fixture-body-marker-not-for-any-log";

    private readonly TempDir _temp = new();
    private readonly Recorder _net = new();
    private readonly CapturingLogger _logger = new();
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        foreach (var disposable in _disposables)
            disposable.Dispose();
        _net.Dispose();
        _temp.Dispose();
    }

    private IConfiguration Settings(string vaultUrl = VaultUrl, string tokenUrl = PlatformTokenUrl, Dictionary<string, string?>? more = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _temp.Path,
            ["Audit:RotationPeriod"] = "daily",
            ["Delinea:SecretServerUrl"] = vaultUrl,
            ["Delinea:PlatformTokenUrl"] = tokenUrl,
        };
        foreach (var pair in more ?? [])
            values[pair.Key] = pair.Value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private IWebHostEnvironment Environment()
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_temp.Path);
        return env;
    }

    private IHttpClientFactory Http()
    {
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(_net, disposeHandler: false));
        return http;
    }

    private (ExtendedLogService ExtendedLog, OperationTraceService Trace) Logs(IConfiguration settings)
    {
        var extendedLog = new ExtendedLogService(settings, Environment(), new AppSettingRepository(TestConfigStore.Create(_temp.Path)),
            NullLogger<ExtendedLogService>.Instance);
        extendedLog.SetLevel("Debug");
        _disposables.Add(extendedLog);
        var trace = new OperationTraceService(settings, new JsonlLogService(settings, NullLogger<JsonlLogService>.Instance));
        return (extendedLog, trace);
    }

    private DelineaService Vault(IConfiguration settings, Func<string, (string?, string?)>? storedLogin = null) =>
        Vault(settings, TestVault.From(settings), storedLogin);

    private DelineaService Vault(IConfiguration settings, Func<VaultConnectionRead> connection, Func<string, (string?, string?)>? storedLogin = null)
    {
        var (extendedLog, trace) = Logs(settings);
        return new DelineaService(Http(), connection, _logger, extendedLog, trace, storedLogin ?? (_ => ("fixture-client", "fixture-key")))
        {
            CredentialWindow = TimeSpan.Zero,
        };
    }

    private ModuleConfigService ModuleConfig() =>
        new(new ModuleCatalog(), Environment(), TestConfigStore.CreateModuleConfig(_temp.Path), NullLogger<ModuleConfigService>.Instance);

    private static string V2SlugAccount => Items(("slug", "username", "svc-fixture"), ("slug", "password", SecretValue), ("slug", "domain", "CONTOSO"));

    private static string Items(params (string NameProperty, string Name, string Value)[] items) =>
        "{\"id\":31,\"name\":\"" + BodyMarker + "\",\"items\":["
        + string.Join(",", items.Select(i => $"{{\"{i.NameProperty}\":\"{i.Name}\",\"itemValue\":\"{i.Value}\"}}"))
        + "]}";

    // ---- every constructor reads nothing and cannot throw --------------------------------------------------

    [Fact]
    public async Task TheTestConstructor_ReadsNeitherTheConnectionNorTheStoredLogin_AndCannotThrow()
    {
        var connectionReads = 0;
        var loginReads = 0;
        var (extendedLog, trace) = Logs(Settings());

        var vault = new DelineaService(Http(),
            () =>
            {
                connectionReads++;
                throw new InvalidOperationException("the connection may not be read when the client is built");
            },
            _logger, extendedLog, trace,
            _ =>
            {
                loginReads++;
                throw new InvalidOperationException("the stored login may not be read when the client is built");
            });

        Assert.Equal(0, connectionReads);
        Assert.Equal(0, loginReads);

        // And a read over a connection reader that throws is a refusal, not an exception.
        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(0, loginReads);
        Assert.Empty(_net.Requests);
    }

    [Fact]
    public async Task ThePublicConstructor_OverSettingsThatCannotBeRead_ReadsNothing_AndCannotThrow()
    {
        var environment = Substitute.For<IWebHostEnvironment>();
        environment.ContentRootPath.Returns(_ => throw new InvalidOperationException("no content root"));
        var (extendedLog, trace) = Logs(Settings());

        var vault = new DelineaService(Http(), new VaultConnectionSettings(environment), _logger, extendedLog, trace);

        Assert.Empty(environment.ReceivedCalls());
        Assert.Null(await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));
        Assert.Contains(_logger.Lines, line => line.Contains(VaultConnectionSettings.FileUnreadable, StringComparison.Ordinal));
        Assert.Empty(_net.Requests);
    }

    // The credential store is named once in the client: the method group the public constructor hands on. It is called
    // only through the reader, at a secret read.
    [Fact]
    public void TheClient_NamesTheCredentialStoreOnce_AsAMethodGroupTheContainerConstructorHandsOn()
    {
        var source = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Services", "DelineaService.cs"));

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(source, "ReadCredential"));
        Assert.Contains("CredentialManagerService.ReadCredential)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ReadCredential(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void NoConstructorOfTheClient_TakesTheConfiguration()
    {
        foreach (var constructor in typeof(DelineaService).GetConstructors(
                     System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
        {
            Assert.DoesNotContain(constructor.GetParameters(), p => typeof(IConfiguration).IsAssignableFrom(p.ParameterType));
        }
    }

    // ---- a connection that cannot be used refuses before anything else is read -----------------------------

    public static TheoryData<string> Refusals => new()
    {
        VaultConnectionSettings.FileMissing,
        VaultConnectionSettings.FileUnreadable,
        VaultConnectionSettings.FileNotJson,
        VaultConnectionSettings.TokenUrlNotSet,
        VaultConnectionSettings.TokenUrlInvalid,
        VaultConnectionSettings.VaultUrlNotSet,
        VaultConnectionSettings.VaultUrlInvalid,
        VaultConnectionSettings.CredentialTargetNotSet,
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task AConnectionThatCannotBeUsed_RefusesEveryRead_LogsItsSentence_AndReadsNoStoredLoginAndSendsNothing(string sentence)
    {
        var loginReads = 0;
        var vault = Vault(Settings(), () => VaultConnectionRead.Refused(sentence), _ =>
        {
            loginReads++;
            return ("fixture-client", "fixture-key");
        });

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Null(await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));

        Assert.Equal(2, _logger.Lines.Count(line => line == "No secret was read for secret 31: " + sentence));
        Assert.Equal(0, loginReads);
        Assert.Empty(_net.Requests);
        Assert.Null(vault.LastRead());
    }

    // A refused read is null whatever its report does: a log provider that throws turns no refusal into an exception.
    [Fact]
    public async Task ARefusedRead_IsNull_EvenWhenTheLoggerThrows()
    {
        var (extendedLog, trace) = Logs(Settings());
        var connection = TestVault.Of(PlatformTokenUrl, VaultUrl, "fixture-entry");

        var refused = new DelineaService(Http(), () => VaultConnectionRead.Refused(VaultConnectionSettings.FileMissing),
            new ThrowingLogger(), extendedLog, trace, _ => ("fixture-client", "fixture-key"));
        Assert.Null(await refused.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Null(await refused.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));

        var unreadable = new DelineaService(Http(), () => throw new InvalidOperationException("the fixture's connection reader fails"),
            new ThrowingLogger(), extendedLog, trace, _ => ("fixture-client", "fixture-key"));
        Assert.Null(await unreadable.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        var noLogin = new DelineaService(Http(), connection, new ThrowingLogger(), extendedLog, trace, _ => (null, null));
        Assert.Null(await noLogin.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Null(await noLogin.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(VaultReadOutcome.NoStoredLogin, noLogin.LastRead()!.Outcome);

        Assert.Empty(_net.Requests);
    }

    // The connection is asked for before the kept credential: a connection that can no longer be used refuses even an
    // answer kept a moment before.
    [Fact]
    public async Task AConnectionThatCanNoLongerBeUsed_RefusesEvenACredentialKeptAMomentBefore()
    {
        _net.SecretBody = V2SlugAccount;
        var usable = true;
        var connection = TestVault.From(Settings());
        var (extendedLog, trace) = Logs(Settings());
        var vault = new DelineaService(Http(), () => usable ? connection() : VaultConnectionRead.Refused(VaultConnectionSettings.FileMissing),
            _logger, extendedLog, trace, _ => ("fixture-client", "fixture-key"));

        Assert.NotNull(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.NotNull(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken)); // kept
        var sent = _net.Requests.Count;

        usable = false;
        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(sent, _net.Requests.Count);
    }

    [Fact]
    public async Task WithNoFileInTheContentRoot_EveryReadRefuses_NamingTheFile()
    {
        var (extendedLog, trace) = Logs(Settings());
        var vault = new DelineaService(Http(), new VaultConnectionSettings(Environment()), _logger, extendedLog, trace);

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        Assert.Contains("No secret was read for secret 31: " + VaultConnectionSettings.FileMissing, _logger.Lines);
        Assert.Empty(_net.Requests);
    }

    // One session serves the process; a connection that is not the one it opened with is refused, never switched to.
    [Fact]
    public async Task AConnectionOtherThanTheOneTheSessionOpenedWith_IsRefused_NotSwitchedTo()
    {
        _net.SecretBody = V2SlugAccount;
        var first = VaultConnectionRead.Of(new VaultConnection(PlatformTokenUrl, VaultUrl, "fixture-entry"));
        var other = VaultConnectionRead.Of(new VaultConnection("https://other-platform.example.test/token", "https://other-vault.example.test", "other-entry"));
        var reads = 0;
        var vault = Vault(Settings(), () => ++reads == 1 ? first : other);

        Assert.NotNull(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        var sent = _net.Requests.Count;

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(sent, _net.Requests.Count);
        Assert.Contains("No secret was read for secret 31: " + DelineaService.ConnectionChanged, _logger.Lines);
        Assert.All(_net.Requests, request => Assert.DoesNotContain("other-", request, StringComparison.Ordinal));
    }

    // ---- the container builds both by type, reading nothing ------------------------------------------------

    [Fact]
    public async Task TheContainer_BuildsTheClientAndTheProtectionService_OverAnEmptyContentRoot_WithoutAThrow()
    {
        var program = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Program.cs"));
        Assert.Contains("builder.Services.AddSingleton<VaultConnectionSettings>();", program, StringComparison.Ordinal);
        Assert.Contains("builder.Services.AddSingleton<DelineaService>();", program, StringComparison.Ordinal);
        // Registered by type and named nowhere else: no factory, no instance built or resolved at start-up.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(program, @"\bDelineaService\b"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(program, @"\bVaultConnectionSettings\b"));

        var settings = Settings();
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(Environment());
        services.AddSingleton(new ModuleCatalog());
        services.AddSingleton(TestConfigStore.CreateModuleConfig(_temp.Path));
        services.AddSingleton(TestConfigStore.CreateProtectedPrincipal(_temp.Path));
        services.AddSingleton(Http());
        services.AddLogging();
        services.AddSingleton(sp => new ExtendedLogService(settings, sp.GetRequiredService<IWebHostEnvironment>(),
            new AppSettingRepository(TestConfigStore.Create(_temp.Path)), NullLogger<ExtendedLogService>.Instance));
        services.AddSingleton(new JsonlLogService(settings, NullLogger<JsonlLogService>.Instance));
        services.AddSingleton<OperationTraceService>();
        services.AddSingleton<ModuleConfigService>();
        services.AddSingleton<VaultConnectionSettings>();
        services.AddSingleton<DelineaService>();
        services.AddSingleton<ProtectedPrincipalService>();
        await using var provider = services.BuildServiceProvider();

        var vault = provider.GetRequiredService<DelineaService>();
        provider.GetRequiredService<ProtectedPrincipalService>();

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Empty(_net.Requests);
    }

    // ---- the Platform login and the v2 read ---------------------------------------------------------------

    [Fact]
    public async Task TheTokenIsAskedOfThePlatform_WithTheStoredNameAsItIs_AndTheSecretOfTheV2Call()
    {
        _net.SecretBody = V2SlugAccount;
        var vault = Vault(Settings());

        var credential = await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        var fields = await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);

        Assert.Equal(("svc-fixture", SecretValue, "CONTOSO"), credential);
        Assert.Equal(SecretValue, fields!["Password"]);
        Assert.Equal(
        [
            "POST https://platform.example.test/identity/api/oauth2/token/xpmplatform\n"
            + "Content-Type: application/x-www-form-urlencoded\n"
            + "\n"
            + "grant_type=client_credentials&scope=xpmheadless&client_id=fixture-client&client_secret=fixture-key",
            "GET https://vault.example.test/SecretServer/api/v2/secrets/31\n"
            + "Accept: application/json\n"
            + "Authorization: Bearer " + Token + "\n"
            + "\n",
            "GET https://vault.example.test/SecretServer/api/v2/secrets/31\n"
            + "Accept: application/json\n"
            + "Authorization: Bearer " + Token + "\n"
            + "\n",
        ], _net.Requests);
    }

    [Fact]
    public async Task NoRequestCarriesThePrefix_OrGoesToTheOldLoginOrTheV1Call()
    {
        _net.SecretBody = V2SlugAccount;
        var vault = Vault(Settings(vaultUrl: "https://vault.example.test/"), _ => ("sdk-client-as-stored", "fixture-key"));

        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);

        Assert.Equal(2, _net.Requests.Count);
        Assert.EndsWith("&client_id=sdk-client-as-stored&client_secret=fixture-key", _net.Requests[0], StringComparison.Ordinal);
        Assert.All(_net.Requests, request =>
        {
            Assert.DoesNotContain("client_id=sdk-client-sdk-client-", request, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/SecretServer/oauth2/token", request, StringComparison.Ordinal);
            Assert.DoesNotContain("/api/v1/", request, StringComparison.Ordinal);
        });
        Assert.StartsWith("GET https://vault.example.test/api/v2/secrets/31\n", _net.Requests[1], StringComparison.Ordinal);

        var plain = Vault(Settings());
        _net.Requests.Clear();
        await plain.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        Assert.EndsWith("&client_id=fixture-client&client_secret=fixture-key", _net.Requests[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusedLogin_FailsTheRead()
    {
        _net.TokenStatus = _ => HttpStatusCode.Unauthorized;
        var vault = Vault(Settings());

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        Assert.NotEmpty(_net.Requests);
        Assert.All(_net.Requests, request => Assert.StartsWith("POST " + PlatformTokenUrl + "\n", request, StringComparison.Ordinal));
    }

    // ---- the token is kept and renewed, and a failed login reloads the stored login once --------------------

    [Fact]
    public async Task TheTokenIsKept_AndAskedForAgainInsideFiveMinutesOfItsExpiry()
    {
        _net.SecretBody = V2SlugAccount;
        var vault = Vault(Settings());

        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        Assert.Equal(1, _net.TokenRequests);

        _net.ExpiresIn = 200; // inside the five minutes at once
        var shortLived = Vault(Settings());
        _net.Requests.Clear();
        await shortLived.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        await shortLived.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        Assert.Equal(2, _net.TokenRequests);
    }

    [Fact]
    public async Task AFailedLogin_ReloadsTheStoredLogin_AndTriesOnceMore()
    {
        _net.SecretBody = V2SlugAccount;
        _net.TokenStatus = body => body.Contains("first-client", StringComparison.Ordinal) ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
        var reads = 0;
        var vault = Vault(Settings(), _ => ++reads == 1 ? ("first-client", "first-key") : ("second-client", "second-key"));

        var credential = await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);

        Assert.Equal(("svc-fixture", SecretValue, "CONTOSO"), credential);
        Assert.Equal(2, _net.TokenRequests);
        Assert.EndsWith("client_id=second-client&client_secret=second-key", _net.Requests[1], StringComparison.Ordinal);
        Assert.StartsWith(_net.Requests[0][.._net.Requests[0].IndexOf('\n')], _net.Requests[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASecretReadTheVaultRefusesAsUnauthorised_TakesANewTokenAndReadsOnceMore()
    {
        _net.SecretBody = V2SlugAccount;
        _net.SecretStatus = attempt => attempt == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK;
        var vault = Vault(Settings());

        var credential = await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);

        Assert.NotNull(credential);
        Assert.Equal(2, _net.TokenRequests);
        Assert.Equal(2, _net.Requests.Count(r => r.StartsWith("GET https://vault.example.test/SecretServer/api/v2/secrets/31\n", StringComparison.Ordinal)));
    }

    // A held token whose expiry is not in the future - however far in the past - is not fresh: the next read logs in
    // again instead of failing on the expiry.
    [Fact]
    public async Task AHeldTokenWithTheEarliestExpiry_IsNotFresh_AndTheNextReadLogsInAgain()
    {
        _net.SecretBody = V2SlugAccount;
        var vault = Vault(Settings());
        Assert.NotNull(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        var session = typeof(DelineaService).GetField("_session", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(vault)!;
        session.GetType().GetMethod("HoldToken")!.Invoke(session, ["held-token", DateTime.MinValue]);

        Assert.Equal(("svc-fixture", SecretValue, "CONTOSO"), await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(2, _net.TokenRequests);
        Assert.DoesNotContain(_net.Requests, request => request.Contains("held-token", StringComparison.Ordinal));
    }

    // A read whose token the vault refuses drops that token only if it is still the one held: a newer token another read
    // took in the meantime is used, not discarded for a further login.
    [Fact]
    public async Task ARefusedToken_IsDroppedOnlyIfStillHeld_SoANewerTokenAnotherReadTookIsUsed()
    {
        const string Newer = "fixture-newer-token";
        _net.SecretBody = V2SlugAccount;
        // Secret requests in order: the other read's first (refused), its retry, this read's first (refused), its retry.
        _net.SecretStatus = attempt => attempt is 1 or 3 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK;
        var vault = Vault(Settings());
        _net.BeforeSecretAnswer = async () =>
        {
            _net.TokenBody = "{\"access_token\":\"" + Newer + "\",\"expires_in\":3600}";
            Assert.NotNull(await vault.GetCredentialsBySecretIdAsync(32, TestContext.Current.CancellationToken));
        };

        Assert.NotNull(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        Assert.Equal(2, _net.TokenRequests); // the first login, and the other read's; none for this read's refusal
        Assert.Contains("Authorization: Bearer " + Newer + "\n", _net.Requests[^1], StringComparison.Ordinal);
        Assert.StartsWith("GET https://vault.example.test/SecretServer/api/v2/secrets/31\n", _net.Requests[^1], StringComparison.Ordinal);
    }

    // ---- a field is found by its display name, or by its slug -----------------------------------------------

    [Theory]
    [InlineData("Username", "username")]
    [InlineData("Username", "user-name")]
    [InlineData("Password", "password")]
    [InlineData("Domain", "domain")]
    [InlineData("Tenant ID", "tenant-id")]
    [InlineData("Tenant ID", "tenant_id")]
    [InlineData("Tenant ID", "TenantId")]
    [InlineData("Application ID", "application-id")]
    [InlineData("Application ID", "application id")]
    [InlineData("Client Secret", "client-secret")]
    [InlineData("Client Secret", "CLIENT_SECRET")]
    public async Task AFieldWithNoDisplayName_IsFoundByItsSlug(string asked, string slug)
    {
        _net.SecretBody = Items(("slug", "something-else", "other"), ("slug", slug, "the-value"));
        var vault = Vault(Settings());

        var fields = await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);
        Assert.NotNull(fields);

        Assert.Equal("the-value", fields.GetValueOrDefault(asked));
        Assert.Null(fields.GetValueOrDefault("Not " + asked));
    }

    [Theory]
    [InlineData("Username")]
    [InlineData("Password")]
    [InlineData("Domain")]
    public async Task AnAccountSecretWithSlugsOnly_IsRead_AndOneShortOfAFieldIsNoCredentialAtAll(string missing)
    {
        var all = new[] { ("slug", "username", "svc-fixture"), ("slug", "password", SecretValue), ("slug", "domain", "CONTOSO") };
        var vault = Vault(Settings());

        _net.SecretBody = Items(all);
        Assert.Equal(("svc-fixture", SecretValue, "CONTOSO"), await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        _net.SecretBody = Items(all.Where(i => !string.Equals(i.Item2, missing, StringComparison.OrdinalIgnoreCase)).ToArray());
        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Contains(_logger.Lines, line => line.Contains("missing", StringComparison.Ordinal) && line.Contains("31", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADisplayName_IsUsedWhenTheResponseCarriesOne()
    {
        _net.SecretBody = "{\"items\":[{\"fieldName\":\"Tenant ID\",\"slug\":\"something-unrelated\",\"itemValue\":\"by-name\"},"
            + "{\"fieldName\":\"\",\"slug\":\"application-id\",\"itemValue\":\"by-slug\"},"
            + "{\"fieldName\":null,\"slug\":\"client-secret\",\"itemValue\":\"by-slug-too\"}]}";
        var vault = Vault(Settings());

        var fields = await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);
        Assert.NotNull(fields);

        Assert.Equal("by-name", fields.GetValueOrDefault("Tenant ID"));
        Assert.Equal("by-slug", fields.GetValueOrDefault("Application ID"));
        Assert.Equal("by-slug-too", fields.GetValueOrDefault("Client Secret"));
        Assert.Null(fields.GetValueOrDefault("something-unrelated"));
    }

    // A Graph app secret short of a field builds no client: never one over a partial credential.
    [Theory]
    [InlineData("tenant-id")]
    [InlineData("application-id")]
    [InlineData("client-secret")]
    public async Task AGraphSecretShortOfAField_BuildsNoClient(string missing)
    {
        var settings = Settings();
        var moduleConfig = ModuleConfig();
        moduleConfig.SaveModuleConfig("MfaReset", new Dictionary<string, string> { [StoredKey.GraphSecret] = "31" });
        var all = new[] { ("slug", "tenant-id", "t"), ("slug", "application-id", "a"), ("slug", "client-secret", SecretValue) };
        var factory = new GraphClientFactory(moduleConfig, Vault(settings), Http());

        _net.SecretBody = Items(all);
        Assert.Equal(GraphClientFailure.None, (await factory.GetClientAsync("MfaReset")).Failure);

        _net.SecretBody = Items(all.Where(i => i.Item2 != missing).ToArray());
        var lookup = await factory.GetClientAsync("MfaReset");
        Assert.Null(lookup.Client);
        Assert.Equal(GraphClientFailure.SecretIncomplete, lookup.Failure);
        Assert.Equal("Graph API credentials incomplete in Delinea.",
            Assert.Throws<InvalidOperationException>(() => lookup.ClientOrThrow("MFA Reset")).Message);
    }

    // ---- the last read ----------------------------------------------------------------------------------------

    [Fact]
    public async Task TheLastRead_IsNoneYet_ThenSaysHowEachReadThatAskedTheVaultEnded()
    {
        var clock = new ManualClock();
        var stored = false;
        var (extendedLog, trace) = Logs(Settings());
        var vault = new DelineaService(Http(), TestVault.Of(PlatformTokenUrl, VaultUrl, "fixture-entry"), _logger, extendedLog, trace,
            _ => stored ? ("fixture-client", "fixture-key") : (null, null))
        {
            Clock = clock,
        };

        Assert.Null(vault.LastRead());

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(new VaultLastRead(clock.GetUtcNow(), VaultReadOutcome.NoStoredLogin, "fixture-entry"), vault.LastRead());
        Assert.Empty(_net.Requests);

        stored = true;
        _net.SecretBody = V2SlugAccount;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        var worked = new VaultLastRead(clock.GetUtcNow(), VaultReadOutcome.Worked, "fixture-entry");
        Assert.Equal(worked, vault.LastRead());

        // A kept answer asks nothing of the vault and changes nothing.
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.NotNull(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(worked, vault.LastRead());

        clock.Advance(TimeSpan.FromSeconds(10));
        _net.SecretStatus = _ => HttpStatusCode.NotFound;
        Assert.Null(await vault.GetSecretFieldsAsync(32, TestContext.Current.CancellationToken));
        Assert.Equal(new VaultLastRead(clock.GetUtcNow(), VaultReadOutcome.SecretNotReturned, "fixture-entry"), vault.LastRead());
    }

    // ---- the vault status Admin Settings shows ------------------------------------------------------------

    private (VaultConnectionSettings File, DelineaService Vault, Func<int> FileReads) StatusSources(
        string? fileText, Func<string, (string?, string?)> storedLogin, ManualClock clock)
    {
        var path = Path.Combine(_temp.Path, VaultConnectionSettings.FileName);
        if (fileText is not null)
            File.WriteAllText(path, fileText);

        var reads = 0;
        var settings = new VaultConnectionSettings(() =>
        {
            reads++;
            return path;
        });
        var (extendedLog, trace) = Logs(Settings());
        var vault = new DelineaService(Http(), settings.Read, _logger, extendedLog, trace, storedLogin)
        {
            Clock = clock,
            CredentialWindow = TimeSpan.Zero,
        };
        return (settings, vault, () => reads);
    }

    private static string ConnectionFile(string name) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [VaultConnectionSettings.TokenUrlKey] = PlatformTokenUrl,
            [VaultConnectionSettings.VaultUrlKey] = VaultUrl,
            [VaultConnectionSettings.CredentialTargetKey] = name,
        });

    [Fact]
    public async Task TheVaultStatus_ClaimsOnlyWhatAReadHasShown_AndDrawingItReadsNothing()
    {
        var clock = new ManualClock();
        var stored = false;
        var (file, vault, fileReads) = StatusSources(ConnectionFile("fixture-entry"),
            _ => stored ? ("fixture-client", "fixture-key") : (null, null), clock);

        // A good file in place, and no secret read yet: the status says the file has not been read, and drawing it
        // reads no file.
        Assert.Equal("Vault: vault-connection.json has not been read yet. It is read at the first secret read after the application starts.",
            VaultStatus.Of(file, vault));
        Assert.Equal(0, fileReads());

        // The file read by itself is not a read that asked the vault.
        file.Read();
        Assert.Equal($"Vault: {VaultUrl}, stored login 'fixture-entry'. No secret read has finished yet.", VaultStatus.Of(file, vault));

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal($"Vault: {VaultUrl}, stored login 'fixture-entry'. The last secret read failed ({VaultStatus.Time(clock.GetUtcNow())}): "
            + "no stored login could be read under that name for this instance's account.", VaultStatus.Of(file, vault));

        stored = true;
        _net.SecretBody = V2SlugAccount;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal($"Vault: {VaultUrl}, stored login 'fixture-entry'. The last secret read worked ({VaultStatus.Time(clock.GetUtcNow())}).",
            VaultStatus.Of(file, vault));

        _net.SecretStatus = _ => HttpStatusCode.NotFound;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await vault.GetSecretFieldsAsync(32, TestContext.Current.CancellationToken));
        Assert.Equal($"Vault: {VaultUrl}, stored login 'fixture-entry'. The last secret read failed ({VaultStatus.Time(clock.GetUtcNow())}): "
            + "the vault did not return the secret (the application log has the reason).", VaultStatus.Of(file, vault));

        Assert.Equal(1, fileReads());
    }

    // A read its caller cancels after it asked the vault records nothing, so the status says no read has finished.
    [Fact]
    public async Task TheVaultStatus_AfterACancelledRead_SaysNoReadHasFinished()
    {
        var (file, vault, _) = StatusSources(ConnectionFile("fixture-entry"), _ => ("fixture-client", "fixture-key"), new ManualClock());
        _net.SecretBody = V2SlugAccount;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _net.BeforeSecretAnswer = () =>
        {
            cancel.Cancel();
            cancel.Token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vault.GetCredentialsBySecretIdAsync(31, cancel.Token));

        Assert.Equal(1, _net.TokenRequests); // it logged in, and was cancelled as it asked for the secret
        Assert.Null(vault.LastRead());
        Assert.Equal($"Vault: {VaultUrl}, stored login 'fixture-entry'. No secret read has finished yet.", VaultStatus.Of(file, vault));
    }

    [Fact]
    public async Task TheVaultStatus_AfterAReadWithTheFileMissing_GivesTheFilesSentence()
    {
        var (file, vault, _) = StatusSources(null, _ => ("fixture-client", "fixture-key"), new ManualClock());
        Assert.Equal(VaultStatus.NotReadYet, VaultStatus.Of(file, vault));

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        Assert.Equal("Vault: " + VaultConnectionSettings.FileMissing, VaultStatus.Of(file, vault));
        Assert.Empty(_net.Requests);
    }

    [Fact]
    public async Task TheVaultStatus_ALoginThePlatformRefused_SaysSo()
    {
        var clock = new ManualClock();
        var (file, vault, _) = StatusSources(ConnectionFile("fixture-entry"), _ => ("fixture-client", "fixture-key"), clock);
        _net.TokenStatus = _ => HttpStatusCode.BadRequest;

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        Assert.Equal($"Vault: {VaultUrl}, stored login 'fixture-entry'. The last secret read failed ({VaultStatus.Time(clock.GetUtcNow())}): "
            + "the login to the Platform did not succeed (the application log has the reason).", VaultStatus.Of(file, vault));
    }

    [Fact]
    public async Task TheVaultStatus_ASecretShortOfAField_SaysTheVaultReturnedItButItLacksAField()
    {
        var clock = new ManualClock();
        var (file, vault, _) = StatusSources(ConnectionFile("fixture-entry"), _ => ("fixture-client", "fixture-key"), clock);
        _net.SecretBody = Items(("slug", "username", "svc-fixture"), ("slug", "password", SecretValue));

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        Assert.Equal($"Vault: {VaultUrl}, stored login 'fixture-entry'. The last secret read failed ({VaultStatus.Time(clock.GetUtcNow())}): "
            + "the vault returned the secret, but it lacks a field this application needs (the application log has the reason).",
            VaultStatus.Of(file, vault));
    }

    // The vault status asks for the last read on every render: that answer comes from memory and never reads the
    // connection, the stored login or the vault.
    [Fact]
    public async Task TheLastRead_ReadsNeitherTheConnectionNorTheStoredLogin_AndSendsNothing()
    {
        var connectionReads = 0;
        var loginReads = 0;
        var connection = TestVault.Of(PlatformTokenUrl, VaultUrl, "fixture-entry");
        var vault = Vault(Settings(),
            () =>
            {
                connectionReads++;
                return connection();
            },
            _ =>
            {
                loginReads++;
                return ("fixture-client", "fixture-key");
            });

        Assert.Null(vault.LastRead());
        Assert.Equal(0, connectionReads);
        Assert.Equal(0, loginReads);
        Assert.Empty(_net.Requests);

        _net.SecretBody = V2SlugAccount;
        Assert.NotNull(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        var (connectionsBefore, loginsBefore, sentBefore) = (connectionReads, loginReads, _net.Requests.Count);

        Assert.Equal(VaultReadOutcome.Worked, vault.LastRead()?.Outcome);
        Assert.Equal(VaultReadOutcome.Worked, vault.LastRead()?.Outcome);
        Assert.Equal(connectionsBefore, connectionReads);
        Assert.Equal(loginsBefore, loginReads);
        Assert.Equal(sentBefore, _net.Requests.Count);
    }

    [Fact]
    public async Task ALoginThePlatformRefuses_OrAnAnswerThatIsNotAToken_IsRecordedAsTheLogin()
    {
        var vault = Vault(Settings());
        _net.TokenStatus = _ => HttpStatusCode.BadRequest;
        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(VaultReadOutcome.LoginFailed, vault.LastRead()!.Outcome);

        var other = Vault(Settings());
        _net.TokenStatus = _ => HttpStatusCode.OK;
        _net.TokenBody = "<html>" + BodyMarker + "</html>";
        Assert.Null(await other.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(VaultReadOutcome.LoginFailed, other.LastRead()!.Outcome);
    }

    // Whatever stops the login - a server error, the token address unreachable, a timeout - is recorded as the login, for
    // both kinds of read, and no secret is asked for.
    public static TheoryData<string> LoginFailures => ["server error", "unreachable", "timeout"];

    [Theory]
    [MemberData(nameof(LoginFailures))]
    public async Task ALoginThatFailsForAnyReason_IsRecordedAsTheLogin_NeverAsTheSecret(string failure)
    {
        switch (failure)
        {
            case "server error":
                _net.TokenStatus = _ => HttpStatusCode.ServiceUnavailable;
                break;
            case "unreachable":
                _net.TokenFailure = () => new HttpRequestException("no route to the fixture's token address");
                break;
            default:
                _net.TokenFailure = () => new TaskCanceledException("the fixture's token request timed out");
                break;
        }

        var vault = Vault(Settings());
        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(VaultReadOutcome.LoginFailed, vault.LastRead()!.Outcome);
        Assert.Null(await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));
        Assert.Equal(VaultReadOutcome.LoginFailed, vault.LastRead()!.Outcome);
        Assert.All(_net.Requests, request => Assert.StartsWith("POST ", request, StringComparison.Ordinal));
    }

    // A secret the vault returned short of Username, Password or Domain is its own outcome, not one the vault withheld.
    [Theory]
    [InlineData("username")]
    [InlineData("password")]
    [InlineData("domain")]
    public async Task ASecretReturnedShortOfAField_IsRecordedAsIncomplete_NotAsNotReturned(string missing)
    {
        var all = new[] { ("slug", "username", "svc-fixture"), ("slug", "password", SecretValue), ("slug", "domain", "CONTOSO") };
        _net.SecretBody = Items(all.Where(i => i.Item2 != missing).ToArray());
        var vault = Vault(Settings());

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        Assert.Equal(VaultReadOutcome.SecretIncomplete, vault.LastRead()!.Outcome);
    }

    // A refused login whose error member is not text is still reported and still retried once with the stored login.
    [Theory]
    [InlineData("{\"error\":17}")]
    [InlineData("{\"error\":{\"code\":\"x\"}}")]
    [InlineData("[\"error\"]")]
    public async Task ARefusedLoginWhoseErrorIsNotText_IsLoggedAndRetried_NotAThrow(string errorBody)
    {
        _net.TokenStatus = _ => HttpStatusCode.BadRequest;
        _net.TokenErrorBody = errorBody;
        var vault = Vault(Settings());

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));

        Assert.Equal(2, _net.TokenRequests);
        Assert.Contains(_logger.Lines, line => line.StartsWith("Delinea auth failed: BadRequest | OAuthError: ", StringComparison.Ordinal));
        Assert.Equal(VaultReadOutcome.LoginFailed, vault.LastRead()!.Outcome);
    }

    [Fact]
    public void TheStatusSentences_AreTrueForEveryPathThatRecordsThem()
    {
        var opening = $"Vault: {VaultUrl}, stored login 'fixture-entry'. ";
        var at = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        var connection = VaultConnectionRead.Of(new VaultConnection(PlatformTokenUrl, VaultUrl, "fixture-entry"));
        string Of(VaultReadOutcome outcome) => VaultStatus.Text(connection, new VaultLastRead(at, outcome, "fixture-entry"));
        var failed = opening + $"The last secret read failed ({VaultStatus.Time(at)}): ";

        Assert.Equal(opening + $"The last secret read worked ({VaultStatus.Time(at)}).", Of(VaultReadOutcome.Worked));
        Assert.Equal(failed + "no stored login could be read under that name for this instance's account.", Of(VaultReadOutcome.NoStoredLogin));
        Assert.Equal(failed + "the login to the Platform did not succeed (the application log has the reason).", Of(VaultReadOutcome.LoginFailed));
        Assert.Equal(failed + "the vault did not return the secret (the application log has the reason).", Of(VaultReadOutcome.SecretNotReturned));
        Assert.Equal(failed + "the vault returned the secret, but it lacks a field this application needs (the application log has the reason).",
            Of(VaultReadOutcome.SecretIncomplete));
    }

    // ---- no secret, token or response body in any log, trace or message -------------------------------------

    [Fact]
    public async Task NoSecret_Token_OrResponseBody_IsInAnyLogLine()
    {
        var settings = Settings();
        var vault = Vault(settings, _ => ("fixture-client", "fixture-key-not-for-any-log"));

        _net.SecretBody = V2SlugAccount;
        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);
        _net.SecretBody = "{\"items\":[{\"itemValue\":\"" + SecretValue + "\",\"" + BodyMarker + "\":1}]}"; // a field with no name at all
        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        _net.SecretBody = "not json " + BodyMarker;
        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);
        _net.SecretStatus = _ => HttpStatusCode.Forbidden;
        await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);

        var refused = Vault(settings, _ => ("fixture-client", "fixture-key-not-for-any-log"));
        _net.TokenStatus = _ => HttpStatusCode.BadRequest;
        await refused.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken);
        await refused.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken);

        foreach (var disposable in _disposables)
            disposable.Dispose();
        _disposables.Clear();
        var written = Directory.GetFiles(_temp.Path, "*.jsonl", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
        Assert.NotEmpty(written);
        Assert.NotEmpty(_logger.Lines);
        foreach (var line in written.Concat(_logger.Lines))
        {
            Assert.DoesNotContain(Token, line, StringComparison.Ordinal);
            Assert.DoesNotContain(SecretValue, line, StringComparison.Ordinal);
            Assert.DoesNotContain(BodyMarker, line, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-key-not-for-any-log", line, StringComparison.Ordinal);
        }
    }

    // A token address that answers with something that is not a token - a page, JSON with no token in it - is reported
    // as the token response, not as a secret that could not be read; and nothing of the response is logged.
    [Theory]
    [InlineData("<html>" + BodyMarker + "</html>")]
    [InlineData("{\"error\":\"" + BodyMarker + "\"}")]
    [InlineData("{\"access_token\":17,\"expires_in\":\"" + BodyMarker + "\"}")]
    [InlineData("{\"access_token\":\"\",\"expires_in\":3600}")]
    public async Task ATokenResponseThatIsNotAToken_IsReportedAsTheTokenResponse_NotAsAnUnreadableSecret(string tokenBody)
    {
        _net.TokenBody = tokenBody;
        var vault = Vault(Settings());

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Null(await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));

        Assert.Equal(2, _net.Requests.Count); // one token request for each read; no secret was asked for
        Assert.All(_net.Requests, request => Assert.StartsWith("POST ", request, StringComparison.Ordinal));
        Assert.Equal(2, _logger.Lines.Count(line => line.StartsWith("Delinea token response could not be read: it was not the JSON expected", StringComparison.Ordinal)));
        Assert.Contains(_logger.Lines, line => line.Contains(DelineaService.TokenResponseNotReadable, StringComparison.Ordinal));
        Assert.DoesNotContain(_logger.Lines, line => line.Contains("could not be read: the vault's response was not the JSON expected", StringComparison.Ordinal));
        Assert.All(_logger.Lines, line => Assert.DoesNotContain(BodyMarker, line, StringComparison.Ordinal));
    }

    // And the other way: a good token and a secret body that is not JSON is the secret's own message, with no token message.
    [Fact]
    public async Task ASecretBodyThatIsNotJson_IsReportedAsTheSecret_NotAsTheToken()
    {
        _net.SecretBody = "<html>" + BodyMarker + "</html>";
        var vault = Vault(Settings());

        Assert.Null(await vault.GetCredentialsBySecretIdAsync(31, TestContext.Current.CancellationToken));
        Assert.Null(await vault.GetSecretFieldsAsync(31, TestContext.Current.CancellationToken));

        Assert.Contains("Secret 31 could not be read: the vault's response was not the JSON expected", _logger.Lines);
        Assert.Contains("Secret fields for secret 31 could not be read: the vault's response was not the JSON expected", _logger.Lines);
        Assert.DoesNotContain(_logger.Lines, line => line.Contains("token response", StringComparison.Ordinal));
        Assert.All(_logger.Lines, line => Assert.DoesNotContain(BodyMarker, line, StringComparison.Ordinal));
    }

    // ---- a secret ID comes from the setting's Platform key only -----------------------------------------------

    [Theory]
    [InlineData("DelineaSecretId", StoredKey.Secret)]
    [InlineData("GraphDelineaSecretId", StoredKey.GraphSecret)]
    [InlineData("DirectoryReadSecretId", StoredKey.DirectoryRead)]
    [InlineData("GraphDirectoryReadSecretId", StoredKey.GraphDirectoryRead)]
    public void TheResolver_ReadsThePlatformKeyOnly_AndNeverFallsBackToTheDeclaredKey(string key, string platformKey)
    {
        Assert.Equal(platformKey, ModuleCatalog.PlatformSecretIdKey(key));
        var resolver = ModuleConfig();
        Assert.Equal(platformKey, resolver.SecretIdKey(key));

        resolver.SaveModuleConfig("AnyModule", new Dictionary<string, string> { [key] = "31" });
        Assert.Null(resolver.GetSecretId("AnyModule", key)); // the declared key set, the Platform key empty: no ID

        resolver.SaveModuleConfig("AnyModule", new Dictionary<string, string> { [key] = "31", [platformKey] = "" });
        Assert.Null(resolver.GetSecretId("AnyModule", key));

        resolver.SaveModuleConfig("AnyModule", new Dictionary<string, string> { [key] = "31", [platformKey] = "7001" });
        Assert.Equal(7001, resolver.GetSecretId("AnyModule", key));

        resolver.SaveModuleConfig("AnyModule", new Dictionary<string, string> { [platformKey] = "7001" });
        Assert.Equal(7001, resolver.GetSecretId("AnyModule", key));

        resolver.SaveModuleConfig("AnyModule", new Dictionary<string, string> { [key] = "31", [platformKey] = "not-a-number" });
        Assert.Null(resolver.GetSecretId("AnyModule", key));
    }

    [Fact]
    public async Task AModuleWithOnlyItsOldId_IsNotConfigured_AndTheVaultIsNotAsked()
    {
        var settings = Settings();
        var moduleConfig = ModuleConfig();
        moduleConfig.SaveModuleConfig("GroupManagement", new Dictionary<string, string> { ["DelineaSecretId"] = "31" });
        moduleConfig.SaveModuleConfig("MfaReset", new Dictionary<string, string> { ["GraphDelineaSecretId"] = "31" });
        moduleConfig.SaveModuleConfig("Comms10k", new Dictionary<string, string> { ["DelineaSecretId"] = "31" });
        var vault = Vault(settings);
        var credentials = new ModuleCredentialService(moduleConfig, vault, NullLogger<ModuleCredentialService>.Instance);
        var graph = new GraphClientFactory(moduleConfig, vault, Http());

        Assert.Equal(ModuleCredentialFailure.SecretIdNotSet,
            (await credentials.LookupCredentialsAsync("GroupManagement", "a test", TestContext.Current.CancellationToken)).Failure);
        Assert.Equal(GraphClientFailure.SecretIdNotSet, (await graph.GetClientAsync("MfaReset")).Failure);
        Assert.False(graph.IsConfigured("MfaReset"));
        Assert.False(new Comms10kService(NullLogger<Comms10kService>.Instance, moduleConfig, credentials).IsConfigured);
        Assert.Empty(_net.Requests);
    }

    [Fact]
    public async Task AModuleWithItsPlatformId_ReadsThatSecret_NotTheOldOne()
    {
        var settings = Settings();
        var moduleConfig = ModuleConfig();
        moduleConfig.SaveModuleConfig("GroupManagement",
            new Dictionary<string, string> { ["DelineaSecretId"] = "31", [StoredKey.Secret] = "7001" });
        _net.SecretBody = V2SlugAccount;
        var credentials = new ModuleCredentialService(moduleConfig, Vault(settings), NullLogger<ModuleCredentialService>.Instance);

        var lookup = await credentials.LookupCredentialsAsync("GroupManagement", "a test", TestContext.Current.CancellationToken);

        Assert.Equal(ModuleCredentialFailure.None, lookup.Failure);
        Assert.StartsWith("GET https://vault.example.test/SecretServer/api/v2/secrets/7001\n", _net.Requests[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(_net.Requests, request => request.Contains("/secrets/31", StringComparison.Ordinal));
    }

    // The two shared directory-read credentials follow the same rule; the appsettings fallback is an old-vault ID.
    [Fact]
    public async Task TheDirectoryReadCredentials_ComeFromTheirPlatformCounterparts_AndTheFallbackIsNotUsed()
    {
        var settings = Settings(more: new() { ["Security:ProtectedPrincipalDirectoryReadSecretId"] = "77" });
        var moduleConfig = ModuleConfig();
        var service = new ProtectedPrincipalService(Environment(), settings, moduleConfig, TestConfigStore.CreateProtectedPrincipal(_temp.Path),
            Vault(settings), NullLogger<ProtectedPrincipalService>.Instance);
        moduleConfig.UpdateModuleValues(ProtectedPrincipalService.ProtectedPrincipalsModuleKey,
            new Dictionary<string, string> { ["DirectoryReadSecretId"] = "31", ["GraphDirectoryReadSecretId"] = "32" });
        var fetched = new List<int>();
        var sidSource = new GraphOnPremisesSidSource(moduleConfig, id =>
        {
            fetched.Add(id);
            return Task.FromResult<Dictionary<string, string>?>(null);
        }, () => new HttpClient(_net, disposeHandler: false), NullLogger<GraphOnPremisesSidSource>.Instance);

        Assert.Null(service.GetDirectoryReadSecretId());
        Assert.True(service.TryGetDirectoryReadSecret(out var shown));
        Assert.Equal(new DirectoryReadSecretSetting(""), shown);
        Assert.Equal(OnPremisesSidOutcome.NotAnswered, (await sidSource.ReadAsync(Guid.NewGuid().ToString())).Outcome);
        Assert.Empty(fetched);

        // What the admin page saves on this instance is the Platform counterpart; the old vault's IDs stay as they were.
        Assert.Equal(ModuleConfigSaveStatus.Saved, service.SaveDirectoryReadSecretId("", "7001").Status);
        Assert.Equal(ModuleConfigSaveStatus.Saved, service.SaveGraphDirectoryReadSecretId("", "7002").Status);
        Assert.Equal(7001, service.GetDirectoryReadSecretId());
        Assert.True(service.TryGetGraphDirectoryReadSecret(out var graphShown));
        Assert.Equal("7002", graphShown);
        await sidSource.ReadAsync(Guid.NewGuid().ToString());
        Assert.Equal([7002], fetched);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["DirectoryReadSecretId"] = "31",
                ["GraphDirectoryReadSecretId"] = "32",
                ["PlatformDirectoryReadSecretId"] = "7001",
                ["PlatformGraphDirectoryReadSecretId"] = "7002",
            },
            moduleConfig.GetModuleConfig(ProtectedPrincipalService.ProtectedPrincipalsModuleKey).OrderBy(p => p.Key).ToDictionary());
    }

    // ---- one box per secret, and no start-up key repair -------------------------------------------------

    // Every module has one field per secret its descriptor declares, keyed with the Platform key and carrying the
    // declared label, help and Required; no field is keyed with the declared key or labelled as a second box.
    [Fact]
    public void EverySecretIdField_IsOneBox_KeyedWithThePlatformKey_AndCarryingTheDeclaredLabel()
    {
        var shipped = new ModuleCatalog().GetAll().ToDictionary(m => m.Id);
        var declared = typeof(ModuleCatalog).GetMethod("RegisterAll", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var seen = 0;

        foreach (var module in (IEnumerable<ExchangeAdminWeb.Modules.AdminModuleDescriptor>)declared.Invoke(null, null)!)
        {
            var fields = shipped[module.Id].ConfigFields;
            Assert.Equal(module.ConfigFields.Count, fields.Count);
            Assert.DoesNotContain(fields, f => f.Key is "DelineaSecretId" or "GraphDelineaSecretId");
            Assert.DoesNotContain(fields, f => f.Label.Contains("(Delinea Platform)", StringComparison.Ordinal));

            for (var i = 0; i < module.ConfigFields.Count; i++)
            {
                var own = module.ConfigFields[i];
                if (own.Key is not ("DelineaSecretId" or "GraphDelineaSecretId"))
                {
                    Assert.Equal(own, fields[i]);
                    continue;
                }

                seen++;
                Assert.Equal(own with { Key = "Platform" + own.Key }, fields[i]);
                Assert.Single(fields, f => f.Key == "Platform" + own.Key);
            }
        }

        Assert.True(seen >= 20, $"only {seen} secret-ID fields were found in the catalog");
    }

    // Nothing renames or deletes a key at start-up: the remap and its repository method are gone, and the repository's
    // only DELETE is the whole-module test fixture.
    [Fact]
    public void NoSourceRemapsAKey_AndTheRepositoryHasOneDelete()
    {
        var root = Path.GetDirectoryName(AuditCategoryFilingTests.FindRepoFile("Program.cs"))!;
        foreach (var file in Directory.GetFiles(root, "*.*", SearchOption.AllDirectories)
                     .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
                         && !f.Contains("ExchangeAdminWeb.Tests", StringComparison.Ordinal)
                         && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                         && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            Assert.False(text.Contains("RemapKey(", StringComparison.Ordinal), $"{Path.GetFileName(file)} calls RemapKey");
            Assert.False(text.Contains("MigrateGraphSecretKeys", StringComparison.Ordinal), $"{Path.GetFileName(file)} names MigrateGraphSecretKeys");
        }

        var repository = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Services", "Storage", "ModuleConfigRepository.cs"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(repository, "DELETE FROM module_config"));
    }

    // ---- the stand-ins ------------------------------------------------------------------------------------

    /// <summary>Records each request whole - method, address, headers in name order, body - and answers from the fixture.</summary>
    private sealed class Recorder : HttpMessageHandler
    {
        private int _secretAttempts;

        public List<string> Requests { get; } = [];

        public int TokenRequests => Requests.Count(r => r.StartsWith("POST ", StringComparison.Ordinal));

        public string SecretBody { get; set; } = "{\"items\":[]}";

        public int ExpiresIn { get; set; } = 3600;

        /// <summary>What the token endpoint answers a successful request with, in place of a token.</summary>
        public string? TokenBody { get; set; }

        public Func<string, HttpStatusCode> TokenStatus { get; set; } = _ => HttpStatusCode.OK;

        /// <summary>What the token endpoint answers a refused request with, in place of the usual OAuth error.</summary>
        public string? TokenErrorBody { get; set; }

        /// <summary>When set, a token request fails with this exception instead of being answered.</summary>
        public Func<Exception>? TokenFailure { get; set; }

        public Func<int, HttpStatusCode> SecretStatus { get; set; } = _ => HttpStatusCode.OK;

        /// <summary>Run on each secret request before it is answered, so a test can place another read in between.</summary>
        public Func<Task>? BeforeSecretAnswer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post && BeforeSecretAnswer is { } before)
            {
                BeforeSecretAnswer = null;
                await before();
            }

            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var text = new StringBuilder().Append(request.Method).Append(' ').Append(request.RequestUri!.OriginalString).Append('\n');
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .Where(h => h.Key != "Content-Length")
                .OrderBy(h => h.Key, StringComparer.Ordinal);
            foreach (var header in headers)
                text.Append(header.Key).Append(": ").Append(string.Join(", ", header.Value)).Append('\n');
            text.Append('\n').Append(body);
            Requests.Add(text.ToString());

            if (request.Method == HttpMethod.Post)
            {
                if (TokenFailure is { } failure)
                    throw failure();

                var status = TokenStatus(body);
                return Answer(status, status == HttpStatusCode.OK
                    ? TokenBody ?? "{\"access_token\":\"" + Token + "\",\"expires_in\":" + ExpiresIn + "}"
                    : TokenErrorBody ?? "{\"error\":\"invalid_client\",\"error_description\":\"" + BodyMarker + "\"}");
            }

            var secretStatus = SecretStatus(++_secretAttempts);
            return Answer(secretStatus, secretStatus == HttpStatusCode.OK ? SecretBody : "{\"message\":\"" + BodyMarker + "\"}");
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    // A clock that moves only when told: its time and its timestamps advance together.
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero).UtcTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class ThrowingLogger : ILogger<DelineaService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("the fixture's log provider fails");
    }

    private sealed class CapturingLogger : ILogger<DelineaService>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }
}
