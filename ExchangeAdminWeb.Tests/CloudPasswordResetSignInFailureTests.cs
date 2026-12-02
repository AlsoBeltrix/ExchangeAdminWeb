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
        Assert.Equal("Graph sign-in failed, so the password change was not sent. The password was not changed.", outcome.Message);
        Assert.Empty(h.Graph.Requests);
        Assert.Contains(h.Log.Entries, entry => entry.Level == LogLevel.Error
            && entry.Message.Contains("Graph sign-in for the password write", StringComparison.Ordinal));
    }

    // The employee ID is saved, then the password step's sign-in fails: the result, the reset's record and its alert say
    // the password was not changed AND that the number was saved - never "no change was made".
    [Fact]
    public void A_failed_sign_in_after_a_saved_employee_id_says_what_became_of_both()
    {
        var forest = new StandInForest("one.example.test", "two.example.test");
        forest.Add("two.example.test", "jdoe", "0001234", "Jo.Doe@Example.Test", "Jo Doe");
        using var run = new CloudPasswordResetPageRun(forest);
        run.SaveAnswer = () =>
        {
            // Saved; every later sign-in fails.
            run.Backend.Graph.TokenUnavailable = true;
            return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
        };

        run.Preflight();
        run.Confirm();

        const string NotChanged = "Graph sign-in failed, so the password change was not sent. The password was not changed.";
        const string Saved = "The employee ID 0001234 was saved on the account.";
        Assert.Null(run.WrittenPassword);
        Assert.False(run.ResultSuccess);
        Assert.Equal($"{NotChanged} {Saved}", run.ResultMessage);

        var reset = Assert.Single(run.AuditRows(), row => row.GetProperty("action").GetString() == "CloudPasswordReset_Execute");
        Assert.Equal($"{NotChanged} {Saved}", reset.GetProperty("error").GetString());
        Assert.DoesNotContain("No change was made", run.AuditText(), StringComparison.Ordinal);

        var alert = Assert.Single(run.AdminAlerts("Cloud password reset"));
        Assert.Equal($"{NotChanged} {Saved}", alert.Details["Result"]);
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
