using System.Net;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The last step before a write and a revocation are ordered by one lock. A write is built in full - its body
/// serialized, its command made - before its last check; then "this write is being issued" is claimed under the
/// revocation's own lock, refused when the circuit is already revoked, and the request is handed over with nothing
/// built or awaited in between. A revocation that lands after the claim does not recall the write.
/// </summary>
public sealed class WriteBuiltBeforeTheClaimTests : IDisposable
{
    private readonly RecheckBeforeWriteHarness _graph = new();

    public void Dispose() => _graph.Dispose();

    /// <summary>A body whose serialization is seen: the getter runs when it is serialized.</summary>
    private sealed class SeenBody(Action serialized)
    {
        public string Value
        {
            get
            {
                serialized();
                return "v";
            }
        }
    }

    [Fact]
    public async Task AGraphWrite_IsBuiltInFullWhenPrepared_AndSentOnlyWhenHandedOver()
    {
        const string endpoint = "/test/write";
        _graph.Graph[$"POST {endpoint}"] = (HttpStatusCode.NoContent, "");
        var client = _graph.GraphClient();
        var token = await client.TakeTokenAsync(TestContext.Current.CancellationToken);
        var serialized = 0;

        var request = client.PreparePostNoContent(endpoint, new SeenBody(() => serialized++), token);

        Assert.Equal(1, serialized);
        Assert.Empty(_graph.Graph.Requests);

        var (ok, status, _) = await request.SendAsync(TestContext.Current.CancellationToken);

        Assert.True(ok);
        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Equal(1, serialized);
        Assert.Equal([$"POST {endpoint}"], _graph.Graph.Requests);
    }

    // A circuit revoked before the claim refuses it; a claim made first stands, whatever is revoked after it.
    [Fact]
    public void TheClaim_IsRefusedOnARevokedCircuit_AndStandsBeforeARevocation()
    {
        var revocation = new CircuitRevocation();

        Assert.True(revocation.TryClaimWrite());
        Assert.True(revocation.TryRevoke(CircuitRevocationReason.MembershipChanged));
        Assert.False(revocation.TryClaimWrite());
    }

    private static string Service(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ExchangeAdminWeb.csproj")))
            dir = dir.Parent;

        return File.ReadAllText(Path.Combine(dir?.FullName ?? throw new InvalidOperationException("repo root not found"), "Services", fileName));
    }

    // Every Graph write sent on the re-check is prepared before its ask and handed over by the prepared request: no
    // status-returning write that builds its request is called where only the handover may follow the claim.
    [Theory]
    [InlineData("RiskyUsersService.cs")]
    [InlineData("IntuneDeviceService.cs")]
    [InlineData("MfaResetService.cs")]
    public void EveryGraphWriteOnTheRecheck_IsPreparedBeforeItsAsk(string fileName)
    {
        var source = Service(fileName);

        Assert.DoesNotContain("PostNoContentWithStatusAsync(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteWithStatusAsync(", source, StringComparison.Ordinal);
        Assert.Contains("AuthorizationRecheck.SendAsync(", source, StringComparison.Ordinal);
        Assert.Matches(@"\.Prepare(PostNoContent|Delete)\(", source);
    }

    // The attribute write's command is built before its ask, and the half that issues it builds nothing.
    [Fact]
    public void TheAttributeWrite_IsBuiltBeforeItsAsk_AndItsIssuingHalfBuildsNothing()
    {
        var source = Service("ADAttributeEditorService.cs");

        var build = source.IndexOf("BuildTheWrite(prepared);", StringComparison.Ordinal);
        var send = source.IndexOf("AuthorizationRecheck.SendOnPoolAsync(", StringComparison.Ordinal);
        Assert.True(build >= 0 && send > build, "the attribute write is not built before its last check");

        var issuing = source.IndexOf("private AttributeSaveResult WritePrepared(", StringComparison.Ordinal);
        var issuingEnd = source.IndexOf("private static void BuildTheWrite(", issuing, StringComparison.Ordinal);
        Assert.True(issuing >= 0 && issuingEnd > issuing);
        Assert.DoesNotContain("AddCommand(", source[issuing..issuingEnd], StringComparison.Ordinal);
    }
}
