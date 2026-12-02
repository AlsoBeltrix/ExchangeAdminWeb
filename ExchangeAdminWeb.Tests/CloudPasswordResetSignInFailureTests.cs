using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A Graph sign-in that fails once the client is built is said as that - Graph sign-in failed, nothing was sent - not
/// as a configuration or credential problem, for the password write and the employee-ID save alike; the failure stays in
/// the diagnostic log.
/// </summary>
/// <remarks>The service over a stand-in Graph whose token endpoint answers 503. Nothing here reaches Entra.</remarks>
public class CloudPasswordResetSignInFailureTests
{
    private const string ObjectId = "0f0f0f0f-1111-4222-8333-444444444444";

    [Fact]
    public async Task A_failed_sign_in_before_the_password_write_says_so_and_sends_nothing()
    {
        using var h = new CloudPasswordResetHarness(new StandInForest("one.example.test"), standInGraph: true);
        h.Graph.TokenUnavailable = true;

        var outcome = await h.Service.ResetPasswordAsync(ObjectId, forceChangeAtNextSignIn: true, h.Allowing());

        Assert.False(outcome.Success);
        Assert.Equal(CloudPasswordResetRefusal.GraphReadFailed, outcome.Refusal);
        Assert.Equal("Graph sign-in failed, so the password change was not sent. No change was made.", outcome.Message);
        Assert.Empty(h.Graph.Requests);
        Assert.Contains(h.Log.Entries, entry => entry.Level == LogLevel.Error
            && entry.Message.Contains("Graph sign-in for the password write", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_sign_in_before_the_employee_id_save_says_so_and_sends_nothing()
    {
        using var h = new CloudPasswordResetHarness(new StandInForest("one.example.test"));
        h.Graph.TokenUnavailable = true;

        var save = await h.Service.SendEmployeeIdAsync(h.GraphClient(), ObjectId, "0001234", h.Allowing());

        Assert.Equal(EmployeeIdFillOutcome.WriteRejected, save.Outcome);
        Assert.Equal("The employee ID was not saved: Graph sign-in failed, so nothing was sent.", save.Message);
        Assert.Empty(h.Graph.Requests);
        Assert.Contains(h.Log.Entries, entry => entry.Level == LogLevel.Error
            && entry.Message.Contains("Graph sign-in for the employee ID save", StringComparison.Ordinal));
    }
}
