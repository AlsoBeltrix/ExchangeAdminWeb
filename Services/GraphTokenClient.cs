using System.Net.Http.Headers;
using System.Text.Json;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// How far a Graph write got (<see cref="GraphTokenClient.PostNoContentAttemptAsync"/>,
/// <see cref="GraphTokenClient.PatchAttemptAsync"/>).
/// </summary>
public enum GraphWriteStage
{
    /// <summary>The request provably never left: nothing can have been written.</summary>
    NotSent,

    /// <summary>The request may have arrived, and no answer was received.</summary>
    Unanswered,

    /// <summary>Graph answered; <see cref="GraphWriteAttempt.Status"/> is what it said.</summary>
    Answered
}

/// <summary>
/// One attempt at a Graph write: its stage, the status when it was answered, Graph's own error text when it
/// gave one (never the token or the raw body), and the failure when it was not answered.
/// </summary>
public sealed record GraphWriteAttempt(
    GraphWriteStage Stage, System.Net.HttpStatusCode? Status, string? SafeError, Exception? Failure)
{
    /// <summary>The body of a successful answer, as it came; null when there was none or it could not be read.</summary>
    public string? Body { get; init; }
}

public sealed class GraphTokenClient
{
    private readonly HttpClient _httpClient;
    private readonly string _tenantId;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTime _tokenExpiry = DateTime.MinValue;

    private const string GraphBaseUrl = "https://graph.microsoft.com/v1.0";

    public bool IsConfigured => !string.IsNullOrEmpty(_tenantId) && !string.IsNullOrEmpty(_clientId) && !string.IsNullOrEmpty(_clientSecret);

    /// <summary>The tenant this client reads and writes: an object id is an object's only within it.</summary>
    public string TenantId => _tenantId;

    public GraphTokenClient(string tenantId, string clientId, string clientSecret, HttpClient httpClient)
    {
        _httpClient = httpClient;
        _tenantId = tenantId;
        _clientId = clientId;
        _clientSecret = clientSecret ?? "";
    }

    /// <summary>
    /// GET that surfaces the HTTP status so callers can distinguish "empty result"
    /// from "request failed" (403/404/429/5xx). Document is null on non-success.
    /// </summary>
    public Task<(JsonDocument? Document, System.Net.HttpStatusCode StatusCode)> GetWithStatusAsync(string endpoint, CancellationToken cancellationToken = default) =>
        GetWithStatusAsync(endpoint, headers: null, cancellationToken);

    /// <summary>
    /// <see cref="GetWithStatusAsync(string, CancellationToken)"/> with extra request headers - for an advanced
    /// query, which needs <c>ConsistencyLevel: eventual</c> (sweep-d item 30). The Authorization header is this
    /// client's own and cannot be replaced from here.
    /// </summary>
    public async Task<(JsonDocument? Document, System.Net.HttpStatusCode StatusCode)> GetWithStatusAsync(
        string endpoint, IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken = default)
    {
        if (!TryResolveRequestUri(endpoint, out var uri))
            return (null, System.Net.HttpStatusCode.BadRequest);

        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
            {
                if (string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("The Authorization header is the client's own.", nameof(headers));
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return (null, response.StatusCode);

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return (JsonDocument.Parse(content), response.StatusCode);
    }

    private static readonly Uri GraphBaseUri = new(GraphBaseUrl, UriKind.Absolute);

    /// <summary>
    /// Resolves what a caller handed us into the URI actually sent.
    ///
    /// A relative path keeps the behaviour every existing caller depends on: it is appended to
    /// <see cref="GraphBaseUrl"/> unchanged.
    ///
    /// An ABSOLUTE url is accepted only so a caller can follow an <c>@odata.nextLink</c>, which
    /// Graph returns absolute and which no relative-only client can therefore follow. It is sent
    /// byte-for-byte as given: a continuation token that has been re-encoded is not the token the
    /// service issued.
    ///
    /// Three things must all match before that happens, and the third is not belt-and-braces.
    /// Following a URL out of a response body while attaching a bearer token is an exfiltration
    /// route, so the scheme must be https and the host must EQUAL the Graph host - never
    /// <c>EndsWith</c>, which <c>graph.microsoft.com.evil.test</c> satisfies. The path must also
    /// start with the <c>/v1.0</c> base path, because this client is confined to v1.0 by
    /// construction today and a host-only check would silently widen every existing caller's reach
    /// to all of graph.microsoft.com.
    ///
    /// Anything else is refused BEFORE a token is acquired, so no credential is minted for a
    /// request that will not be sent, and the rejected URL is never echoed to a caller.
    /// </summary>
    private static bool TryResolveRequestUri(string endpoint, out Uri? uri)
    {
        uri = null;

        if (string.IsNullOrWhiteSpace(endpoint)) return false;

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var absolute))
        {
            if (!endpoint.StartsWith('/')) return false;
            uri = new Uri(GraphBaseUrl + endpoint, UriKind.Absolute);
            return true;
        }

        if (absolute.Scheme != Uri.UriSchemeHttps) return false;

        if (!string.Equals(absolute.Host, GraphBaseUri.Host, StringComparison.OrdinalIgnoreCase))
            return false;

        // Segment boundary, not a string prefix. A bare StartsWith("/v1.0") also accepts
        // "/v1.0beta/..." and "/v1.0.anything/...", which are different Graph surfaces reached
        // with this client's token - the guard would have been weaker than the comment above it
        // claims. Either the path IS the base, or the base is followed by a separator.
        var path = absolute.AbsolutePath;
        var basePath = GraphBaseUri.AbsolutePath;

        if (!path.StartsWith(basePath, StringComparison.OrdinalIgnoreCase))
            return false;

        if (path.Length != basePath.Length && path[basePath.Length] != '/')
            return false;

        uri = absolute;
        return true;
    }

