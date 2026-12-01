using System.Net;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The ask before a write is answered on the thread pool, and its caller resumes only when the circuit's dispatcher
/// is free. A revocation that lands after the ask granted and before the caller resumes refuses the write: the
/// revocation mark is read again, synchronously, immediately before the write is issued, on every path that sends on a
/// <see cref="WriteAuthority"/>. Each test holds the continuation that resumes after the ask, marks the circuit
/// revoked, lets it go, and finds nothing sent and the refusal an ask on a revoked circuit gives.
/// </summary>
public sealed class RevokedAfterTheAskTests : IDisposable
{
    private readonly CircuitRevocation _revocation = new();
    private readonly ManualResetEventSlim _decided = new();
    private readonly ManualResetEventSlim _release = new();
    private readonly HeldContinuations _held = new();
    private readonly RecheckBeforeWriteHarness _graph = new();

    public void Dispose()
    {
        _graph.Dispose();
        _decided.Dispose();
        _release.Dispose();
    }

    /// <summary>
    /// A permission whose operator holds everything. The ask numbered <paramref name="heldAsk"/> says when it has
    /// decided and does not answer until it is released: its caller is waiting on it by then, so the answer is posted.
    /// </summary>
    private WritePermission Permission(int heldAsk = 1)
    {
        var asks = 0;
        return WriteAuthorityStandIn.Permission(_ =>
        {
            if (Interlocked.Increment(ref asks) == heldAsk)
            {
                _decided.Set();
                _release.Wait(TimeSpan.FromSeconds(30));
            }

            return true;
        }, operatorNow: () => AttributeEditorHarness.Operator(AttributeEditorHarness.ServicerSid), revocation: _revocation);
    }

    private WriteAuthority Authority() => Permission().ForTarget(TargetProtection.NotProtected);

