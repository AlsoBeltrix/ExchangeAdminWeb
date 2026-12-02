using System.Net;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A logging provider that throws cannot change what became of a write: the line written once the outcome is known - a
/// password write or an employee-ID save that was answered, lost or accepted - decides nothing, so an outcome that may
/// have been applied stays not known, and a password Entra accepted is still handed back for delivery.
/// </summary>
/// <remarks>
/// The real service over <see cref="CloudPasswordResetHarness"/>'s stand-in Graph, its logger throwing on the lines the
/// service writes after the send. Nothing here reaches a directory, Graph or Secret Server.
/// </remarks>
public class CloudPasswordResetThrowingLoggerTests
{
    private const string ObjectId = "0f0f0f0f-1111-4222-8333-444444444444";

    private static CloudPasswordResetHarness Harness(Func<HttpResponseMessage> answer)
    {
        var h = new CloudPasswordResetHarness(new StandInForest("one.example.test"), standInGraph: true);
        h.Graph.Respond = _ => answer();
        // Every line written once the write's outcome is known throws, as a failing provider does.
        h.Log.ThrowsOn = message => message.Contains("UNKNOWN", StringComparison.Ordinal)
            || message.Contains("accepted by Entra", StringComparison.Ordinal)
            || message.Contains("saved on", StringComparison.Ordinal);
        return h;
    }

    private static HttpResponseMessage Lost() =>
        throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing.");

    [Fact]
    public async Task A_password_write_answered_with_a_gateway_time_out_stays_not_known()
    {
        using var h = Harness(() => new HttpResponseMessage(HttpStatusCode.GatewayTimeout));

        var outcome = await h.Service.ResetPasswordAsync(ObjectId, true, h.Allowing());

        Assert.Equal(CloudPasswordResetRefusal.WriteIndeterminate, outcome.Refusal);
        Assert.Contains(h.Log.Entries, e => e.Message.Contains("UNKNOWN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_password_write_whose_answer_was_lost_stays_not_known()
    {
        using var h = Harness(Lost);

        var outcome = await h.Service.ResetPasswordAsync(ObjectId, true, h.Allowing());

        Assert.Equal(CloudPasswordResetRefusal.WriteIndeterminate, outcome.Refusal);
    }

    [Fact]
    public async Task A_password_write_Entra_accepted_still_hands_back_its_password()
    {
        using var h = Harness(() => new HttpResponseMessage(HttpStatusCode.NoContent));

        var outcome = await h.Service.ResetPasswordAsync(ObjectId, true, h.Allowing());

        Assert.True(outcome.Success);
        Assert.False(string.IsNullOrEmpty(outcome.Password));
        Assert.Contains(h.Log.Entries, e => e.Message.Contains("accepted by Entra", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_employee_id_save_answered_with_a_gateway_time_out_stays_not_known()
    {
        using var h = Harness(() => new HttpResponseMessage(HttpStatusCode.GatewayTimeout));

        var save = await h.Service.SendEmployeeIdAsync(h.GraphClient(), ObjectId, "0001234", h.Allowing());

        Assert.Equal(EmployeeIdFillOutcome.WriteIndeterminate, save.Outcome);
    }

    [Fact]
    public async Task An_employee_id_save_whose_answer_was_lost_stays_not_known()
    {
        using var h = Harness(Lost);

        var save = await h.Service.SendEmployeeIdAsync(h.GraphClient(), ObjectId, "0001234", h.Allowing());

        Assert.Equal(EmployeeIdFillOutcome.WriteIndeterminate, save.Outcome);
    }

    [Fact]
    public async Task An_employee_id_save_Entra_accepted_stays_written()
    {
        using var h = Harness(() => new HttpResponseMessage(HttpStatusCode.NoContent));

        var save = await h.Service.SendEmployeeIdAsync(h.GraphClient(), ObjectId, "0001234", h.Allowing());

        Assert.Equal(EmployeeIdFillOutcome.Written, save.Outcome);
    }
}
