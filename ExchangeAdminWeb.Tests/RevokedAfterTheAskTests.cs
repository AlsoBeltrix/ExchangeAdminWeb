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
    private readonly ManualResetEventSlim _granted = new();
    private readonly HeldContinuations _held = new();
    private readonly RecheckBeforeWriteHarness _graph = new();

    public void Dispose()
    {
        _graph.Dispose();
        _granted.Dispose();
    }

    /// <summary>A permission whose operator holds everything, and that says when the ask has been answered.</summary>
    private WritePermission Permission() => WriteAuthorityStandIn.Permission(_ =>
    {
        _granted.Set();
        return true;
    }, revocation: _revocation);

    private WriteAuthority Authority() => Permission().ForTarget(TargetProtection.NotProtected);

    /// <summary>Starts the call, holds it where it resumes after the ask granted, marks the circuit revoked, and runs it to its end.</summary>
    private T RevokedWhileTheGrantWaits<T>(Func<Task<T>> call)
    {
        var running = _held.Start(call);
        _held.RunUntilHeldAfter(_granted);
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

    [Fact]
    public void TheSharedSendOnThePool_SendsNothing()
    {
        var sends = 0;

        var sent = RevokedWhileTheGrantWaits(() => AuthorizationRecheck.SendOnPoolAsync(Authority(), NullLogger.Instance, "a test write",
            () => ++sends));

        Assert.Equal(0, sends);
        AssertTheRevocationRefusal(sent.Refusal);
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
