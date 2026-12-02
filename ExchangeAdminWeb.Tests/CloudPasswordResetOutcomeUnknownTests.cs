using System.Net;
using System.Text.Json;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// An answer the shared Graph rule calls outcome-unknown - a gateway time-out among them - is never "not saved" or "no
/// change was made": the employee-ID save is not confirmed, in the banner, its own audit row and alert, and the record
/// of a reset then refused at the password write; and a password write so answered is a reset whose outcome is unknown.
/// </summary>
/// <remarks>
/// Driven through the compiled page's handlers over <see cref="CloudPasswordResetPageRun"/>. Nothing here reaches a
/// directory, Graph, Secret Server or a mail server.
/// </remarks>
public class CloudPasswordResetOutcomeUnknownTests
{
    private const string Number = "0001234";
    private const string SaveNotKnown =
        "The employee ID was sent to Entra ID and its answer (504) does not say whether it was saved: check the account's employee ID.";

    /// <summary>Two domains; the owner the account's name points to, and its number, in the second.</summary>
    private static StandInForest Forest()
    {
        var forest = new StandInForest("one.example.test", "two.example.test");
        forest.Add("two.example.test", "jdoe", Number, "Jo.Doe@Example.Test", "Jo Doe");
        return forest;
    }

    private static string? Text(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [Fact]
    public void A_save_answered_with_a_gateway_time_out_and_then_a_refused_password_write_is_not_confirmed_everywhere()
    {
        using var run = new CloudPasswordResetPageRun(Forest())
        {
            ResetChecksAllowed = 2,
            SaveAnswer = () => new HttpResponseMessage(HttpStatusCode.GatewayTimeout),
        };

        run.Preflight();
        run.Confirm();

        Assert.Single(run.Writes);
        Assert.Null(run.WrittenPassword);
        Assert.False(run.ResultSuccess);
        Assert.EndsWith(SaveNotKnown, run.ResultMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("was not saved", run.ResultMessage, StringComparison.Ordinal);

        Assert.Collection(run.AuditRows(),
            save =>
            {
                Assert.Equal("CloudPasswordReset_EmployeeIdSet", Text(save, "action"));
                Assert.Equal("Undetermined", Text(save, "result"));
                Assert.Equal("WriteIndeterminate", Text(save, "employeeIdFill"));
                Assert.Equal(SaveNotKnown, Text(save, "error"));
            },
            refused =>
            {
                Assert.Equal("CloudPasswordReset_Execute", Text(refused, "action"));
                Assert.Equal("WriteIndeterminate", Text(refused, "employeeIdFill"));
                Assert.EndsWith(SaveNotKnown, Text(refused, "error"), StringComparison.Ordinal);
            });

        var saveAlert = Assert.Single(run.AdminAlerts("Cloud password reset: employee ID"));
        Assert.False(saveAlert.Success);
        Assert.Equal("WriteIndeterminate", saveAlert.Details["Outcome"]);
        Assert.Equal(SaveNotKnown, saveAlert.Details["Result"]);
        AssertMailedAsNotConfirmed(run, "Cloud password reset: employee ID");
    }

    // The mail of a write whose outcome is not known says NOT CONFIRMED, never FAILED.
    private static void AssertMailedAsNotConfirmed(CloudPasswordResetPageRun run, string action)
    {
        var mail = Assert.Single(run.AdminMails(action));
        Assert.Contains("NOT CONFIRMED", mail.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("FAILED", mail.Subject, StringComparison.Ordinal);
    }

    [Fact]
    public void A_password_write_answered_with_a_gateway_time_out_is_a_reset_whose_outcome_is_unknown()
    {
        using var run = new CloudPasswordResetPageRun(Forest()) { AccountEmployeeId = Number };
        run.Preflight();

        var answer = run.Backend.Graph.Respond;
        run.Backend.Graph.Respond = request =>
            request.Method == HttpMethod.Patch && request.Body?.Contains("passwordProfile", StringComparison.Ordinal) == true
                ? new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
                : answer!(request);

        run.Confirm();

        Assert.NotNull(run.WrittenPassword);
        Assert.Empty(run.OwnerMails);
        Assert.False(run.ResultSuccess);
        Assert.StartsWith("The password change was sent to Entra ID and its answer (504) does not say whether it applied.",
            run.ResultMessage, StringComparison.Ordinal);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("Indeterminate", Text(row, "passwordDelivery"));
        Assert.Equal("WriteIndeterminate", Text(row, "refusalReason"));
        Assert.Equal("Undetermined", Text(row, "result"));
        AssertMailedAsNotConfirmed(run, "Cloud password reset");
    }
}
