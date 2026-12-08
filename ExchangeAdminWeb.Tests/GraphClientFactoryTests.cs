using System.Net;
using System.Text;
using System.Text.Json;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The one place a module's Graph client is built from that module's own Graph app secret. Behaviour, not a source scan:
/// the real configuration store, the real Secret Server client and the real Graph client run over a stand-in network.
/// </summary>
public sealed class GraphClientFactoryTests : IDisposable
{
    private readonly GraphVaultHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task AConfiguredModule_GetsAClientBuiltFromItsOwnSecret()
    {
        _h.SetGraphSecretId("MfaReset", "42");
        _h.Network.Secrets[42] = GraphVaultHarness.GraphApp("tenant-of-42", "app-of-42");

        var lookup = await _h.Factory.GetClientAsync("MfaReset");

        Assert.Equal(GraphClientFailure.None, lookup.Failure);
        Assert.Equal(42, lookup.SecretId);
        Assert.True(_h.Factory.IsConfigured("MfaReset"));
        Assert.Equal([42], _h.Network.SecretsRead);

        // The client is the one that secret describes: its token is asked for in that tenant, as that application.
        var (document, status) = await lookup.Client!.GetWithStatusAsync("/organization", TestContext.Current.CancellationToken);
        document?.Dispose();
        Assert.Equal(HttpStatusCode.OK, status);
        var token = Assert.Single(_h.Network.GraphTokenRequests);
        Assert.Contains("/tenant-of-42/", token.Path, StringComparison.Ordinal);
        Assert.Contains("client_id=app-of-42", token.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-number")]
    [InlineData("0")]
    [InlineData("-3")]
    public async Task AModuleWithNoUsableSecretId_GetsNoClient_AndTheVaultIsNotAsked(string? stored)
    {
        _h.SetGraphSecretId("MfaReset", stored);

        var lookup = await _h.Factory.GetClientAsync("MfaReset");

        Assert.Null(lookup.Client);
        Assert.Equal(GraphClientFailure.SecretIdNotSet, lookup.Failure);
        Assert.False(_h.Factory.IsConfigured("MfaReset"));
        Assert.Empty(_h.Network.SecretsRead);
    }

    [Fact]
    public async Task ASecretTheVaultDoesNotReturn_GetsNoClient()
    {
        _h.SetGraphSecretId("MfaReset", "42"); // the vault holds no secret 42 and answers 404

        var lookup = await _h.Factory.GetClientAsync("MfaReset");

        Assert.Null(lookup.Client);
        Assert.Equal(GraphClientFailure.SecretNotReturned, lookup.Failure);
        Assert.Equal(42, lookup.SecretId);
        Assert.True(_h.Factory.IsConfigured("MfaReset")); // configured is not the same as working
    }

    [Theory]
    [InlineData("Tenant ID", false)]
    [InlineData("Application ID", false)]
    [InlineData("Client Secret", false)]
    [InlineData("Tenant ID", true)]
    [InlineData("Application ID", true)]
    [InlineData("Client Secret", true)]
    public async Task ASecretShortOfAField_GetsNoClient_NeverOneBuiltOverABlankCredential(string field, bool presentButEmpty)
    {
        _h.SetGraphSecretId("MfaReset", "42");
        var fields = GraphVaultHarness.GraphApp("tenant", "app");
        if (presentButEmpty)
            fields[field] = "";
        else
            fields.Remove(field);
        _h.Network.Secrets[42] = fields;

        var lookup = await _h.Factory.GetClientAsync("MfaReset");

        Assert.Null(lookup.Client);
        Assert.Equal(GraphClientFailure.SecretIncomplete, lookup.Failure);
        Assert.Empty(_h.Network.GraphTokenRequests);
    }

    [Fact]
    public async Task AModuleWithNoSecret_GetsNothing_HoweverAnotherModuleIsConfigured()
    {
        _h.SetGraphSecretId("NamedLocations", "42");
        _h.Network.Secrets[42] = GraphVaultHarness.GraphApp("tenant", "app");

        // Another module's working client was built a moment ago; it is not handed to this one.
        Assert.NotNull((await _h.Factory.GetClientAsync("NamedLocations")).Client);
        var lookup = await _h.Factory.GetClientAsync("MfaReset");

        Assert.Null(lookup.Client);
        Assert.Equal(GraphClientFailure.SecretIdNotSet, lookup.Failure);
        Assert.Equal([42], _h.Network.SecretsRead);
    }

    [Fact]
    public async Task EachModule_ReadsOnlyTheSecretItsOwnSettingNames()
    {
        _h.SetGraphSecretId("NamedLocations", "42");
        _h.SetGraphSecretId("MfaReset", "77");
        _h.Network.Secrets[42] = GraphVaultHarness.GraphApp("tenant-of-42", "app-of-42");
        _h.Network.Secrets[77] = GraphVaultHarness.GraphApp("tenant-of-77", "app-of-77");

        var lookup = await _h.Factory.GetClientAsync("MfaReset");

        Assert.Equal([77], _h.Network.SecretsRead);
        var (document, _) = await lookup.Client!.GetWithStatusAsync("/organization", TestContext.Current.CancellationToken);
        document?.Dispose();
        Assert.Contains("/tenant-of-77/", Assert.Single(_h.Network.GraphTokenRequests).Path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NothingIsKeptBetweenCalls_SoARotatedSecretIsReadAgain()
    {
        _h.SetGraphSecretId("MfaReset", "42");
        _h.Network.Secrets[42] = GraphVaultHarness.GraphApp("tenant", "app");

        var first = await _h.Factory.GetClientAsync("MfaReset");
        var second = await _h.Factory.GetClientAsync("MfaReset");

        Assert.Equal([42, 42], _h.Network.SecretsRead);
        Assert.NotSame(first.Client, second.Client);
    }

    [Fact]
    public async Task TheRefusal_SaysWhichOfTheThreeWentWrong_AndCarriesNothingFromTheSecret()
    {
        var notSet = await _h.Factory.GetClientAsync("NamedLocations");

        _h.SetGraphSecretId("NamedLocations", "42");
        var notReturned = await _h.Factory.GetClientAsync("NamedLocations");

        _h.Network.Secrets[42] = GraphVaultHarness.GraphApp("tenant", "app");
        _h.Network.Secrets[42].Remove("Tenant ID");
        var incomplete = await _h.Factory.GetClientAsync("NamedLocations");

        Assert.Equal(
            "Named Locations module is not configured. Set Graph App Delinea Secret ID in Module Config.",
            Assert.Throws<InvalidOperationException>(() => notSet.ClientOrThrow("Named Locations")).Message);
        Assert.Equal(
            "Cannot retrieve Named Locations Graph app secret 42 from Secret Server. Verify this is the correct Secret ID and that the configured vault client can view it.",
            Assert.Throws<InvalidOperationException>(() => notReturned.ClientOrThrow("Named Locations")).Message);
        var message = Assert.Throws<InvalidOperationException>(() => incomplete.ClientOrThrow("Named Locations")).Message;
        Assert.Equal("Graph API credentials incomplete in Secret Server.", message);
        Assert.DoesNotContain(GraphVaultHarness.ClientSecretValue, message, StringComparison.Ordinal);
    }
}

/// <summary>
/// The real module configuration, Secret Server client and Graph client factory over a stand-in network that plays
/// Secret Server and Microsoft Graph.
/// </summary>
internal sealed class GraphVaultHarness : IDisposable
{
    /// <summary>The Client Secret every stand-in Graph app secret carries; no message may repeat it.</summary>
    public const string ClientSecretValue = "client-secret-value";

    private readonly TempDir _temp = new();

    public GraphVaultHarness()
    {
        Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Delinea:SecretServerUrl"] = "https://vault.local",
            ["Audit:LogRoot"] = _temp.Path,
        }).Build();

        Environment = Substitute.For<IWebHostEnvironment>();
        Environment.ContentRootPath.Returns(_temp.Path);

        Http = Substitute.For<IHttpClientFactory>();
        Http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(Network, disposeHandler: false));

        ModuleConfig = new ModuleConfigService(new ModuleCatalog(), Environment,
            TestConfigStore.CreateModuleConfig(_temp.Path), Substitute.For<ILogger<ModuleConfigService>>());

        Log = new JsonlLogService(Config, Substitute.For<ILogger<JsonlLogService>>());
        Trace = new OperationTraceService(Config, Log);
        var extendedLog = new ExtendedLogService(Config, Environment,
            TestConfigStore.CreateAppSettings(_temp.Path), Substitute.For<ILogger<ExtendedLogService>>());

        // With no bootstrap credential the Secret Server client returns nothing for every secret before it sends a
        // request, and every refusal here would pass for the wrong reason.
        Delinea = new DelineaService(Http, TestVault.From(Config), Substitute.For<ILogger<DelineaService>>(),
            extendedLog, Trace, _ => ("api-user", "api-key"));

        Factory = new GraphClientFactory(ModuleConfig, Delinea, Http);
    }

    public string Root => _temp.Path;

    public IConfiguration Config { get; }

    public IWebHostEnvironment Environment { get; }

    public IHttpClientFactory Http { get; }

    public StandInNetwork Network { get; } = new();

    public ModuleConfigService ModuleConfig { get; }

    public JsonlLogService Log { get; }

    public OperationTraceService Trace { get; }

    public DelineaService Delinea { get; }

    public GraphClientFactory Factory { get; }

    /// <summary>Stores a module's Graph secret ID as given, under its Platform key; null stores the module with no such setting.</summary>
    public void SetGraphSecretId(string moduleId, string? stored)
    {
        var values = new Dictionary<string, string>();
        if (stored != null)
            values[StoredKey.GraphSecret] = stored;
        ModuleConfig.SaveModuleConfig(moduleId, values);
    }

    /// <summary>The fields of a complete Graph app secret.</summary>
    public static Dictionary<string, string> GraphApp(string tenantId, string applicationId) => new()
    {
        ["Tenant ID"] = tenantId,
        ["Application ID"] = applicationId,
        ["Client Secret"] = ClientSecretValue,
    };

    public void Dispose()
    {
        Network.Dispose();
        _temp.Dispose();
    }

    /// <summary>Secret Server and Microsoft Graph, routed by path. A secret it does not hold is a 404.</summary>
    internal sealed class StandInNetwork : HttpMessageHandler
    {
        public Dictionary<int, Dictionary<string, string>> Secrets { get; } = [];

        /// <summary>The Secret IDs read from the vault, in order.</summary>
        public List<int> SecretsRead { get; } = [];

        /// <summary>Each Graph token request: the path, which carries the tenant, and the form body.</summary>
        public List<(string Path, string Body)> GraphTokenRequests { get; } = [];

        /// <summary>Each request sent to Graph itself.</summary>
        public List<string> GraphRequests { get; } = [];

        /// <summary>A test's own answer to a Graph request; null, or a null answer, is the empty list every request gets.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage?>? Graph { get; set; }

        /// <summary>A test's own answer to a Graph token request; null, or a null answer, is the hour-long token every request gets.</summary>
        public Func<HttpResponseMessage?>? GraphToken { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (path.Contains("/oauth2/v2.0/token", StringComparison.Ordinal))
            {
                GraphTokenRequests.Add((path, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
                return GraphToken?.Invoke() ?? Json("""{"access_token":"graph-token","expires_in":3600}""");
            }

            if (path.EndsWith("/oauth2/token", StringComparison.Ordinal))
                return Json("""{"access_token":"vault-token","expires_in":3600}""");

            const string secrets = "/api/v2/secrets/";
            var at = path.IndexOf(secrets, StringComparison.Ordinal);
            if (at >= 0)
            {
                var id = int.Parse(path[(at + secrets.Length)..], System.Globalization.CultureInfo.InvariantCulture);
                SecretsRead.Add(id);
                if (!Secrets.TryGetValue(id, out var fields))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                var items = fields.Select(field => new { fieldName = field.Key, itemValue = field.Value });
                return Json(JsonSerializer.Serialize(new { items }));
            }

            GraphRequests.Add(path);
            return Graph?.Invoke(request) ?? Json("""{"value":[]}""");
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
