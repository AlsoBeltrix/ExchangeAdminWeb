using System.Collections.Concurrent;
using System.Management.Automation;
using System.Security;
using System.Text;
using System.Text.Json;
using Serilog.Events;

namespace ExchangeAdminWeb.Services;

public class DelineaService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<DelineaService> _logger;
    private readonly ExtendedLogService _extLog;
    private readonly OperationTraceService _operationTrace;
    private readonly string _secretServerUrl;
    private string _apiUsername = string.Empty;
    private string _apiKey = string.Empty;
    private string? _accessToken;
    private DateTime _tokenExpiry = DateTime.MinValue;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly Func<string, (string? username, string? password)> _readBootstrapCredentials;

    /// <summary>
    /// kd-88 (addition; the supervisor's call of 2026-10-30, to meet the owner's near-instant requirement - the owner may
    /// veto). How long a credential <see cref="GetCredentialsBySecretIdAsync"/> fetched is kept: five minutes
    /// from its retrieval (rev-a2: never slid on by a use, so a secret rotated under the same ID is fetched again at most five
    /// minutes later however busy the instance is). Each fetch from the store takes 2.7-4.1 s on the dev host (app-20261030.log 08:23), so one per
    /// operation (kd-88 item 2) still put seconds into every grant.
    /// </summary>
    internal static readonly TimeSpan DefaultCredentialWindow = TimeSpan.FromMinutes(5);

    /// <summary>kd-88. The window this instance keeps credentials for; zero keeps none. A test sets its own.</summary>
    internal TimeSpan CredentialWindow { get; init; } = DefaultCredentialWindow;

    /// <summary>kd-88. The clock the window is measured on; a test sets its own.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    // kd-88. The credentials kept, by Secret ID - in this process's memory only, the password as a SecureString, never
    // written to disk or to any log. A fetch inside the window - five minutes from the retrieval, not from the last use
    // (rev-a2) - is answered from here; a fetch that fails drops what was kept for its ID, and so does a caller's report that
    // the directory rejected it (<see cref="Invalidate"/>); another Secret ID - the configured one changed - is another entry, fetched on its
    // own, and the old one lapses unused.
    private readonly ConcurrentDictionary<int, KeptCredential> _kept = new();

    private sealed class KeptCredential(PSCredential credential, string domain, long retrieved)
    {
        public PSCredential Credential { get; } = credential;

        public string Domain { get; } = domain;

        /// <summary>rev-a2. When the store answered it: the window is measured from here, and a use does not move it.</summary>
        public long Retrieved { get; } = retrieved;
    }

    // The one constructor the container can use. It is handed the settings the instance started with and never sees the
    // configuration, so a settings file edited while the app runs cannot move it to another vault or another login.
    public DelineaService(IHttpClientFactory httpClientFactory, VaultSettings vault, ILogger<DelineaService> logger, ExtendedLogService extLog, OperationTraceService operationTrace)
        : this(httpClientFactory, vault, logger, extLog, operationTrace, CredentialManagerService.ReadCredential)
    {
    }

    // For tests that hold a configuration: the settings are read from it here, once, as start-up reads them.
    internal DelineaService(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<DelineaService> logger, ExtendedLogService extLog, OperationTraceService operationTrace)
        : this(httpClientFactory, VaultSettings.FromConfiguration(config), logger, extLog, operationTrace, CredentialManagerService.ReadCredential)
    {
    }

    internal DelineaService(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<DelineaService> logger,
        ExtendedLogService extLog, OperationTraceService operationTrace,
        Func<string, (string? username, string? password)> readBootstrapCredentials)
        : this(httpClientFactory, VaultSettings.FromConfiguration(config), logger, extLog, operationTrace, readBootstrapCredentials)
    {
    }

    internal DelineaService(IHttpClientFactory httpClientFactory, VaultSettings vault, ILogger<DelineaService> logger,
        ExtendedLogService extLog, OperationTraceService operationTrace,
        Func<string, (string? username, string? password)> readBootstrapCredentials)
    {
        _httpClient = httpClientFactory.CreateClient();
        _logger = logger;
        _extLog = extLog;
        _operationTrace = operationTrace;
        _readBootstrapCredentials = readBootstrapCredentials;
        _secretServerUrl = vault.SecretServerUrl ?? throw new InvalidOperationException("Delinea:SecretServerUrl not configured");

        // PlatformCutover: the login is the one the instance started with, and never changes or falls back.
        _platform = vault.UsesPlatform;
        _tokenUrl = vault.PlatformTokenUrl ?? $"{_secretServerUrl}/oauth2/token";
        _secretUrlPrefix = _platform ? $"{_secretServerUrl.TrimEnd('/')}/api/v2/secrets/" : $"{_secretServerUrl}/api/v1/secrets/";
        _secretCommand = _platform ? "GET /api/v2/secrets/{secretId}" : "GET /api/v1/secrets/{secretId}";
        _fieldNames = _platform ? SecretFieldNameComparer.Instance : StringComparer.OrdinalIgnoreCase;

        _credentialTarget = vault.CredentialTarget;
        LoadCredentials();
    }

    private readonly string _credentialTarget;

    /// <summary>Where this instance asks for its token and reads its secrets, and under which stored credential.</summary>
    internal (bool Platform, string TokenUrl, string SecretUrlPrefix, string CredentialTarget) Endpoints =>
        (_platform, _tokenUrl, _secretUrlPrefix, _credentialTarget);

    private readonly bool _platform; // PlatformCutover
    private readonly string _tokenUrl;
    private readonly string _secretUrlPrefix;
    private readonly string _secretCommand;
    private readonly IEqualityComparer<string> _fieldNames;

    // The request for one secret. PlatformCutover: the Secret Server request carries no Accept header.
    private HttpRequestMessage SecretRequest(int secretId, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{_secretUrlPrefix}{secretId}");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        if (_platform)
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    // The token request's form, from the stored bootstrap credential as it is now.
    private FormUrlEncodedContent TokenRequestBody()
    {
        if (_platform)
        {
            return new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials"),
                new KeyValuePair<string, string>("scope", "xpmheadless"),
                new KeyValuePair<string, string>("client_id", _apiUsername),
                new KeyValuePair<string, string>("client_secret", _apiKey)
            });
        }

        // PlatformCutover: the Secret Server login, with its sdk-client- prefix.
        var clientId = _apiUsername.StartsWith("sdk-client-", StringComparison.OrdinalIgnoreCase)
            ? _apiUsername
            : $"sdk-client-{_apiUsername}";
        return new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("grant_type", "client_credentials"),
            new KeyValuePair<string, string>("client_id", clientId),
            new KeyValuePair<string, string>("client_secret", _apiKey)
        });
    }

    // The name a secret's item is found by: its display name; on the Platform, where an item may carry none, its slug.
    private string? FieldNameOf(JsonElement item)
    {
        if (!_platform)
            return item.GetProperty("fieldName").GetString(); // PlatformCutover

        if (item.TryGetProperty("fieldName", out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()))
            return name.GetString();

        return item.TryGetProperty("slug", out var slug) && slug.ValueKind == JsonValueKind.String ? slug.GetString() : null;
    }

    /// <summary>
    /// Field names compared ignoring case, spaces, hyphens and underscores, so the name "Tenant ID" finds the slug
    /// "tenant-id".
    /// </summary>
    internal sealed class SecretFieldNameComparer : IEqualityComparer<string>
    {
        public static readonly SecretFieldNameComparer Instance = new();

        public bool Equals(string? x, string? y) =>
            string.Equals(Normalize(x), Normalize(y), StringComparison.Ordinal);

        public int GetHashCode(string obj) => Normalize(obj)!.GetHashCode(StringComparison.Ordinal);

        private static string? Normalize(string? name) =>
            name is null ? null : string.Concat(name.Where(c => c is not (' ' or '-' or '_'))).ToUpperInvariant();
    }

    private void LoadCredentials()
    {
        var (username, password) = _readBootstrapCredentials(_credentialTarget);

        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            _apiUsername = string.Empty;
            _apiKey = string.Empty;
        }
        else
        {
            _apiUsername = username;
            _apiKey = password;
        }
    }

    public async Task<Dictionary<string, string>?> GetSecretFieldsAsync(int secretId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(_apiUsername) || string.IsNullOrEmpty(_apiKey))
        {
            LoadCredentials();
            if (string.IsNullOrEmpty(_apiUsername) || string.IsNullOrEmpty(_apiKey))
            {
                _operationTrace.Step("VaultSecretFieldsRequested", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["reason"] = "Bootstrap credentials unavailable" });
                return null;
            }
        }

        try
        {
            _operationTrace.Step("VaultSecretFieldsRequested", backend: "Delinea", command: _secretCommand, details: new Dictionary<string, object?> { ["secretId"] = secretId });
            var token = await GetAccessTokenAsync(cancellationToken);

            // flake-1: acquiring a token is where this call can sit behind another caller, so
            // the request is not built until cancellation has been checked past that wait.
            cancellationToken.ThrowIfCancellationRequested();

            using var request = SecretRequest(secretId, token);
            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("Delinea returned {Status} for secret {SecretId} - forcing token refresh", response.StatusCode, secretId);
                InvalidateToken();
                token = await GetAccessTokenAsync(cancellationToken);

                using var retryRequest = SecretRequest(secretId, token);
                response = await _httpClient.SendAsync(retryRequest, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Failed to retrieve secret fields for secret {SecretId}: {StatusCode}", secretId, response.StatusCode);
                _extLog.Write(LogEventLevel.Error, "Delinea secret field request failed", "Delinea", () => $"SecretId={secretId}; Status={response.StatusCode}");
                _operationTrace.Step("VaultSecretFieldsRetrieved", "Failed", backend: "Delinea", command: _secretCommand, details: new Dictionary<string, object?> { ["secretId"] = secretId, ["status"] = response.StatusCode.ToString() });
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var secret = JsonDocument.Parse(content);

            var fields = new Dictionary<string, string>(_fieldNames);
            foreach (var item in secret.RootElement.GetProperty("items").EnumerateArray())
            {
                var fieldName = FieldNameOf(item);
                var itemValue = item.GetProperty("itemValue").GetString();

                if (fieldName != null && itemValue != null)
                    fields[fieldName] = itemValue;
            }
            _operationTrace.Step("VaultSecretFieldsRetrieved", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["fieldCount"] = fields.Count });
            return fields;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            // The parser's message can quote the response it could not read, so it is not logged.
            _logger.LogError("Secret fields for secret {SecretId} could not be read: the vault's response was not the JSON expected", secretId);
            _operationTrace.Step("VaultSecretFieldsRetrieved", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["reason"] = "Response not readable" });
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving secret fields from Delinea for secret {SecretId}", secretId);
            _operationTrace.Step("VaultSecretFieldsRetrieved", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId }, exception: ex);
            return null;
        }
    }

    public async Task<(string username, string password, string domain)?> GetCredentialsBySecretIdAsync(int secretId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // kd-88: inside the window, the credential kept from the last fetch - no request to the store.
        if (Kept(secretId) is { } kept)
            return kept;

        if (string.IsNullOrEmpty(_apiUsername) || string.IsNullOrEmpty(_apiKey))
        {
            LoadCredentials();
            if (string.IsNullOrEmpty(_apiUsername) || string.IsNullOrEmpty(_apiKey))
            {
                Forget(secretId);
                _logger.LogWarning("Delinea credentials not found in Credential Manager (target: {Target})", _credentialTarget);
                _extLog.Write(LogEventLevel.Error, "Delinea bootstrap credentials not found", "Delinea", () => $"Target={_credentialTarget}");
                _operationTrace.Step("VaultCredentialRequested", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["credentialTarget"] = _credentialTarget, ["reason"] = "Bootstrap credentials unavailable" });
                return null;
            }
            _logger.LogInformation("Delinea credentials loaded on retry from Credential Manager");
            _extLog.Write(LogEventLevel.Information, "Delinea bootstrap credentials loaded on retry", "Delinea", () => $"Target={_credentialTarget}; ClientCredentialLoaded=true");
        }

        try
        {
            _operationTrace.Step("VaultCredentialRequested", backend: "Delinea", command: _secretCommand, details: new Dictionary<string, object?> { ["secretId"] = secretId });
            var token = await GetAccessTokenAsync(cancellationToken);

            using var request = SecretRequest(secretId, token);
            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("Delinea returned {Status} for secret {SecretId} - forcing token refresh and retrying", response.StatusCode, secretId);
                InvalidateToken();
                token = await GetAccessTokenAsync(cancellationToken);

                using var retryRequest = SecretRequest(secretId, token);
                response = await _httpClient.SendAsync(retryRequest, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                Forget(secretId);
                _logger.LogError("Failed to retrieve secret {SecretId}: {StatusCode}", secretId, response.StatusCode);
                _extLog.Write(LogEventLevel.Error, "Delinea credential request failed", "Delinea", () => $"SecretId={secretId}; Status={response.StatusCode}");
                _operationTrace.Step("VaultCredentialRequested", "Failed", backend: "Delinea", command: _secretCommand, details: new Dictionary<string, object?> { ["secretId"] = secretId, ["status"] = response.StatusCode.ToString() });
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var secret = JsonDocument.Parse(content);

            var items = secret.RootElement.GetProperty("items");
            string? username = null;
            string? password = null;
            string? domain = null;

            foreach (var item in items.EnumerateArray())
            {
                var fieldName = FieldNameOf(item);
                var itemValue = item.GetProperty("itemValue").GetString();

                if (fieldName is null)
                    continue;

                if (_fieldNames.Equals(fieldName, "Username"))
                    username = itemValue;
                else if (_fieldNames.Equals(fieldName, "Password"))
                    password = itemValue;
                else if (_fieldNames.Equals(fieldName, "Domain"))
                    domain = itemValue;
            }

            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
            {
                Forget(secretId);
                _logger.LogError("Secret {SecretId} missing username or password fields", secretId);
                _extLog.Write(LogEventLevel.Error, "Delinea credential secret missing username or password", "Delinea", () => $"SecretId={secretId}");
                _operationTrace.Step("VaultCredentialParsed", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["reason"] = "Missing username or password" });
                return null;
            }

            if (string.IsNullOrEmpty(domain))
            {
                Forget(secretId);
                _logger.LogError("Secret {SecretId} missing Domain field - cannot construct credential", secretId);
                _extLog.Write(LogEventLevel.Error, "Delinea credential secret missing Domain field", "Delinea", () => $"SecretId={secretId}");
                _operationTrace.Step("VaultCredentialParsed", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["reason"] = "Missing domain" });
                return null;
            }

            _extLog.Write(LogEventLevel.Information, "Delinea credentials retrieved", "Delinea", () => $"SecretId={secretId}; CredentialFields=Username,Password,Domain");
            _operationTrace.Step("VaultCredentialRetrieved", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["credentialFields"] = "Username,Password,Domain" });
            Keep(secretId, username!, password!, domain);
            return (username!, password!, domain);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            // The parser's message can quote the response it could not read, so it is not logged.
            Forget(secretId);
            _logger.LogError("Secret {SecretId} could not be read: the vault's response was not the JSON expected", secretId);
            _extLog.Write(LogEventLevel.Error, "Delinea credential response not readable", "Delinea", () => $"SecretId={secretId}");
            _operationTrace.Step("VaultCredentialRetrieved", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["reason"] = "Response not readable" });
            return null;
        }
        catch (Exception ex)
        {
            Forget(secretId);
            _logger.LogError(ex, "Error retrieving credentials from Delinea Secret Server for secret {SecretId}", secretId);
            _extLog.Write(LogEventLevel.Error, "Exception retrieving Delinea credentials", "Delinea", () => $"SecretId={secretId}; ErrorType={ex.GetType().Name}");
            _operationTrace.Step("VaultCredentialRetrieved", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId }, exception: ex);
            return null;
        }
    }

    // kd-88. The credential kept for this Secret ID while its retrieval is inside the window (rev-a2: not slid on by this use);
    // otherwise nothing, and what had lapsed is dropped. The reuse is traced and logged by Secret ID alone, as the token's is.
    private (string username, string password, string domain)? Kept(int secretId)
    {
        if (!_kept.TryGetValue(secretId, out var entry))
            return null;

        var now = Clock.GetTimestamp();
        if (Clock.GetElapsedTime(entry.Retrieved, now) >= CredentialWindow)
        {
            _kept.TryRemove(new KeyValuePair<int, KeptCredential>(secretId, entry));
            return null;
        }

        _extLog.Write(LogEventLevel.Debug, "Using kept Delinea credential", "Delinea", () => $"SecretId={secretId}");
        _operationTrace.Step("VaultCredentialReused", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId });
        return (entry.Credential.UserName, entry.Credential.GetNetworkCredential().Password, entry.Domain);
    }

    // kd-88. Keeps what the store answered for the window - the password as a read-only SecureString - unless the window
    // is zero.
    private void Keep(int secretId, string username, string password, string domain)
    {
        if (CredentialWindow <= TimeSpan.Zero)
            return;

        var secure = new SecureString();
        foreach (var character in password)
            secure.AppendChar(character);
        secure.MakeReadOnly();
        _kept[secretId] = new KeptCredential(new PSCredential(username, secure), domain, Clock.GetTimestamp());
    }

    // kd-88. A fetch that failed: nothing is kept for its Secret ID, so the next asks the store again.
    private void Forget(int secretId) => _kept.TryRemove(secretId, out _);

    /// <summary>
    /// rev-a2. A caller's report that the directory rejected the credential kept for <paramref name="secretId"/> - the secret
    /// rotated under the same ID inside the window: what was kept is dropped, so the caller's next fetch asks the store.
    /// </summary>
    internal void Invalidate(int secretId)
    {
        if (_kept.TryRemove(secretId, out _))
        {
            _extLog.Write(LogEventLevel.Information, "Kept Delinea credential dropped: the directory rejected it", "Delinea", () => $"SecretId={secretId}");
            _operationTrace.Step("VaultCredentialInvalidated", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId });
        }
    }

    private static string GetOAuthErrorCode(string errorBody)
    {
        if (string.IsNullOrWhiteSpace(errorBody))
            return "none";

        try
        {
            using var document = JsonDocument.Parse(errorBody);
            if (document.RootElement.TryGetProperty("error", out var error))
                return error.GetString() ?? "unknown";
        }
        catch (JsonException)
        {
        }

        return "unavailable";
    }

    /// <summary>What a read fails with when the token address answered with something that is not a token.</summary>
    internal const string TokenResponseNotReadable =
        "The vault's token response was not the JSON expected, so no token was taken. Check the token address in this instance's Delinea settings.";

    // The token and its lifetime out of a token response. One that is not the JSON expected - a wrong token address
    // answering with a page, a response with no token in it - fails here with its own plain message, so it is not
    // reported as a secret that could not be read. The parser's message can quote the response, so it is neither logged
    // nor kept as an inner exception.
    private (string Token, int ExpiresIn) ReadTokenResponse(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var token = document.RootElement.GetProperty("access_token").GetString();
            var expiresIn = document.RootElement.GetProperty("expires_in").GetInt32();
            if (!string.IsNullOrEmpty(token))
                return (token, expiresIn);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
        }

        _logger.LogError("Delinea token response could not be read: it was not the JSON expected | CredentialTarget: {Target}", _credentialTarget);
        _extLog.Write(LogEventLevel.Error, "Delinea token response not readable", "Delinea", () => $"Target={_credentialTarget}");
        _operationTrace.Step("VaultTokenRequested", "Failed", backend: "Delinea", command: "oauth2/token", details: new Dictionary<string, object?> { ["credentialTarget"] = _credentialTarget, ["reason"] = "Token response not readable" });
        throw new InvalidOperationException(TokenResponseNotReadable);
    }

    private void InvalidateToken()
    {
        _accessToken = null;
        _tokenExpiry = DateTime.MinValue;
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            // flake-1, the third place this shape appears. SemaphoreSlim.WaitAsync does not
            // guarantee cancellation wins when the slot frees at the same moment cancellation
            // is requested, so a cancelled caller can arrive holding the lock, take the token
            // the previous caller just cached and go on to issue its request. Checked inside
            // the try so the lock is still released.
            cancellationToken.ThrowIfCancellationRequested();

            if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _tokenExpiry.AddMinutes(-5))
            {
                _extLog.Write(LogEventLevel.Debug, "Using cached Delinea access token", "Delinea", () => $"Target={_credentialTarget}; ExpiresUtc={_tokenExpiry:o}");
                _operationTrace.Step("VaultTokenReused", backend: "Delinea", command: "oauth2/token", details: new Dictionary<string, object?> { ["credentialTarget"] = _credentialTarget });
                return _accessToken;
            }

            _extLog.Write(LogEventLevel.Debug, "Authenticating to Delinea Secret Server", "Delinea", () => $"Target={_credentialTarget}");
            _operationTrace.Step("VaultTokenRequested", backend: "Delinea", command: "oauth2/token", details: new Dictionary<string, object?> { ["credentialTarget"] = _credentialTarget });

            var authBody = TokenRequestBody();

            var authResponse = await _httpClient.PostAsync(_tokenUrl, authBody, cancellationToken);

            if (!authResponse.IsSuccessStatusCode)
            {
                var errorBody = await authResponse.Content.ReadAsStringAsync(cancellationToken);
                var oauthError = GetOAuthErrorCode(errorBody);
                _logger.LogWarning("Delinea auth failed: {Status} | OAuthError: {OAuthError} - reloading credentials and retrying",
                    authResponse.StatusCode, oauthError);

                LoadCredentials();
                if (!string.IsNullOrEmpty(_apiUsername) && !string.IsNullOrEmpty(_apiKey))
                {
                    var retryAuthBody = TokenRequestBody();
                    var retryResponse = await _httpClient.PostAsync(_tokenUrl, retryAuthBody, cancellationToken);
                    if (retryResponse.IsSuccessStatusCode)
                    {
                        var retryContent = await retryResponse.Content.ReadAsStringAsync(cancellationToken);
                        var (retryToken, retryExpiresIn) = ReadTokenResponse(retryContent);
                        _accessToken = retryToken;
                        _tokenExpiry = DateTime.UtcNow.AddSeconds(retryExpiresIn);
                        _logger.LogInformation("Delinea authentication succeeded after credential reload");
                        _operationTrace.Step("VaultTokenAcquired", backend: "Delinea", command: "oauth2/token (retry)", details: new Dictionary<string, object?> { ["credentialTarget"] = _credentialTarget });
                        return _accessToken;
                    }
                }

                _logger.LogError("Delinea auth failed after retry: {Status} | CredentialTarget: {Target} | OAuthError: {OAuthError}",
                    authResponse.StatusCode, _credentialTarget, oauthError);
                _extLog.Write(LogEventLevel.Error, "Delinea authentication failed", "Delinea", () => $"Target={_credentialTarget}; Status={authResponse.StatusCode}; OAuthError={oauthError}");
                _operationTrace.Step("VaultTokenRequested", "Failed", backend: "Delinea", command: "oauth2/token", details: new Dictionary<string, object?> { ["credentialTarget"] = _credentialTarget, ["status"] = authResponse.StatusCode.ToString(), ["oauthError"] = oauthError });
                throw new InvalidOperationException($"Failed to authenticate to Delinea Secret Server: {authResponse.StatusCode}");
            }

            var tokenContent = await authResponse.Content.ReadAsStringAsync(cancellationToken);
            var (token, expiresIn) = ReadTokenResponse(tokenContent);

            _accessToken = token;
            _tokenExpiry = DateTime.UtcNow.AddSeconds(expiresIn);

            _logger.LogInformation("Successfully authenticated to Delinea Secret Server");
            _extLog.Write(LogEventLevel.Information, "Authenticated to Delinea Secret Server", "Delinea", () => $"Target={_credentialTarget}; ExpiresUtc={_tokenExpiry:o}");
            _operationTrace.Step("VaultTokenAcquired", backend: "Delinea", command: "oauth2/token", details: new Dictionary<string, object?> { ["credentialTarget"] = _credentialTarget, ["expiresUtc"] = _tokenExpiry.ToString("O") });
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }
}
