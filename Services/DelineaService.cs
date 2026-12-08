using System.Collections.Concurrent;
using System.Management.Automation;
using System.Security;
using System.Text.Json;
using Serilog.Events;

namespace ExchangeAdminWeb.Services;

/// <summary>Why the last secret read that finished failed, or that it worked.</summary>
public enum VaultReadOutcome
{
    /// <summary>The vault returned the secret, and it holds every field the read needs.</summary>
    Worked,

    /// <summary>
    /// No stored login could be read under the credential name for this instance's account: none is stored there, or the
    /// credential store could not be read.
    /// </summary>
    NoStoredLogin,

    /// <summary>
    /// The login to the Platform did not succeed: the token address could not be reached or did not answer in time, it
    /// answered with a status other than success, or its answer was not a token.
    /// </summary>
    LoginFailed,

    /// <summary>The vault did not return the secret: it refused or failed the request, or its answer was not a secret.</summary>
    SecretNotReturned,

    /// <summary>The vault returned the secret, but it lacks a field this application needs.</summary>
    SecretIncomplete,
}

/// <summary>
/// The last secret read that finished, made with one vault connection: when, how it ended, and the credential name it
/// used. A read its caller cancels records nothing. It never holds a secret or a token.
/// </summary>
public sealed record VaultLastRead(DateTimeOffset At, VaultReadOutcome Outcome, string CredentialTarget);