    /// <summary>
    /// Starts the call, holds it where it resumes after the ask granted - the decision made, the caller not yet resumed -
    /// marks the circuit revoked, and runs it to its end.
    /// </summary>
    private T RevokedWhileTheGrantWaits<T>(Func<Task<T>> call)
    {
        var running = _held.Start(call);
        _held.RunUntilHeldAfter(_decided, _release);
        _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);
        return _held.RunToEnd(running);
    }

    /// <summary>The refusal an ask on a revoked circuit gives: the first policy's, at the authorization step, found at the re-check.</summary>
    private static void AssertTheRevocationRefusal(WriteRefusal? refusal)
    {
        Assert.NotNull(refusal);
        Assert.Equal(WriteAuthorityStandIn.Denied, refusal.Message);
        Assert.Equal(WriteRefusal.AuthorizationStep, refusal.RefusedAt);
        Assert.True(refusal.AtRecheck);
        Assert.False(refusal.CouldNotBeMade);
    }

    [Fact]
    public void TheSharedSend_SendsNothing()
    {
        var sends = 0;
        var authority = Authority();

        var sent = RevokedWhileTheGrantWaits(() => AuthorizationRecheck.SendAsync(authority, NullLogger.Instance, "a test write",
            () => Task.FromResult(++sends)));

        Assert.Equal(0, sends);
        AssertTheRevocationRefusal(sent.Refusal);
        Assert.Null(authority.ServicedNote);
    }

    // The pooled send's worker is queued, its ask granted, and the circuit is revoked on the worker before it claims the
    // write: nothing is issued. A claim made before the worker was queued would let the write go here.
    [Fact]
    public void TheSharedSendOnThePool_RevokedOnTheQueuedWorkerBeforeItIssues_SendsNothing()
    {
        var sends = 0;
        var askedBeforeTheRevocation = false;
        AuthorizationRecheck.WorkerQueuedBeforeTheClaim.Value = () =>
        {
            askedBeforeTheRevocation = _decided.IsSet;
            _revocation.TryRevoke(CircuitRevocationReason.MembershipChanged);
        };
        try
        {
            _release.Set();
            var sent = _held.RunToEnd(_held.Start(() => AuthorizationRecheck.SendOnPoolAsync(Authority(), NullLogger.Instance, "a test write",
                () => ++sends)));

            Assert.True(askedBeforeTheRevocation);
            Assert.Equal(0, sends);
            AssertTheRevocationRefusal(sent.Refusal);
        }
        finally
        {
            AuthorizationRecheck.WorkerQueuedBeforeTheClaim.Value = null;
        }
    }

    [Fact]
    public void ARiskRemediation_SendsNothing()
    {
        var service = new RiskyUsersService(() => Task.FromResult<GraphTokenClient?>(_graph.GraphClient()));

        var result = RevokedWhileTheGrantWaits(() => service.ApplyActionAsync("user-1", RiskyUserAction.Dismiss, Authority()));

        Assert.Empty(_graph.Graph.Requests);
        Assert.False(result.Success);
        AssertTheRevocationRefusal(result.RecheckRefusal);
    }

    [Fact]
    public void AnIntuneRetire_SendsNothing()
    {
        var service = new IntuneDeviceService(() => Task.FromResult<GraphTokenClient?>(_graph.GraphClient()));

        var result = RevokedWhileTheGrantWaits(() => service.RetireDeviceAsync("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", Authority()));

        Assert.Empty(_graph.Graph.Requests);
        Assert.False(result.Success);
        AssertTheRevocationRefusal(result.RecheckRefusal);
    }

    [Fact]
    public void AnMfaMethodDelete_SendsNothing()
    {
        const string target = "jo.doe@contoso.com";
        const string listMethods = $"GET /users/{target}/authentication/methods";
        _graph.Graph[listMethods] = (HttpStatusCode.OK,
            """{"value":[{"@odata.type":"#microsoft.graph.emailAuthenticationMethod","id":"m3","emailAddress":"jo@contoso.com"}]}""");
        _graph.Graph[$"DELETE /users/{target}/authentication/emailMethods/m3"] = (HttpStatusCode.NoContent, "");
        var service = new MfaResetService(NullLogger<MfaResetService>.Instance, _graph.GraphClientsFor("MfaReset"));

        var result = RevokedWhileTheGrantWaits(() => service.ResetAllMethodsAsync(target, Authority()));

        Assert.Equal([listMethods], _graph.Graph.Requests);
        Assert.True(result.RefusedBeforeAnyDelete);
        Assert.Equal(0, result.DeletesSent);
        AssertTheRevocationRefusal(result.RecheckRefusal);
    }

    // A protected user's first method is deleted under the servicer grant; the circuit is revoked after the second
    // delete's ask granted and before that delete is issued. The second delete is not sent, and the reset's result keeps
    // the grant the first one went under: its row names what authorised the method that was removed.
    [Fact]
    public void AnMfaResetStoppedByARevocationAtItsSecondDelete_KeepsTheGrantItsFirstDeleteWentUnder()
    {
        const string target = "jo.doe@contoso.com";
        const string listMethods = $"GET /users/{target}/authentication/methods";
        const string deleteThePhone = $"DELETE /users/{target}/authentication/phoneMethods/m1";
        _graph.Graph[listMethods] = (HttpStatusCode.OK, """
            {"value":[
              {"@odata.type":"#microsoft.graph.phoneAuthenticationMethod","id":"m1","phoneNumber":"+1 555 0100","phoneType":"mobile"},
              {"@odata.type":"#microsoft.graph.emailAuthenticationMethod","id":"m3","emailAddress":"jo@contoso.com"}]}
            """);
        _graph.Graph[deleteThePhone] = (HttpStatusCode.NoContent, "");
        _graph.Graph[$"DELETE /users/{target}/authentication/emailMethods/m3"] = (HttpStatusCode.NoContent, "");
        var service = new MfaResetService(NullLogger<MfaResetService>.Instance, _graph.GraphClientsFor("MfaReset"));

        using var editor = new AttributeEditorHarness();
        editor.GrantServicer();
        var authority = Permission(heldAsk: 2).ForTarget(TargetProtection.Protected(editor.Servicers, "ADAttributeEditor",
            ["User: protected for the test"], null, new WriteRefusal("protected", "ProtectedPrincipalCheck")));

        var result = RevokedWhileTheGrantWaits(() => service.ResetAllMethodsAsync(target, authority));

        Assert.Equal([listMethods, deleteThePhone], _graph.Graph.Requests);
        Assert.True(result.StoppedPartWay);
        AssertTheRevocationRefusal(result.RecheckRefusal);
        Assert.NotNull(result.ServicedNote);
        Assert.EndsWith($"authorised by {AttributeEditorHarness.ServicerSid}", result.ServicedNote, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAttributeWrite_SendsNothing()
    {
        using var h = new AttributeEditorHarness();
        var alex = h.Ad.AddAlex();

        var result = RevokedWhileTheGrantWaits(() => h.Service.SaveAsync(
            AttributeEditorHarness.PrincipalFor(alex), new() { ["title"] = "Lead Analyst" }, "EXAMPLE\\operator", "10.0.0.5", "CHG0500",
            AttributeEditorHarness.Operator(), Permission()));

        Assert.DoesNotContain(h.Ad.Calls, call => call.StartsWith("Set-ADUser|", StringComparison.Ordinal));
        Assert.False(result.Success);
        AssertTheRevocationRefusal(result.RecheckRefusal);
    }

    [Fact]
    public void AnUnblock_SendsNothing()
    {
        using var exchange = new MigrationStubExchange();
        var service = new BlockedSenderService(exchange.Pool(), null!, NullLogger<BlockedSenderService>.Instance, exchange.Trace);

        var refused = Assert.Throws<BlockedSenderUnblockRefusedException>(() =>
            RevokedWhileTheGrantWaits(() => service.UnblockSenderAsync("spam@fabrikam.test", "", Authority())));

        Assert.DoesNotContain(exchange.CallList(), call => call.StartsWith("Remove-BlockedSenderAddress", StringComparison.Ordinal));
        AssertTheRevocationRefusal(refused.Refusal);
    }
}
