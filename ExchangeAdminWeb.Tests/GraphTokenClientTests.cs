using System.Net;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

public class GraphTokenClientTests
{
    /// <summary>
    /// Serves a canned token from login.microsoftonline.com and a configurable
    /// response for every Graph call.
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpResponseMessage> GraphResponse { get; set; } =
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"value":[]}""") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"test-token","expires_in":3600}""")
                });
            }

            return Task.FromResult(GraphResponse());
        }
    }

    private static (GraphTokenClient Client, StubHandler Handler) CreateClient()
    {
        var handler = new StubHandler();
        return (new GraphTokenClient("tenant", "client", "secret", new HttpClient(handler)), handler);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GetWithStatusAsync_NonSuccess_ReturnsNullDocumentWithStatus(HttpStatusCode status)
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(status);

        var (document, returnedStatus) = await client.GetWithStatusAsync("/users/x/authentication/methods", TestContext.Current.CancellationToken);

        Assert.Null(document);
        Assert.Equal(status, returnedStatus);
    }

    [Fact]
    public async Task GetWithStatusAsync_Success_ReturnsDocument()
    {
        var (client, _) = CreateClient();

        var (document, status) = await client.GetWithStatusAsync("/users/x/authentication/methods", TestContext.Current.CancellationToken);

        Assert.NotNull(document);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, document.RootElement.GetProperty("value").GetArrayLength());
        document.Dispose();
    }

    [Fact]
    public async Task GetAsync_NonSuccess_StillReturnsNull_BackCompat()
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.Forbidden);

        var document = await client.GetAsync("/groups", TestContext.Current.CancellationToken);

        Assert.Null(document);
    }

    [Fact]
    public async Task PatchWithStatusAsync_Success_ReturnsOk()
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.NoContent);

        var (ok, status, safeError) = await client.PatchWithStatusAsync("/users/x", new { accountEnabled = false }, TestContext.Current.CancellationToken);

        Assert.True(ok);
        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Null(safeError);
    }

    [Fact]
    public async Task PatchWithStatusAsync_NonSuccess_SurfacesStatusAndSanitizedGraphError()
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""
                {"error":{"code":"Request_BadRequest","message":"Unable to update the specified properties for on-premises mastered Directory Synced objects."}}
                """)
        };

        var (ok, status, safeError) = await client.PatchWithStatusAsync("/users/x", new { accountEnabled = false }, TestContext.Current.CancellationToken);

        Assert.False(ok);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.NotNull(safeError);
        Assert.Contains("Request_BadRequest", safeError);
        Assert.Contains("on-premises mastered", safeError);
    }

    [Fact]
    public async Task PatchAsync_BackCompat_ReturnsBool()
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.Forbidden);

        var ok = await client.PatchAsync("/users/x", new { accountEnabled = false }, TestContext.Current.CancellationToken);

        Assert.False(ok);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"something\":\"else\"}")]
    [InlineData("{\"error\":null}")]
    [InlineData("{\"error\":\"Forbidden\"}")]
    [InlineData("{\"error\":[1,2]}")]
    [InlineData("{\"error\":{\"code\":7,\"message\":null}}")]
    [InlineData("[\"error\"]")]
    [InlineData("\"error\"")]
    public void ExtractGraphError_UnusableBody_ReturnsNull(string? body)
    {
        Assert.Null(GraphTokenClient.ExtractGraphError(body));
    }

    // A refusal's status stands whatever its body: a body of an unexpected shape must not turn a 403 into a throw,
    // which a write's caller reads as a request that may have been applied.
    [Theory]
    [InlineData("{\"error\":null}")]
    [InlineData("{\"error\":\"Forbidden\"}")]
    [InlineData("[]")]
    public async Task AWriteRefusedWithABodyOfAnUnexpectedShape_ReturnsTheStatus(string body)
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };

        var (ok, status, safeError) = await client.PostNoContentWithStatusAsync("/test", new { a = 1 }, TestContext.Current.CancellationToken);

        Assert.False(ok);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Null(safeError);
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, true)]
    [InlineData(HttpRequestError.ConnectionError, true)]
    [InlineData(HttpRequestError.SecureConnectionError, true)]
    [InlineData(HttpRequestError.ProxyTunnelError, true)]
    [InlineData(HttpRequestError.ResponseEnded, false)]
    [InlineData(HttpRequestError.Unknown, false)]
    public void ProvablyNotSent_IsATransportErrorFromBeforeTheRequestWasWritten(HttpRequestError error, bool notSent)
    {
        Assert.Equal(notSent, GraphTokenClient.ProvablyNotSent(new HttpRequestException(error, "transport")));
        Assert.Equal(notSent, GraphTokenClient.ProvablyNotSent(new TaskCanceledException("wrapped", new HttpRequestException(error, "transport"))));
    }

    [Fact]
    public void ProvablyNotSent_IsNotATimeoutOrAnyOtherThrow()
    {
        Assert.False(GraphTokenClient.ProvablyNotSent(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.")));
        Assert.False(GraphTokenClient.ProvablyNotSent(new InvalidOperationException("anything")));
    }

    /// <summary>A body whose transfer fails once its headers have arrived.</summary>
    private sealed class BrokenBody : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new IOException("The response ended prematurely.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>A body that never ends and does not honour its token: the headers arrived, and nothing more ever does.</summary>
    private sealed class NeverEndingBody : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => new TaskCompletionSource().Task;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    // A confirmed create whose optional body never ends completes from its status within the body's own deadline: the
    // client's time-out has ended with the headers, and the caller - its record and its page - is not held.
    [Fact]
    public async Task AConfirmedWriteWhoseBodyNeverEnds_CompletesFromItsStatus_AtTheBodysDeadline()
    {
        var client = new GraphTokenClient("tenant", "client", "secret",
            new HttpClient(new WriteHandler(_ => new HttpResponseMessage(HttpStatusCode.Created) { Content = new NeverEndingBody() })));
        var token = await client.TakeTokenAsync(TestContext.Current.CancellationToken);

        var answer = await client.PreparePostNoContent("/groups", new { displayName = "x" }, token)
            .SendForDocumentAsync(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.True(answer.Ok);
        Assert.Equal(HttpStatusCode.Created, answer.StatusCode);
        Assert.Null(answer.Document);
    }

    // The public send - the one both creating modules call - has a short deadline of its own.
    [Fact]
    public void TheOptionalBodysDeadline_IsShort()
    {
        Assert.InRange(GraphTokenClient.PreparedWrite.OptionalBodyDeadline, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
    }

    /// <summary>The token, then for the write what a test says - handed the request, as a redirect handler is.</summary>
    private sealed class WriteHandler(Func<HttpRequestMessage, HttpResponseMessage> write) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.Host == "login.microsoftonline.com"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"test-token","expires_in":3600}""") }
                : write(request));
    }

    [Fact]
    public async Task AWriteAttempt_KeepsTheStatusOnceTheHeadersArrive_ABodyThatFailsAfterThemDoesNotMakeARefusalNoAnswer()
    {
        var client = new GraphTokenClient("tenant", "client", "secret",
            new HttpClient(new WriteHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new BrokenBody() })));

        var attempt = await client.PostNoContentAttemptAsync("/users/x/revokeSignInSessions", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(GraphWriteStage.Answered, attempt.Stage);
        Assert.Equal(HttpStatusCode.Forbidden, attempt.Status);
    }

    [Fact]
    public async Task AWriteAttempt_WhoseConnectionFailsOnARedirectedHop_IsUnanswered_NeverNotSent()
    {
        // As a redirect handler does: the request is moved to the address the first answer named, and that connection fails.
        var client = new GraphTokenClient("tenant", "client", "secret", new HttpClient(new WriteHandler(request =>
        {
            request.RequestUri = new Uri("https://elsewhere.example.test/v1.0/users/x/revokeSignInSessions");
            throw new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made.");
        })));

        var attempt = await client.PostNoContentAttemptAsync("/users/x/revokeSignInSessions", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(GraphWriteStage.Unanswered, attempt.Stage);
    }

    private static async Task<GraphWriteAttempt> PreparedAttemptAsync(Func<HttpRequestMessage, HttpResponseMessage> write)
    {
        var client = new GraphTokenClient("tenant", "client", "secret", new HttpClient(new WriteHandler(write)));
        var token = await client.TakeTokenAsync(TestContext.Current.CancellationToken);
        return await client.PreparePostNoContent("/users/x/revokeSignInSessions", null, token)
            .AttemptAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task APreparedAttempt_Answered_CarriesTheStatusAndTheBodyOfTheSuccess()
    {
        var attempt = await PreparedAttemptAsync(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"value":true}""") });

        Assert.Equal(GraphWriteStage.Answered, attempt.Stage);
        Assert.Equal(HttpStatusCode.OK, attempt.Status);
        Assert.Equal("""{"value":true}""", attempt.Body);
        Assert.Null(attempt.Failure);
    }

    [Fact]
    public async Task APreparedAttempt_RefusedWithA4xx_CarriesTheStatusAndGraphsOwnError()
    {
        var attempt = await PreparedAttemptAsync(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"error":{"code":"Authorization_RequestDenied","message":"Insufficient privileges."}}""")
        });

        Assert.Equal(GraphWriteStage.Answered, attempt.Stage);
        Assert.Equal(HttpStatusCode.Forbidden, attempt.Status);
        Assert.Equal("Authorization_RequestDenied: Insufficient privileges.", attempt.SafeError);
        Assert.Null(attempt.Body);
    }

    [Fact]
    public async Task APreparedAttempt_WhoseConnectionWasNeverMade_IsNotSent()
    {
        var attempt = await PreparedAttemptAsync(_ =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made."));

        Assert.Equal(GraphWriteStage.NotSent, attempt.Stage);
        Assert.IsType<HttpRequestException>(attempt.Failure);
    }

    [Fact]
    public async Task APreparedAttempt_WithNoAnswer_IsUnanswered()
    {
        var attempt = await PreparedAttemptAsync(_ =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));

        Assert.Equal(GraphWriteStage.Unanswered, attempt.Stage);
        Assert.Null(attempt.Status);
    }

    // A prepared attempt whose body never ends completes at the body's deadline, answered with its status: a revoke whose
    // value: true never arrived is not confirmed - never "revoked" - and a refusal's status still decides it.
    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task APreparedAttemptWhoseBodyNeverEnds_IsAnsweredWithItsStatus_AtTheBodysDeadline(HttpStatusCode status)
    {
        var client = new GraphTokenClient("tenant", "client", "secret",
            new HttpClient(new WriteHandler(_ => new HttpResponseMessage(status) { Content = new NeverEndingBody() })));
        var token = await client.TakeTokenAsync(TestContext.Current.CancellationToken);

        var attempt = await client.PreparePostNoContent("/users/x/revokeSignInSessions", null, token)
            .AttemptAsync(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal(GraphWriteStage.Answered, attempt.Stage);
        Assert.Equal(status, attempt.Status);
        Assert.Null(attempt.Body);
        Assert.Equal(status == HttpStatusCode.OK ? RevokeOutcome.Undetermined : RevokeOutcome.Refused,
            EmergencyDisableService.ClassifyRevoke(attempt).Outcome);
    }

    [Fact]
    public async Task DeleteWithStatusAsync_Success_ReturnsOk()
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.NoContent);

        var (ok, status, safeError) = await client.DeleteWithStatusAsync("/deviceManagement/managedDevices/x", TestContext.Current.CancellationToken);

        Assert.True(ok);
        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Null(safeError);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task DeleteWithStatusAsync_NonSuccess_SurfacesDistinctStatus(HttpStatusCode status)
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(status)
        {
            Content = new StringContent("""{"error":{"code":"SomeError","message":"detail"}}""")
        };

        var (ok, returnedStatus, safeError) = await client.DeleteWithStatusAsync("/deviceManagement/managedDevices/x", TestContext.Current.CancellationToken);

        Assert.False(ok);
        Assert.Equal(status, returnedStatus);
        Assert.NotNull(safeError);
        Assert.Contains("SomeError", safeError);
    }

    [Fact]
    public async Task DeleteWithStatusAsync_NonJsonErrorBody_SafeErrorIsNull()
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("<html>not json</html>")
        };

        var (ok, _, safeError) = await client.DeleteWithStatusAsync("/deviceManagement/managedDevices/x", TestContext.Current.CancellationToken);

        Assert.False(ok);
        Assert.Null(safeError);
    }

    [Fact]
    public async Task DeleteAsync_BackCompat_ReturnsBool_ExistingBehaviorUnchanged()
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.Forbidden);

        var ok = await client.DeleteAsync("/deviceManagement/managedDevices/x", TestContext.Current.CancellationToken);

        Assert.False(ok);
    }

    [Fact]
    public async Task PostNoContentWithStatusAsync_Success_ReturnsOk()
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.NoContent);

        var (ok, status, safeError) = await client.PostNoContentWithStatusAsync("/deviceManagement/managedDevices/x/retire", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(ok);
        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Null(safeError);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task PostNoContentWithStatusAsync_NonSuccess_SurfacesDistinctStatus(HttpStatusCode status)
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(status)
        {
            Content = new StringContent("""{"error":{"code":"SomeError","message":"detail"}}""")
        };

        var (ok, returnedStatus, safeError) = await client.PostNoContentWithStatusAsync("/deviceManagement/managedDevices/x/wipe", new { keepUserData = false }, TestContext.Current.CancellationToken);

        Assert.False(ok);
        Assert.Equal(status, returnedStatus);
        Assert.NotNull(safeError);
        Assert.Contains("SomeError", safeError);
    }

    [Fact]
    public async Task PostNoContentWithStatusAsync_NonJsonErrorBody_SafeErrorIsNull()
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("<html>not json</html>")
        };

        var (ok, _, safeError) = await client.PostNoContentWithStatusAsync("/deviceManagement/managedDevices/x/retire", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(ok);
        Assert.Null(safeError);
    }

    [Fact]
    public async Task PostNoContentAsync_BackCompat_ReturnsBool_ExistingBehaviorUnchanged()
    {
        var (client, handler) = CreateClient();
        handler.GraphResponse = () => new HttpResponseMessage(HttpStatusCode.Forbidden);

        var ok = await client.PostNoContentAsync("/deviceManagement/managedDevices/x/retire", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(ok);
    }

    // ---- a token in hand ------------------------------------------------------------------------------------
    //
    // For a write with something to do immediately before it is sent: the token is taken, that is done, and the
    // request is sent with the token - so the request fetches nothing, whatever the token's lifetime.

    /// <summary>Issues tokens that last a minute - which a client renews before every request it makes of its own accord - and counts them.</summary>
    private sealed class ShortLivedTokens : HttpMessageHandler
    {
        public int TokensIssued { get; private set; }

        public List<string> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                TokensIssued++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"access_token":"token-{{TokensIssued}}","expires_in":60}""")
                });
            }

            Sent.Add($"{request.Method} {request.RequestUri.AbsolutePath} as {request.Headers.Authorization?.Parameter}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }

    [Fact]
    public async Task ARequestSentWithATokenInHand_FetchesNothing_AndIsSentWithThatToken()
    {
        var handler = new ShortLivedTokens();
        var client = new GraphTokenClient("tenant", "client", "secret", new HttpClient(handler));

        var token = await client.TakeTokenAsync(TestContext.Current.CancellationToken);
        var issuedBeforeTheSends = handler.TokensIssued;
        var deleted = await client.DeleteWithStatusAsync("/devices/x", token, TestContext.Current.CancellationToken);
        var posted = await client.PostNoContentWithStatusAsync("/deviceManagement/managedDevices/x/retire", body: null, token, TestContext.Current.CancellationToken);

        Assert.True(deleted.Ok);
        Assert.True(posted.Ok);
        Assert.Equal(1, issuedBeforeTheSends);
        Assert.Equal(1, handler.TokensIssued);
        Assert.Equal(
            ["DELETE /v1.0/devices/x as token-1", "POST /v1.0/deviceManagement/managedDevices/x/retire as token-1"],
            handler.Sent);
    }

    // Without one, each request takes its own - which, for a token this short-lived, is a fetch each time.
    [Fact]
    public async Task ARequestSentWithoutOne_TakesItsOwnToken()
    {
        var handler = new ShortLivedTokens();
        var client = new GraphTokenClient("tenant", "client", "secret", new HttpClient(handler));

        await client.DeleteWithStatusAsync("/devices/x", TestContext.Current.CancellationToken);
        await client.DeleteWithStatusAsync("/devices/y", TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.TokensIssued);
        Assert.Equal(["DELETE /v1.0/devices/x as token-1", "DELETE /v1.0/devices/y as token-2"], handler.Sent);
    }

    [Fact]
    public async Task ATokenTakenFromAnotherClient_IsRefused_AndNothingIsSent()
    {
        var handler = new ShortLivedTokens();
        var client = new GraphTokenClient("tenant", "client", "secret", new HttpClient(handler));
        var other = new GraphTokenClient("other-tenant", "client", "secret", new HttpClient(new ShortLivedTokens()));
        var foreign = await other.TakeTokenAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteWithStatusAsync("/devices/x", foreign, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => client.PostNoContentWithStatusAsync("/x", body: null, foreign, TestContext.Current.CancellationToken));

        Assert.Empty(handler.Sent);
    }

    // ---- Absolute @odata.nextLink support (docs/RiskyUsersCompleteResults-Plan.md S1) ----
    //
    // Graph returns @odata.nextLink absolute, and this client prepended its base URL to whatever
    // it was handed, so no caller could follow one. That is why RiskyUsers stopped at 500 rows and
    // a High-risk account was missing from the module while visible in the Entra portal.
    //
    // The capability is deliberately narrow, because following a URL out of a response body while
    // attaching a bearer token is an exfiltration route. The tests below are the guard, not the
    // feature: each one is a way the token could have left the tenant, or a way an existing caller
    // could have been silently widened beyond /v1.0.

    /// <summary>Captures every request URI reached, and whether any carried an Authorization header.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> GraphRequests { get; } = [];
        public List<Uri> AuthenticatedRequests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"test-token","expires_in":3600}""")
                });
            }

            GraphRequests.Add(request.RequestUri);
            if (request.Headers.Authorization != null) AuthenticatedRequests.Add(request.RequestUri);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":[]}""")
            });
        }
    }

    private static (GraphTokenClient Client, RecordingHandler Handler) CreateRecordingClient()
    {
        var handler = new RecordingHandler();
        return (new GraphTokenClient("tenant", "client", "secret", new HttpClient(handler)), handler);
    }

    [Fact]
    public async Task GetWithStatusAsync_RelativePath_StillGoesToTheV1BaseUnchanged()
    {
        var (client, handler) = CreateRecordingClient();

        await client.GetWithStatusAsync("/identityProtection/riskyUsers?$top=500", TestContext.Current.CancellationToken);

        Assert.Equal(
            "https://graph.microsoft.com/v1.0/identityProtection/riskyUsers?$top=500",
            Assert.Single(handler.GraphRequests).OriginalString);
    }

    /// <summary>
    /// The continuation token must reach Graph exactly as Graph wrote it. A skiptoken that has
    /// been re-encoded is not the token the service issued, and paging silently restarts or skips.
    /// </summary>
    [Fact]
    public async Task GetWithStatusAsync_AbsoluteGraphUrl_IsSentByteForByte()
    {
        var (client, handler) = CreateRecordingClient();
        const string nextLink =
            "https://graph.microsoft.com/v1.0/identityProtection/riskyUsers?$skiptoken=X%2fY%2bZ%3d%3d&$top=500";

        await client.GetWithStatusAsync(nextLink, TestContext.Current.CancellationToken);

        Assert.Equal(nextLink, Assert.Single(handler.GraphRequests).OriginalString);
    }

    [Theory]
    // A different host entirely.
    [InlineData("https://evil.test/v1.0/users")]
    // The lookalike an EndsWith or Contains check would wave through.
    [InlineData("https://graph.microsoft.com.evil.test/v1.0/users")]
    // Right host, wrong scheme - a bearer token must not travel in clear text.
    [InlineData("http://graph.microsoft.com/v1.0/users")]
    // Right host and scheme, but outside /v1.0. This client is confined to v1.0 by construction
    // and accepting /beta would widen every existing caller's reach, not just the new one.
    [InlineData("https://graph.microsoft.com/beta/users")]
    // Credentials in the authority - the userinfo is not the host, and must not be read as one.
    [InlineData("https://graph.microsoft.com@evil.test/v1.0/users")]
    // Segment-boundary cases. A bare StartsWith("/v1.0") waves both of these through, and a
    // codex review found exactly that: the guard was weaker than the comment claimed.
    [InlineData("https://graph.microsoft.com/v1.0beta/users")]
    [InlineData("https://graph.microsoft.com/v1.0.evil/users")]
    public async Task GetWithStatusAsync_RefusesTheUrlAndNeverMintsAToken(string url)
    {
        var (client, handler) = CreateRecordingClient();

        var (document, status) = await client.GetWithStatusAsync(url, TestContext.Current.CancellationToken);

        Assert.Null(document);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(handler.GraphRequests);
        Assert.Empty(handler.AuthenticatedRequests);
    }

    [Fact]
    public async Task GetWithStatusAsync_RefusesAPathThatIsNeitherAbsoluteNorRooted()
    {
        var (client, handler) = CreateRecordingClient();

        var (_, status) = await client.GetWithStatusAsync("identityProtection/riskyUsers", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(handler.GraphRequests);
    }
}