    // Null collapses failure and "no content" into one value - prefer
    // GetWithStatusAsync anywhere the caller reports success/failure to a user.
    public async Task<JsonDocument?> GetAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var (document, _) = await GetWithStatusAsync(endpoint, cancellationToken);
        return document;
    }

    public async Task<bool> DeleteAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var (ok, _, _) = await DeleteWithStatusAsync(endpoint, cancellationToken);
        return ok;
    }

    /// <summary>
    /// DELETE that surfaces the HTTP status and a sanitized Graph error, the same shape as
    /// PatchWithStatusAsync, so callers can distinguish a 403 (missing permission) from a 404
    /// (already gone) from a 5xx - a bare bool collapses all three into "failed" (idm-1).
    /// </summary>
    public async Task<(bool Ok, System.Net.HttpStatusCode StatusCode, string? SafeError)> DeleteWithStatusAsync(string endpoint, CancellationToken cancellationToken = default) =>
        await DeleteWithStatusAsync(endpoint, await TakeTokenAsync(cancellationToken), cancellationToken);

    /// <summary>
    /// The answers to a write that do not say whether it was applied: a server or gateway error, or a request timeout,
    /// can come back once Graph has acted on the request as well as before it has. Every other failure is Graph
    /// refusing the write. A write sent with a token in hand that throws instead of answering is unknown the same way:
    /// what throws there is the request itself. The one rule every module that writes to Graph reads its answers by.
    /// </summary>
    public static bool LeavesTheOutcomeUnknown(System.Net.HttpStatusCode status) => status is
        System.Net.HttpStatusCode.InternalServerError
        or System.Net.HttpStatusCode.BadGateway
        or System.Net.HttpStatusCode.ServiceUnavailable
        or System.Net.HttpStatusCode.GatewayTimeout
        or System.Net.HttpStatusCode.RequestTimeout;

    /// <summary>
    /// The answers that confirm a write which changes or removes an object - an update, a delete, a reference added or
    /// removed: Graph's completion status, 204 No Content, or 200 OK where it answers with the object. Another success -
    /// 202 Accepted among them - says the request was taken, not that it was applied. A create is confirmed by 201 Created
    /// alone.
    /// </summary>
    public static bool ConfirmsTheChange(System.Net.HttpStatusCode status) => status is
        System.Net.HttpStatusCode.NoContent
        or System.Net.HttpStatusCode.OK;

    /// <summary>
    /// A write that threw is unknown unless the throw proves the request never left: the transport says it could not
    /// resolve the host, connect, secure the connection or open a proxy tunnel - each before the request is written.
    /// Every other throw may have followed the request reaching Graph. The rule beside
    /// <see cref="LeavesTheOutcomeUnknown"/>, for a write with no answer to read.
    /// </summary>
    public static bool ProvablyNotSent(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException transport && transport.HttpRequestError is HttpRequestError.NameResolutionError
                    or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError)
                return true;
        }

        return false;
    }

    /// <summary>
    /// <see cref="DeleteWithStatusAsync(string, CancellationToken)"/> sent with a token already in hand
    /// (<see cref="TakeTokenAsync"/>): nothing is fetched first, so what throws here is the request itself.
    /// </summary>
    public Task<(bool Ok, System.Net.HttpStatusCode StatusCode, string? SafeError)> DeleteWithStatusAsync(
        string endpoint, TokenInHand token, CancellationToken cancellationToken = default) =>
        PrepareDelete(endpoint, token).SendAsync(cancellationToken);

    /// <summary>
    /// A DELETE built in full - its URI and the token's header - and not yet sent: what is left is to hand it to the
    /// transport (<see cref="PreparedWrite.SendAsync"/>), so a caller can do its last check between the two.
    /// </summary>
    public PreparedWrite PrepareDelete(string endpoint, TokenInHand token)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"{GraphBaseUrl}{endpoint}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Bearer(token));
        return new PreparedWrite(_httpClient, request);
    }

    /// <summary>
    /// A POST built in full - its URI, the token's header and its body serialized - and not yet sent: what is left is to
    /// hand it to the transport (<see cref="PreparedWrite.SendAsync"/>), so a caller can do its last check between the two.
    /// </summary>
    public PreparedWrite PreparePostNoContent(string endpoint, object? body, TokenInHand token) =>
        PrepareWithBody(HttpMethod.Post, endpoint, body, token);

    /// <summary>
    /// A PATCH built in full - its URI, the token's header and its body serialized - and not yet sent, as
    /// <see cref="PreparePostNoContent"/> builds a POST.
    /// </summary>
    public PreparedWrite PreparePatch(string endpoint, object body, TokenInHand token) =>
        PrepareWithBody(HttpMethod.Patch, endpoint, body, token);

    private PreparedWrite PrepareWithBody(HttpMethod method, string endpoint, object? body, TokenInHand token)
    {
        var request = new HttpRequestMessage(method, $"{GraphBaseUrl}{endpoint}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Bearer(token));

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body);
            request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        }

        return new PreparedWrite(_httpClient, request);
    }

    /// <summary>
    /// A write request built and not yet sent. <see cref="SendAsync"/> hands it to the transport in its synchronous part,
    /// with nothing to build first, and reads the answer as the status-returning writes do. Sent at most once.
    /// </summary>
    public sealed class PreparedWrite
    {
        /// <summary>
        /// How long the optional body of a confirmed write may take to arrive once its status has (<see cref="SendForDocumentAsync(CancellationToken)"/>).
        /// It is read for an id in the log; a healthy body arrives with its headers.
        /// </summary>
        public static readonly TimeSpan OptionalBodyDeadline = TimeSpan.FromSeconds(5);

        private readonly HttpClient _httpClient;
        private readonly HttpRequestMessage _request;
        private readonly Uri? _sentTo;

        internal PreparedWrite(HttpClient httpClient, HttpRequestMessage request)
        {
            _httpClient = httpClient;
            _request = request;
            _sentTo = request.RequestUri;
        }

        /// <summary>
        /// Whether a send of this request that threw <paramref name="ex"/> provably never left
        /// (<see cref="GraphTokenClient.ProvablyNotSent"/>) - to the address it was first sent to: a connection that fails
        /// after a redirect was followed is a later hop, after the first reached a server. Every other throw of the send
        /// leaves the write's outcome unknown.
        /// </summary>
        public bool ProvablyNotSent(Exception ex) => GraphTokenClient.ProvablyNotSent(ex) && _request.RequestUri == _sentTo;

        public async Task<(bool Ok, System.Net.HttpStatusCode StatusCode, string? SafeError)> SendAsync(CancellationToken cancellationToken = default)
        {
            using var request = _request;
            var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return (true, response.StatusCode, null);

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            return (false, response.StatusCode, ExtractGraphError(content));
        }

        /// <summary>
        /// Hands the request to the transport as <see cref="SendAsync"/> does, and reads what a success answered. The
        /// status decides the write, as <see cref="SendAsync"/>'s does; the document is optional data beside it - null
        /// for a failure, for a success that answered nothing and for one whose answer is not JSON - and never turns
        /// a success into a failure. The answer is taken once its headers arrive, so a body that breaks or cannot be
        /// decoded afterwards is no document, never a failed write. The body has a deadline of its own,
        /// <see cref="OptionalBodyDeadline"/>: the client's time-out ends when the headers arrive, so a body that stalls
        /// would otherwise hold the caller - and the write's record - for as long as it stalls. Past it, there is no document.
        /// </summary>
        public Task<(bool Ok, System.Net.HttpStatusCode StatusCode, JsonDocument? Document)> SendForDocumentAsync(
            CancellationToken cancellationToken = default) =>
            SendForDocumentAsync(OptionalBodyDeadline, cancellationToken);

        /// <summary>
        /// Hands the request to the transport and says how far it got, as <see cref="PostNoContentAttemptAsync"/> and
        /// <see cref="PatchAttemptAsync"/> do once their token is in hand: <see cref="GraphWriteStage.NotSent"/> only when
        /// the request provably never left (<see cref="ProvablyNotSent(Exception)"/>), <see cref="GraphWriteStage.Unanswered"/>
        /// for any other failure of the send, and <see cref="GraphWriteStage.Answered"/> with the status, the body of a
        /// success and Graph's own error text for a failure. It does not throw for a failed write: the failure is the
        /// attempt's. The body has the deadline <see cref="OptionalBodyDeadline"/>, as <see cref="SendForDocumentAsync(CancellationToken)"/>'s
        /// has: past it the attempt is answered with its status and no body - which says nothing a body would have said.
        /// </summary>
        public Task<GraphWriteAttempt> AttemptAsync(CancellationToken cancellationToken = default) =>
            AttemptAsync(OptionalBodyDeadline, cancellationToken);

        /// <summary><see cref="AttemptAsync(CancellationToken)"/> with the body's deadline given: a test seam.</summary>
        internal async Task<GraphWriteAttempt> AttemptAsync(TimeSpan bodyDeadline, CancellationToken cancellationToken = default)
        {
            using var request = _request;
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (Exception ex)
            {
                return new GraphWriteAttempt(ProvablyNotSent(ex) ? GraphWriteStage.NotSent : GraphWriteStage.Unanswered, null, null, ex);
            }

            using (response)
            {
                // The status was received and is the answer; a body that cannot be read in time changes nothing about it.
                string? body = null;
                try
                {
                    // WaitAsync as well as the token: a body read that does not honour its token still ends at the deadline.
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(bodyDeadline);
                    body = await response.Content.ReadAsStringAsync(deadline.Token).WaitAsync(deadline.Token);
                }
                catch (Exception)
                {
                }

                if (response.IsSuccessStatusCode)
                    return new GraphWriteAttempt(GraphWriteStage.Answered, response.StatusCode, null, null) { Body = body };

                string? error = null;
                try
                {
                    error = body is null ? null : ExtractGraphError(body);
                }
                catch (Exception)
                {
                }

                return new GraphWriteAttempt(GraphWriteStage.Answered, response.StatusCode, error, null);
            }
        }

        /// <summary><see cref="SendForDocumentAsync(CancellationToken)"/> with the body's deadline given: a test seam.</summary>
        internal async Task<(bool Ok, System.Net.HttpStatusCode StatusCode, JsonDocument? Document)> SendForDocumentAsync(
            TimeSpan bodyDeadline, CancellationToken cancellationToken = default)
        {
            using var request = _request;
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return (false, response.StatusCode, null);

            try
            {
                // WaitAsync as well as the token: a body read that does not honour its token still ends at the deadline.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(bodyDeadline);
                var content = await response.Content.ReadAsStringAsync(deadline.Token).WaitAsync(deadline.Token);
                return string.IsNullOrWhiteSpace(content)
                    ? (true, response.StatusCode, null)
                    : (true, response.StatusCode, JsonDocument.Parse(content));
            }
            catch (Exception)
            {
                // The status was received and decides the write; the body is optional data beside it.
                return (true, response.StatusCode, null);
            }
        }
    }

    /// <summary>
    /// POST-for-effect that says how far the write got, for a caller that must say afterwards whether it can
    /// have taken effect. It does not throw for a failed write: the failure is the attempt's.
    /// </summary>
    /// <remarks>
    /// Three stages, and a caller must not merge them. <see cref="GraphWriteStage.NotSent"/> only when the
    /// request provably never left: the token for it could not be had - at the first fetch or at a refetch -
    /// or the connection it needed was never made (<see cref="ProvablyNotSent"/>) to the address it was first sent to - a
    /// connection that fails after a redirect was followed is a later hop. Any other failure of the
    /// send is <see cref="GraphWriteStage.Unanswered"/>: the request may have arrived, and nothing came back.
    /// <see cref="GraphWriteStage.Answered"/> carries the status, whatever it is - what a status means for the
    /// write is the caller's reading, not this client's.
    /// </remarks>
    public Task<GraphWriteAttempt> PostNoContentAttemptAsync(string endpoint, object? body = null, CancellationToken cancellationToken = default) =>
        WriteAttemptAsync(HttpMethod.Post, endpoint, body, cancellationToken);

    /// <summary>
    /// PATCH that says how far the write got, as <see cref="PostNoContentAttemptAsync"/> does for a POST: the
    /// same three stages, read the same way.
    /// </summary>
    public Task<GraphWriteAttempt> PatchAttemptAsync(string endpoint, object body, CancellationToken cancellationToken = default) =>
        WriteAttemptAsync(HttpMethod.Patch, endpoint, body, cancellationToken);

    private async Task<GraphWriteAttempt> WriteAttemptAsync(HttpMethod method, string endpoint, object? body, CancellationToken cancellationToken)
    {
        string token;
        try
        {
            token = await GetAccessTokenAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            return new GraphWriteAttempt(GraphWriteStage.NotSent, null, null, ex);
        }

        using var request = new HttpRequestMessage(method, $"{GraphBaseUrl}{endpoint}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");

        // The answer is taken once its headers arrive, so its status is kept whatever becomes of its body - a body that
        // fails afterwards does not turn a refusal into no answer. A redirect that was followed moves the request to
        // another address: a connection that then fails was a later hop, after the first reached a server, so it is
        // never "not sent".
        var sentTo = request.RequestUri;
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (Exception ex)
        {
            var notSent = ProvablyNotSent(ex) && request.RequestUri == sentTo;
            return new GraphWriteAttempt(notSent ? GraphWriteStage.NotSent : GraphWriteStage.Unanswered, null, null, ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                // What the success answered, for a caller that reads an action's result from it. A body that cannot
                // be read is none: the caller decides what that means for its write.
                string? answered = null;
                try
                {
                    answered = await response.Content.ReadAsStringAsync(cancellationToken);
                }
                catch (Exception)
                {
                }

                return new GraphWriteAttempt(GraphWriteStage.Answered, response.StatusCode, null, null) { Body = answered };
            }

            string? error = null;
            try
            {
                error = ExtractGraphError(await response.Content.ReadAsStringAsync(cancellationToken));
            }
            catch (Exception)
            {
                // The status was received; a body that cannot be read changes nothing about it.
            }

            return new GraphWriteAttempt(GraphWriteStage.Answered, response.StatusCode, error, null);
        }
    }

    public async Task<bool> PostNoContentAsync(string endpoint, object? body = null, CancellationToken cancellationToken = default)
    {
        var (ok, _, _) = await PostNoContentWithStatusAsync(endpoint, body, cancellationToken);
        return ok;
    }

    /// <summary>
    /// POST-for-effect (no content expected back) that surfaces the HTTP status and a sanitized
    /// Graph error, the same shape as PatchWithStatusAsync, so callers can distinguish a 403 from
    /// a 404 from a 5xx instead of a bare bool (idm-1).
    /// </summary>
    public async Task<(bool Ok, System.Net.HttpStatusCode StatusCode, string? SafeError)> PostNoContentWithStatusAsync(string endpoint, object? body = null, CancellationToken cancellationToken = default) =>
        await PostNoContentWithStatusAsync(endpoint, body, await TakeTokenAsync(cancellationToken), cancellationToken);

    /// <summary>
    /// <see cref="PostNoContentWithStatusAsync(string, object?, CancellationToken)"/> sent with a token already in
    /// hand (<see cref="TakeTokenAsync"/>): nothing is fetched first, so what throws here is the request itself.
    /// </summary>
    public Task<(bool Ok, System.Net.HttpStatusCode StatusCode, string? SafeError)> PostNoContentWithStatusAsync(
        string endpoint, object? body, TokenInHand token, CancellationToken cancellationToken = default) =>
        PreparePostNoContent(endpoint, body, token).SendAsync(cancellationToken);

    public async Task<JsonDocument?> PostAsync(string endpoint, object? body = null, CancellationToken cancellationToken = default)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{GraphBaseUrl}{endpoint}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body);
            request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        }

        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(content) ? null : JsonDocument.Parse(content);
    }

    /// <summary>
    /// PATCH that surfaces the HTTP status and a sanitized Graph error so callers can report
    /// WHY a write failed (e.g. an on-premises-mastered property rejection on a synced user)
    /// instead of a bare bool. SafeError contains only the Graph error.code/message, never the
    /// token or raw response body.
    /// </summary>
    public async Task<(bool Ok, System.Net.HttpStatusCode StatusCode, string? SafeError)> PatchWithStatusAsync(string endpoint, object body, CancellationToken cancellationToken = default)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"{GraphBaseUrl}{endpoint}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var json = JsonSerializer.Serialize(body);
        request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
            return (true, response.StatusCode, null);

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return (false, response.StatusCode, ExtractGraphError(content));
    }

    public async Task<bool> PatchAsync(string endpoint, object body, CancellationToken cancellationToken = default)
    {
        var (ok, _, _) = await PatchWithStatusAsync(endpoint, body, cancellationToken);
        return ok;
    }

    /// <summary>
    /// Pulls the Graph <c>error.code</c>/<c>error.message</c> out of an error response body for
    /// safe logging. Returns null when the body is empty or unparseable. Never returns tokens or
    /// other request data - input is only the response body.
    /// </summary>
    internal static string? ExtractGraphError(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
            return null;

        try
        {
            // Read as optional detail whatever the body's shape: a root, an error or a field that is not what Graph
            // documents gives no detail, and never a throw - the answer's status is what decides it, not its detail.
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                var code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                var combined = string.Join(": ", new[] { code, message }.Where(s => !string.IsNullOrWhiteSpace(s)));
                return string.IsNullOrWhiteSpace(combined) ? null : combined;
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body - fall through to null rather than echo arbitrary content.
        }

        return null;
    }

    /// <summary>
    /// An access token taken from a client, for a write with something to do immediately before it is sent (the
    /// authorization re-check): the caller takes the token, does that, then sends with it. A request sent with a token
    /// in hand fetches nothing, so nothing but the request follows what was done - and a sign-in that fails, fails
    /// here, before anything was sent.
    /// </summary>
    public sealed class TokenInHand
    {
        internal TokenInHand(GraphTokenClient client, string value)
        {
            Client = client;
            Value = value;
        }

        internal GraphTokenClient Client { get; }

        internal string Value { get; }
    }

    /// <summary>
    /// Takes an access token - asking for one when there is none that will last five minutes - to send the next
    /// request with. The token lasts far longer than the re-check that is made between taking it and sending.
    /// </summary>
    public async Task<TokenInHand> TakeTokenAsync(CancellationToken cancellationToken = default) =>
        new(this, await GetAccessTokenAsync(cancellationToken));

    // A token is sent only by the client it was taken from: it is that client's sign-in.
    private string Bearer(TokenInHand token) =>
        ReferenceEquals(token.Client, this)
            ? token.Value
            : throw new ArgumentException("The token was taken from another Graph client.", nameof(token));

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Graph API credentials not configured for this module.");

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            // flake-1, the same race DefenderApiClient had. SemaphoreSlim.WaitAsync does not
            // guarantee cancellation wins when the slot frees at the same moment cancellation
            // is requested, so a cancelled caller can arrive here holding the lock, take the
            // token the previous caller just cached and go on to issue its request. Checked
            // inside the try so the lock is still released.
            cancellationToken.ThrowIfCancellationRequested();

            if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _tokenExpiry.AddMinutes(-5))
                return _accessToken;

            var tokenUrl = $"https://login.microsoftonline.com/{_tenantId}/oauth2/v2.0/token";
            var body = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials"),
                new KeyValuePair<string, string>("client_id", _clientId),
                new KeyValuePair<string, string>("client_secret", _clientSecret),
                new KeyValuePair<string, string>("scope", "https://graph.microsoft.com/.default")
            });

            var response = await _httpClient.PostAsync(tokenUrl, body, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Graph token request failed: {response.StatusCode}");

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(content);
            _accessToken = doc.RootElement.GetProperty("access_token").GetString()!;
            var expiresIn = doc.RootElement.GetProperty("expires_in").GetInt32();
            _tokenExpiry = DateTime.UtcNow.AddSeconds(expiresIn);

            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

}