/// <summary>
/// The Delinea Platform client. The connection - token address, vault address, stored credential name - is asked for at
/// the start of every secret read, before anything kept is used and before the Windows credential store is read; a
/// connection that is missing, invalid or unreadable is a refused read (null), never an exception. The constructors read
/// nothing.
/// </summary>
public class DelineaService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<DelineaService> _logger;
    private readonly ExtendedLogService _extLog;
    private readonly OperationTraceService _operationTrace;
    private readonly Func<VaultConnectionRead> _readConnection;
    private readonly Func<string, (string? username, string? password)> _readStoredLogin;

    // Everything that belongs to the connection: the stored login, the token and the kept credentials. Opened at the first
    // read the connection allows, and tied to that connection.
    private Session? _session;

    /// <summary>
    /// How long a credential <see cref="GetCredentialsBySecretIdAsync"/> fetched is kept: five minutes from its retrieval,
    /// never slid on by a use, so a secret rotated under the same ID is fetched again at most five minutes later.
    /// </summary>
    internal static readonly TimeSpan DefaultCredentialWindow = TimeSpan.FromMinutes(5);

    /// <summary>The window this instance keeps credentials for; zero keeps none. A test sets its own.</summary>
    internal TimeSpan CredentialWindow { get; init; } = DefaultCredentialWindow;

    /// <summary>The clock the window and the last-read record are measured on; a test sets its own.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public DelineaService(IHttpClientFactory httpClientFactory, VaultConnectionSettings settings, ILogger<DelineaService> logger,
        ExtendedLogService extLog, OperationTraceService operationTrace)
        : this(httpClientFactory, settings.Read, logger, extLog, operationTrace, CredentialManagerService.ReadCredential)
    {
    }

    /// <summary>
    /// For tests: the connection reader and the stored-login reader are handed in. With no stored-login reader, nothing is
    /// stored under any name.
    /// </summary>
    internal DelineaService(IHttpClientFactory httpClientFactory, Func<VaultConnectionRead> readConnection, ILogger<DelineaService> logger,
        ExtendedLogService extLog, OperationTraceService operationTrace,
        Func<string, (string? username, string? password)>? readStoredLogin = null)
    {
        _httpClient = httpClientFactory.CreateClient();
        _logger = logger;
        _extLog = extLog;
        _operationTrace = operationTrace;
        _readConnection = readConnection;
        _readStoredLogin = readStoredLogin ?? (_ => (null, null));
    }

    private sealed class Session(VaultConnection connection)
    {
        public VaultConnection Connection { get; } = connection;

        public string SecretUrlPrefix { get; } = connection.VaultUrl.TrimEnd('/') + "/api/v2/secrets/";

        public string ClientId { get; set; } = string.Empty;

        public string ClientSecret { get; set; } = string.Empty;

        // The token and its expiry: written together, only by HoldToken, and only while TokenLock is held.
        public string? AccessToken { get; private set; }

        public DateTime TokenExpiry { get; private set; } = DateTime.MinValue;

        public SemaphoreSlim TokenLock { get; } = new(1, 1);

        public void HoldToken(string? token, DateTime expiry)
        {
            AccessToken = token;
            TokenExpiry = expiry;
        }

        // Fresh while it expires more than five minutes from now. An expiry that is not in the future, however far in
        // the past, is simply not fresh: the subtraction cannot overflow.
        public bool HasFreshToken(DateTime now) =>
            !string.IsNullOrEmpty(AccessToken) && TokenExpiry - now > TimeSpan.FromMinutes(5);

        // The credentials kept, by Secret ID - in this process's memory only, the password as a SecureString, never
        // written to disk or to any log.
        public ConcurrentDictionary<int, KeptCredential> Kept { get; } = new();

        private VaultLastRead? _lastRead;

        public VaultLastRead? LastRead
        {
            get => Volatile.Read(ref _lastRead);
            set => Volatile.Write(ref _lastRead, value);
        }

        public bool HasStoredLogin => !string.IsNullOrEmpty(ClientId) && !string.IsNullOrEmpty(ClientSecret);
    }

    private sealed class KeptCredential(PSCredential credential, string domain, long retrieved)
    {
        public PSCredential Credential { get; } = credential;

        public string Domain { get; } = domain;

        /// <summary>When the vault answered it: the window is measured from here, and a use does not move it.</summary>
        public long Retrieved { get; } = retrieved;
    }

    // Thrown when the login to the Platform did not succeed, whatever stopped it. It tells the last-read record that reason
    // apart from a secret the vault did not return.
    private sealed class LoginFailedException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

    private const string SecretCommand = "GET /api/v2/secrets/{secretId}";

    /// <summary>
    /// The session for the vault connection, or null - with the refusal logged - when the connection cannot be used. The
    /// connection is asked for at every read, before anything kept is used and before the credential store is read. One
    /// session serves the process: a connection that differs from the one the session was opened with is refused, never
    /// switched to.
    /// </summary>
    private Session? CurrentSession(int secretId, string traceStep)
    {
        var read = ReadConnection();
        string refusal;
        if (read.Connection is { } connection)
        {
            var session = Volatile.Read(ref _session) ?? Interlocked.CompareExchange(ref _session, new Session(connection), null) ?? _session!;
            if (session.Connection == connection)
                return session;

            refusal = ConnectionChanged;
        }
        else
        {
            refusal = read.Refusal!;
        }

        ReportSafely(() =>
        {
            _logger.LogError("No secret was read for secret {SecretId}: {Refusal}", secretId, refusal);
            _extLog.Write(LogEventLevel.Error, "Vault connection refused", "Delinea", () => $"SecretId={secretId}; Reason={refusal}");
            _operationTrace.Step(traceStep, "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["reason"] = refusal });
        });
        return null;
    }

    // A refused read is null whatever its report does: a log provider that throws does not turn it into an exception.
    private static void ReportSafely(Action report)
    {
        try
        {
            report();
        }
        catch (Exception)
        {
            // Nowhere left to say so.
        }
    }

    /// <summary>What a read is refused with when the connection is not the one this process opened its session with.</summary>
    internal const string ConnectionChanged =
        "The vault connection is not the one this process started reading secrets with, so no secret is read. Restart the application.";

    private VaultConnectionRead ReadConnection()
    {
        try
        {
            return _readConnection();
        }
        catch (Exception ex)
        {
            ReportSafely(() => _logger.LogError(ex, "The vault connection could not be read"));
            return VaultConnectionRead.Refused(VaultConnectionSettings.FileUnreadable);
        }
    }

    /// <summary>
    /// The last secret read that finished; null when none has yet. It is taken from memory only: it never reads the
    /// connection, the stored login or the vault.
    /// </summary>
    public VaultLastRead? LastRead() => Volatile.Read(ref _session)?.LastRead;

    private void Record(Session session, VaultReadOutcome outcome) =>
        session.LastRead = new VaultLastRead(Clock.GetUtcNow(), outcome, session.Connection.CredentialTarget);

    private static VaultReadOutcome FailureOf(Exception ex) =>
        ex is LoginFailedException ? VaultReadOutcome.LoginFailed : VaultReadOutcome.SecretNotReturned;

    // The request for one secret.
    private static HttpRequestMessage SecretRequest(Session session, int secretId, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{session.SecretUrlPrefix}{secretId}");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    // The token request's form, from the stored login as it is now. The client ID is sent exactly as stored.
    private static FormUrlEncodedContent TokenRequestBody(Session session) =>
        new(new[]
        {
            new KeyValuePair<string, string>("grant_type", "client_credentials"),
            new KeyValuePair<string, string>("scope", "xpmheadless"),
            new KeyValuePair<string, string>("client_id", session.ClientId),
            new KeyValuePair<string, string>("client_secret", session.ClientSecret),
        });

    // The name a secret's item is found by: its display name, or, where an item carries none, its slug.
    private static string? FieldNameOf(JsonElement item)
    {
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

    private void LoadStoredLogin(Session session)
    {
        var (username, password) = _readStoredLogin(session.Connection.CredentialTarget);

        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            session.ClientId = string.Empty;
            session.ClientSecret = string.Empty;
        }
        else
        {
            session.ClientId = username;
            session.ClientSecret = password;
        }
    }

    // The stored login for the session, read from the credential store at first need; false, logged, when none is stored.
    private bool EnsureStoredLogin(Session session, int secretId, string traceStep)
    {
        if (session.HasStoredLogin)
            return true;

        var target = session.Connection.CredentialTarget;
        LoadStoredLogin(session);
        if (!session.HasStoredLogin)
        {
            ReportSafely(() =>
            {
                _logger.LogWarning("Delinea credentials not found in Credential Manager (target: {Target})", target);
                _extLog.Write(LogEventLevel.Error, "Delinea bootstrap credentials not found", "Delinea", () => $"Target={target}");
                _operationTrace.Step(traceStep, "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["credentialTarget"] = target, ["reason"] = "Bootstrap credentials unavailable" });
            });
            Record(session, VaultReadOutcome.NoStoredLogin);
            return false;
        }

        ReportSafely(() => _extLog.Write(LogEventLevel.Information, "Delinea bootstrap credentials loaded", "Delinea", () => $"Target={target}; ClientCredentialLoaded=true"));
        return true;
    }

    public async Task<Dictionary<string, string>?> GetSecretFieldsAsync(int secretId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CurrentSession(secretId, "VaultSecretFieldsRequested") is not { } session)
            return null;

        if (!EnsureStoredLogin(session, secretId, "VaultSecretFieldsRequested"))
            return null;

        try
        {
            _operationTrace.Step("VaultSecretFieldsRequested", backend: "Delinea", command: SecretCommand, details: new Dictionary<string, object?> { ["secretId"] = secretId });
            var token = await GetAccessTokenAsync(session, cancellationToken);

            // Acquiring a token is where this call can sit behind another caller, so the request is not built until
            // cancellation has been checked past that wait.
            cancellationToken.ThrowIfCancellationRequested();

            using var request = SecretRequest(session, secretId, token);
            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("Delinea returned {Status} for secret {SecretId} - forcing token refresh", response.StatusCode, secretId);
                token = await GetAccessTokenAsync(session, cancellationToken, refusedToken: token);

                using var retryRequest = SecretRequest(session, secretId, token);
                response = await _httpClient.SendAsync(retryRequest, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Failed to retrieve secret fields for secret {SecretId}: {StatusCode}", secretId, response.StatusCode);
                _extLog.Write(LogEventLevel.Error, "Delinea secret field request failed", "Delinea", () => $"SecretId={secretId}; Status={response.StatusCode}");
                _operationTrace.Step("VaultSecretFieldsRetrieved", "Failed", backend: "Delinea", command: SecretCommand, details: new Dictionary<string, object?> { ["secretId"] = secretId, ["status"] = response.StatusCode.ToString() });
                Record(session, VaultReadOutcome.SecretNotReturned);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var secret = JsonDocument.Parse(content);

            var fields = new Dictionary<string, string>(SecretFieldNameComparer.Instance);
            foreach (var item in secret.RootElement.GetProperty("items").EnumerateArray())
            {
                var fieldName = FieldNameOf(item);
                var itemValue = item.GetProperty("itemValue").GetString();

                if (fieldName != null && itemValue != null)
                    fields[fieldName] = itemValue;
            }
            _operationTrace.Step("VaultSecretFieldsRetrieved", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["fieldCount"] = fields.Count });
            Record(session, VaultReadOutcome.Worked);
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
            Record(session, VaultReadOutcome.SecretNotReturned);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving secret fields from Delinea for secret {SecretId}", secretId);
            _operationTrace.Step("VaultSecretFieldsRetrieved", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId }, exception: ex);
            Record(session, FailureOf(ex));
            return null;
        }
    }

    public async Task<(string username, string password, string domain)?> GetCredentialsBySecretIdAsync(int secretId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CurrentSession(secretId, "VaultCredentialRequested") is not { } session)
            return null;

        // Inside the window, the credential kept from the last fetch under this connection - no request to the vault.
        if (Kept(session, secretId) is { } kept)
            return kept;

        if (!EnsureStoredLogin(session, secretId, "VaultCredentialRequested"))
        {
            Forget(session, secretId);
            return null;
        }

        try
        {
            _operationTrace.Step("VaultCredentialRequested", backend: "Delinea", command: SecretCommand, details: new Dictionary<string, object?> { ["secretId"] = secretId });
            var token = await GetAccessTokenAsync(session, cancellationToken);

            using var request = SecretRequest(session, secretId, token);
            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("Delinea returned {Status} for secret {SecretId} - forcing token refresh and retrying", response.StatusCode, secretId);
                token = await GetAccessTokenAsync(session, cancellationToken, refusedToken: token);

                using var retryRequest = SecretRequest(session, secretId, token);
                response = await _httpClient.SendAsync(retryRequest, cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                Forget(session, secretId);
                _logger.LogError("Failed to retrieve secret {SecretId}: {StatusCode}", secretId, response.StatusCode);
                _extLog.Write(LogEventLevel.Error, "Delinea credential request failed", "Delinea", () => $"SecretId={secretId}; Status={response.StatusCode}");
                _operationTrace.Step("VaultCredentialRequested", "Failed", backend: "Delinea", command: SecretCommand, details: new Dictionary<string, object?> { ["secretId"] = secretId, ["status"] = response.StatusCode.ToString() });
                Record(session, VaultReadOutcome.SecretNotReturned);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var secret = JsonDocument.Parse(content);

            var items = secret.RootElement.GetProperty("items");
            string? username = null;
            string? password = null;
            string? domain = null;
            var names = SecretFieldNameComparer.Instance;

            foreach (var item in items.EnumerateArray())
            {
                var fieldName = FieldNameOf(item);
                var itemValue = item.GetProperty("itemValue").GetString();

                if (fieldName is null)
                    continue;

                if (names.Equals(fieldName, "Username"))
                    username = itemValue;
                else if (names.Equals(fieldName, "Password"))
                    password = itemValue;
                else if (names.Equals(fieldName, "Domain"))
                    domain = itemValue;
            }

            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
            {
                Forget(session, secretId);
                _logger.LogError("Secret {SecretId} missing username or password fields", secretId);
                _extLog.Write(LogEventLevel.Error, "Delinea credential secret missing username or password", "Delinea", () => $"SecretId={secretId}");
                _operationTrace.Step("VaultCredentialParsed", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["reason"] = "Missing username or password" });
                Record(session, VaultReadOutcome.SecretIncomplete);
                return null;
            }

            if (string.IsNullOrEmpty(domain))
            {
                Forget(session, secretId);
                _logger.LogError("Secret {SecretId} missing Domain field - cannot construct credential", secretId);
                _extLog.Write(LogEventLevel.Error, "Delinea credential secret missing Domain field", "Delinea", () => $"SecretId={secretId}");
                _operationTrace.Step("VaultCredentialParsed", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["reason"] = "Missing domain" });
                Record(session, VaultReadOutcome.SecretIncomplete);
                return null;
            }

            _extLog.Write(LogEventLevel.Information, "Delinea credentials retrieved", "Delinea", () => $"SecretId={secretId}; CredentialFields=Username,Password,Domain");
            _operationTrace.Step("VaultCredentialRetrieved", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["credentialFields"] = "Username,Password,Domain" });
            Keep(session, secretId, username!, password!, domain);
            Record(session, VaultReadOutcome.Worked);
            return (username!, password!, domain);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            // The parser's message can quote the response it could not read, so it is not logged.
            Forget(session, secretId);
            _logger.LogError("Secret {SecretId} could not be read: the vault's response was not the JSON expected", secretId);
            _extLog.Write(LogEventLevel.Error, "Delinea credential response not readable", "Delinea", () => $"SecretId={secretId}");
            _operationTrace.Step("VaultCredentialRetrieved", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId, ["reason"] = "Response not readable" });
            Record(session, VaultReadOutcome.SecretNotReturned);
            return null;
        }
        catch (Exception ex)
        {
            Forget(session, secretId);
            _logger.LogError(ex, "Error retrieving credentials from Delinea Secret Server for secret {SecretId}", secretId);
            _extLog.Write(LogEventLevel.Error, "Exception retrieving Delinea credentials", "Delinea", () => $"SecretId={secretId}; ErrorType={ex.GetType().Name}");
            _operationTrace.Step("VaultCredentialRetrieved", "Failed", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId }, exception: ex);
            Record(session, FailureOf(ex));
            return null;
        }
    }

    // The credential kept for this Secret ID under this session while its retrieval is inside the window; otherwise
    // nothing, and what had lapsed is dropped. The reuse is traced and logged by Secret ID alone, as the token's is.
    private (string username, string password, string domain)? Kept(Session session, int secretId)
    {
        if (!session.Kept.TryGetValue(secretId, out var entry))
            return null;

        var now = Clock.GetTimestamp();
        if (Clock.GetElapsedTime(entry.Retrieved, now) >= CredentialWindow)
        {
            session.Kept.TryRemove(new KeyValuePair<int, KeptCredential>(secretId, entry));
            return null;
        }

        _extLog.Write(LogEventLevel.Debug, "Using kept Delinea credential", "Delinea", () => $"SecretId={secretId}");
        _operationTrace.Step("VaultCredentialReused", backend: "Delinea", details: new Dictionary<string, object?> { ["secretId"] = secretId });
        return (entry.Credential.UserName, entry.Credential.GetNetworkCredential().Password, entry.Domain);
    }

    // Keeps what the vault answered for the window - the password as a read-only SecureString - unless the window is zero.
    private void Keep(Session session, int secretId, string username, string password, string domain)
    {
        if (CredentialWindow <= TimeSpan.Zero)
            return;

        var secure = new SecureString();
        foreach (var character in password)
            secure.AppendChar(character);
        secure.MakeReadOnly();
        session.Kept[secretId] = new KeptCredential(new PSCredential(username, secure), domain, Clock.GetTimestamp());
    }

    // A fetch that failed: nothing is kept for its Secret ID, so the next asks the vault again.
    private static void Forget(Session session, int secretId) => session.Kept.TryRemove(secretId, out _);

    /// <summary>
    /// A caller's report that the directory rejected the credential kept for <paramref name="secretId"/> - the secret
    /// rotated under the same ID inside the window: what the current session kept is dropped, so the caller's next fetch
    /// asks the vault.
    /// </summary>
    internal void Invalidate(int secretId)
    {
        if (Volatile.Read(ref _session) is { } session && session.Kept.TryRemove(secretId, out _))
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
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error))
                return error.ValueKind == JsonValueKind.String ? error.GetString() ?? "unknown" : "not text";
        }
        catch (JsonException)
        {
        }

        return "unavailable";
    }

    /// <summary>What a read fails with when the token address answered with something that is not a token.</summary>
    internal const string TokenResponseNotReadable =
        "The vault's token response was not the JSON expected, so no token was taken. Check TokenUrl in vault-connection.json.";

    // The token and its lifetime out of a token response. One that is not the JSON expected - a wrong token address
    // answering with a page, a response with no token in it - fails here with its own plain message, so it is not
    // reported as a secret that could not be read. The parser's message can quote the response, so it is neither logged
    // nor kept as an inner exception.
    private (string Token, int ExpiresIn) ReadTokenResponse(Session session, string content)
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

        var target = session.Connection.CredentialTarget;
        _logger.LogError("Delinea token response could not be read: it was not the JSON expected | CredentialTarget: {Target}", target);
        _extLog.Write(LogEventLevel.Error, "Delinea token response not readable", "Delinea", () => $"Target={target}");
        _operationTrace.Step("VaultTokenRequested", "Failed", backend: "Delinea", command: "oauth2/token", details: new Dictionary<string, object?> { ["credentialTarget"] = target, ["reason"] = "Token response not readable" });
        throw new LoginFailedException(TokenResponseNotReadable);
    }

    // A token, or a new one in place of refusedToken when the vault refused that one. The refused token is dropped only if
    // it is still the one held: a newer token another read obtained meanwhile is kept and used.
    private async Task<string> GetAccessTokenAsync(Session session, CancellationToken cancellationToken, string? refusedToken = null)
    {
        await session.TokenLock.WaitAsync(cancellationToken);
        try
        {
            // SemaphoreSlim.WaitAsync does not guarantee cancellation wins when the slot frees at the same moment
            // cancellation is requested, so a cancelled caller can arrive holding the lock, take the token the previous
            // caller just cached and go on to issue its request. Checked inside the try so the lock is still released.
            cancellationToken.ThrowIfCancellationRequested();

            if (refusedToken is not null && string.Equals(session.AccessToken, refusedToken, StringComparison.Ordinal))
                session.HoldToken(null, DateTime.MinValue);

            var target = session.Connection.CredentialTarget;
            if (session.HasFreshToken(DateTime.UtcNow))
            {
                _extLog.Write(LogEventLevel.Debug, "Using cached Delinea access token", "Delinea", () => $"Target={target}; ExpiresUtc={session.TokenExpiry:o}");
                _operationTrace.Step("VaultTokenReused", backend: "Delinea", command: "oauth2/token", details: new Dictionary<string, object?> { ["credentialTarget"] = target });
                return session.AccessToken!;
            }

            // Whatever stops the login - the token address unreachable, a timeout, any status but success, an answer
            // that is not a token - is a login failure, never a secret the vault did not return. Only the caller's own
            // cancellation passes through as itself.
            try
            {
                return await LogInAsync(session, target, cancellationToken);
            }
            catch (Exception ex) when (ex is not LoginFailedException && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                throw new LoginFailedException($"The login to the Platform did not complete: {ex.GetType().Name}", ex);
            }
        }
        finally
        {
            session.TokenLock.Release();
        }
    }

    // The login itself, made while the caller holds the session's TokenLock.
    private async Task<string> LogInAsync(Session session, string target, CancellationToken cancellationToken)
    {
        _extLog.Write(LogEventLevel.Debug, "Authenticating to Delinea Secret Server", "Delinea", () => $"Target={target}");
        _operationTrace.Step("VaultTokenRequested", backend: "Delinea", command: "oauth2/token", details: new Dictionary<string, object?> { ["credentialTarget"] = target });

        var authResponse = await _httpClient.PostAsync(session.Connection.TokenUrl, TokenRequestBody(session), cancellationToken);

        if (!authResponse.IsSuccessStatusCode)
        {
            var errorBody = await authResponse.Content.ReadAsStringAsync(cancellationToken);
            var oauthError = GetOAuthErrorCode(errorBody);
            _logger.LogWarning("Delinea auth failed: {Status} | OAuthError: {OAuthError} - reloading credentials and retrying",
                authResponse.StatusCode, oauthError);

            LoadStoredLogin(session);
            if (session.HasStoredLogin)
            {
                var retryResponse = await _httpClient.PostAsync(session.Connection.TokenUrl, TokenRequestBody(session), cancellationToken);
                if (retryResponse.IsSuccessStatusCode)
                {
                    var retryContent = await retryResponse.Content.ReadAsStringAsync(cancellationToken);
                    var (retryToken, retryExpiresIn) = ReadTokenResponse(session, retryContent);
                    session.HoldToken(retryToken, DateTime.UtcNow.AddSeconds(retryExpiresIn));
                    _logger.LogInformation("Delinea authentication succeeded after credential reload");
                    _operationTrace.Step("VaultTokenAcquired", backend: "Delinea", command: "oauth2/token (retry)", details: new Dictionary<string, object?> { ["credentialTarget"] = target });
                    return retryToken;
                }
            }

            _logger.LogError("Delinea auth failed after retry: {Status} | CredentialTarget: {Target} | OAuthError: {OAuthError}",
                authResponse.StatusCode, target, oauthError);
            _extLog.Write(LogEventLevel.Error, "Delinea authentication failed", "Delinea", () => $"Target={target}; Status={authResponse.StatusCode}; OAuthError={oauthError}");
            _operationTrace.Step("VaultTokenRequested", "Failed", backend: "Delinea", command: "oauth2/token", details: new Dictionary<string, object?> { ["credentialTarget"] = target, ["status"] = authResponse.StatusCode.ToString(), ["oauthError"] = oauthError });
            throw new LoginFailedException($"Failed to authenticate to Delinea Secret Server: {authResponse.StatusCode}");
        }

        var tokenContent = await authResponse.Content.ReadAsStringAsync(cancellationToken);
        var (token, expiresIn) = ReadTokenResponse(session, tokenContent);

        session.HoldToken(token, DateTime.UtcNow.AddSeconds(expiresIn));

        _logger.LogInformation("Successfully authenticated to Delinea Secret Server");
        _extLog.Write(LogEventLevel.Information, "Authenticated to Delinea Secret Server", "Delinea", () => $"Target={target}; ExpiresUtc={session.TokenExpiry:o}");
        _operationTrace.Step("VaultTokenAcquired", backend: "Delinea", command: "oauth2/token", details: new Dictionary<string, object?> { ["credentialTarget"] = target, ["expiresUtc"] = session.TokenExpiry.ToString("O") });
        return token;
    }
}
