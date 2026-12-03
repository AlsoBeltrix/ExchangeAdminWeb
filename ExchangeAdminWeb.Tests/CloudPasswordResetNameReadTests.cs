using System.Net;
using System.Security.Claims;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The re-check before the password write, for an operator whose account SID reads and whose name throws: what the
/// administrator is told is decided by the re-check's answer alone. A refusal sends nothing and is told as a refusal, never
/// as a write sent whose answer was lost; a grant sends the write.
/// </summary>
/// <remarks>
/// The real service over <see cref="CloudPasswordResetHarness"/>'s stand-in Graph. Nothing here reaches a directory,
/// Graph or Secret Server.
/// </remarks>
public class CloudPasswordResetNameReadTests
{
    private const string ObjectId = "0f0f0f0f-1111-4222-8333-444444444444";

    /// <summary>A signed-in identity whose account SID reads and whose name throws, as a Windows identity's name lookup can.</summary>
    private sealed class NameThrowingIdentity() : ClaimsIdentity(
        [new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid)], "Negotiate")
    {
        public override string? Name => throw new InvalidOperationException("the account's name could not be looked up");
    }

    private static WriteAuthority Authority(bool holds, Func<ClaimsPrincipal> operatorNow) =>
        WriteAuthorityStandIn.Permission(_ => holds, operatorNow: operatorNow).ForTarget(TargetProtection.NotProtected);

    private static ClaimsPrincipal Throwing() => new(new NameThrowingIdentity());

    [Fact]
    public async Task A_refused_recheck_with_a_name_that_throws_is_told_as_the_refusal_and_sends_nothing()
    {
        using var h = new CloudPasswordResetHarness(new StandInForest("one.example.test"), standInGraph: true);
        using var named = new CloudPasswordResetHarness(new StandInForest("one.example.test"), standInGraph: true);

        var outcome = await h.Service.ResetPasswordAsync(ObjectId, true, Authority(false, Throwing));
        var asBefore = await named.Service.ResetPasswordAsync(ObjectId, true, Authority(false, WriteAuthorityStandIn.Operator));

        Assert.Equal(CloudPasswordResetRefusal.PermissionDenied, asBefore.Refusal);
        Assert.Equal(asBefore.Refusal, outcome.Refusal);
        Assert.Equal(asBefore.Message, outcome.Message);
        Assert.Equal(asBefore.RecheckRefusal, outcome.RecheckRefusal);
        Assert.DoesNotContain("no response came back", outcome.Message, StringComparison.Ordinal);
        Assert.False(outcome.Success);
        Assert.Null(outcome.Password);
        Assert.DoesNotContain(h.Graph.Requests, r => r.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task A_granted_recheck_with_a_name_that_throws_sends_the_write()
    {
        using var h = new CloudPasswordResetHarness(new StandInForest("one.example.test"), standInGraph: true);
        h.Graph.Respond = _ => new HttpResponseMessage(HttpStatusCode.NoContent);

        var outcome = await h.Service.ResetPasswordAsync(ObjectId, true, Authority(true, Throwing));

        Assert.True(outcome.Success);
        Assert.Equal(CloudPasswordResetRefusal.None, outcome.Refusal);
        Assert.False(string.IsNullOrEmpty(outcome.Password));
        Assert.Single(h.Graph.Requests, r => r.Method == HttpMethod.Patch);
    }
}
