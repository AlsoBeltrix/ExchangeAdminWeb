namespace ExchangeAdminWeb.Services;

/// <summary>Why <see cref="GraphClientFactory.GetClientAsync"/> built no client.</summary>
public enum GraphClientFailure
{
    /// <summary>A client was built.</summary>
    None,

    /// <summary>The module has no usable GraphDelineaSecretId.</summary>
    SecretIdNotSet,

    /// <summary>A Secret ID is configured and Secret Server returned nothing for it.</summary>
    SecretNotReturned,

    /// <summary>The secret was read and is short of Tenant ID, Application ID or Client Secret.</summary>
    SecretIncomplete,
}

/// <summary>A module's Graph client, or why there is none. There is never a client and a failure together.</summary>
public readonly record struct GraphClientLookup(GraphTokenClient? Client, GraphClientFailure Failure, int SecretId)
{
    /// <summary>
    /// The client, or the refusal as an exception whose message tells the administrator which of the three went wrong.
    /// <paramref name="moduleName"/> is the module's display name, as the message names it.
    /// </summary>
    public GraphTokenClient ClientOrThrow(string moduleName) => Client ?? throw new InvalidOperationException(Failure switch
    {
        GraphClientFailure.SecretIdNotSet =>
            $"{moduleName} module is not configured. Set Graph App Delinea Secret ID in Module Config.",
        GraphClientFailure.SecretNotReturned =>
            $"Cannot retrieve {moduleName} Graph app secret {SecretId} from Secret Server. Verify this is the correct Secret ID and that the Delinea SDK client can view it.",
        _ => "Graph API credentials incomplete in Secret Server.",
    });
}

/// <summary>
/// Builds a module's Microsoft Graph client from that module's own Graph app secret. The caller names its module; the
/// secret is the one that module's GraphDelineaSecretId points at and no other, and nothing is kept between calls. A
/// missing, unreadable or incomplete secret yields no client: there is no fallback to any other credential.
/// </summary>
public sealed class GraphClientFactory
{
    private const string SecretIdConfigKey = "GraphDelineaSecretId";

    private readonly ModuleConfigService _moduleConfig;
    private readonly DelineaService _delineaService;
    private readonly IHttpClientFactory _httpClientFactory;

    public GraphClientFactory(ModuleConfigService moduleConfig, DelineaService delineaService, IHttpClientFactory httpClientFactory)
    {
        _moduleConfig = moduleConfig;
        _delineaService = delineaService;
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>True when the module has a Graph Secret ID configured. Not a claim that the secret works.</summary>
    public bool IsConfigured(string moduleId) => TryGetSecretId(moduleId, out _);

    public async Task<GraphClientLookup> GetClientAsync(string moduleId)
    {
        if (!TryGetSecretId(moduleId, out var secretId))
            return new GraphClientLookup(null, GraphClientFailure.SecretIdNotSet, 0);

        var fields = await _delineaService.GetSecretFieldsAsync(secretId);
        if (fields == null)
            return new GraphClientLookup(null, GraphClientFailure.SecretNotReturned, secretId);

        var tenantId = fields.GetValueOrDefault("Tenant ID") ?? "";
        var clientId = fields.GetValueOrDefault("Application ID") ?? "";
        var clientSecret = fields.GetValueOrDefault("Client Secret") ?? "";

        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
            return new GraphClientLookup(null, GraphClientFailure.SecretIncomplete, secretId);

        var client = new GraphTokenClient(tenantId, clientId, clientSecret, _httpClientFactory.CreateClient("MicrosoftGraph"));
        return new GraphClientLookup(client, GraphClientFailure.None, secretId);
    }

    private bool TryGetSecretId(string moduleId, out int secretId) =>
        int.TryParse(_moduleConfig.GetValue(moduleId, SecretIdConfigKey), out secretId) && secretId > 0;
}
