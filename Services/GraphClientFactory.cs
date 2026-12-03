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

    /// <summary>The module's configuration could not be read, so whether a Secret ID is set is not known.</summary>
    ConfigurationUnreadable,
}

/// <summary>What one read of a module's configuration says of its Graph Secret ID.</summary>
public enum GraphModuleConfiguration
{
    /// <summary>A Secret ID is set. Not a claim that the secret works.</summary>
    Configured,

    /// <summary>The configuration was read and holds no usable Secret ID.</summary>
    SecretIdNotSet,

    /// <summary>The configuration could not be read, so whether a Secret ID is set is not known.</summary>
    Unreadable,
}

/// <summary>A module's Graph client, or why there is none. There is never a client and a failure together.</summary>
/// <param name="SecretIdField">
/// PlatformCutover: the label of the secret-ID field the instance reads, as the refusal names it; null is the old vault's.
/// </param>
public readonly record struct GraphClientLookup(GraphTokenClient? Client, GraphClientFailure Failure, int SecretId, string? SecretIdField = null)
{
    /// <summary>What the administrator is told to check when the vault returns no secret for a configured Secret ID.</summary>
    public const string CheckTheSecretIdAndItsReader =
        "Verify this is the correct Secret ID and that the configured vault client can view it.";

    /// <summary>
    /// The client, or the refusal as an exception whose message tells the administrator which of the three went wrong.
    /// <paramref name="moduleName"/> is the module's display name, as the message names it.
    /// </summary>
    public GraphTokenClient ClientOrThrow(string moduleName) => Client ?? throw new InvalidOperationException(Failure switch
    {
        GraphClientFailure.SecretIdNotSet =>
            $"{moduleName} module is not configured. Set {SecretIdField ?? GraphClientFactory.SecretIdFieldLabelOnOldVault} in Module Config.",
        GraphClientFailure.SecretNotReturned =>
            $"Cannot retrieve {moduleName} Graph app secret {SecretId} from Secret Server. {CheckTheSecretIdAndItsReader}",
        GraphClientFailure.ConfigurationUnreadable =>
            $"{moduleName} module's configuration could not be read, so nothing was sent and nothing was changed. Try again.",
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

    /// <summary>The label Module Config gives a module's Graph secret-ID field.</summary>
    public const string SecretIdFieldLabelOnOldVault = "Graph App Delinea Secret ID";

    /// <summary>
    /// PlatformCutover: the label of the Graph secret-ID field this instance reads, for a page that says which to set: the
    /// label above, or its Platform counterpart's on the Delinea Platform.
    /// </summary>
    public string SecretIdFieldLabel => _moduleConfig?.SecretIdFieldName(SecretIdFieldLabelOnOldVault) ?? SecretIdFieldLabelOnOldVault;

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
    public bool IsConfigured(string moduleId) => _moduleConfig.GetSecretId(moduleId, SecretIdConfigKey) is not null;

    /// <summary>
    /// Configured, Secret ID not set, or unreadable, decided from ONE read of the module's configuration: two reads can
    /// disagree, and a failed first with a good second would say "not set" of a configured module.
    /// </summary>
    public GraphModuleConfiguration Configuration(string moduleId) =>
        !_moduleConfig.TryGetModuleConfig(moduleId, out var values)
            ? GraphModuleConfiguration.Unreadable
            : _moduleConfig.GetSecretId(values, SecretIdConfigKey) is null
                ? GraphModuleConfiguration.SecretIdNotSet
                : GraphModuleConfiguration.Configured;

    public async Task<GraphClientLookup> GetClientAsync(string moduleId)
    {
        // One read that says when it failed: a configuration that cannot be read is not one with no Secret ID set.
        if (!_moduleConfig.TryGetModuleConfig(moduleId, out var values))
            return new GraphClientLookup(null, GraphClientFailure.ConfigurationUnreadable, 0);
        if (_moduleConfig.GetSecretId(values, SecretIdConfigKey) is not { } secretId)
            return new GraphClientLookup(null, GraphClientFailure.SecretIdNotSet, 0, SecretIdFieldLabel);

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
}
