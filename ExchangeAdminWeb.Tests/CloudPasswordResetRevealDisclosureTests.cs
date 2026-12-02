using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A revealed password is put on the page only for the account that asked for it: once Entra has accepted the password
/// write, the reset's permission - with the reveal permission - is asked once more, bound to the account of the reset's
/// first ask, before the password is shown. A changed account, a revoked circuit or a withdrawn reveal grant refuses: the
/// password is dropped and never shown, and the result, the record and the alert say the password WAS changed, could not
/// be shown, and that the reset must be run again.
/// </summary>
/// <remarks>
/// Driven through the compiled page's handlers over <see cref="CloudPasswordResetPageRun"/>. Nobody answers to the
/// account's name in the stand-in forest, so the reset reveals. Nothing here reaches a directory, Graph, Secret Server or
/// a mail server.
/// </remarks>
public class CloudPasswordResetRevealDisclosureTests
{
    private const string ResetAlert = "Cloud password reset";

    private static CloudPasswordResetPageRun RevealingRun() =>
        new(new StandInForest("one.example.test", "two.example.test")) { CanSeePasswords = true };

    private static string? Text(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Runs <paramref name="whileEntraAnswers"/> as Entra receives the password write, before it answers.</summary>
    private static void WhileThePasswordIsWritten(CloudPasswordResetPageRun run, Action whileEntraAnswers)
    {
        var answer = run.Backend.Graph.Respond;
        run.Backend.Graph.Respond = request =>
        {
            if (request.Method == HttpMethod.Patch && request.Body?.Contains("passwordProfile", StringComparison.Ordinal) == true)
                whileEntraAnswers();
            return answer!(request);
        };
    }

    private static void AssertNotShown(CloudPasswordResetPageRun run)
    {
        var written = run.WrittenPassword;
        Assert.NotNull(written);
        Assert.Null(run.RevealedPassword);
        Assert.Empty(run.OwnerMails);

        Assert.False(run.ResultSuccess);
        Assert.StartsWith($"The password for {CloudPasswordResetPageRun.AccountUpn} was changed but could not be shown: ",
            run.ResultMessage, StringComparison.Ordinal);
        Assert.EndsWith("It has been discarded and nobody knows it. Run the reset again.", run.ResultMessage, StringComparison.Ordinal);

        var shown = run.RenderedText();
        Assert.DoesNotContain(written!, shown, StringComparison.Ordinal);
        Assert.Contains("was changed but could not be shown", shown, StringComparison.Ordinal);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_DeliveryFailed", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("RevealRefused", Text(row, "passwordDelivery"));
        Assert.False(row.GetProperty("revealUsed").GetBoolean());
        Assert.DoesNotContain(written!, run.AuditText(), StringComparison.Ordinal);

        var alert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.False(alert.Success);
        Assert.Equal("RevealRefused", alert.Details["Delivery"]);
        Assert.Equal("No", alert.Details["Password revealed to operator"]);
    }

    [Fact]
    public void The_account_changed_while_Entra_answered_is_not_shown_the_password()
    {
        using var run = RevealingRun();
        run.Preflight();
        WhileThePasswordIsWritten(run, () => run.CurrentOperator = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, @"CONTOSO\someone-else"), new Claim(ClaimTypes.PrimarySid, "S-1-5-21-1000-2000-3000-1999")],
            "Negotiate")));

        run.Confirm();

        AssertNotShown(run);
        Assert.Contains(AuthorizationRecheck.AccountChanged.TrimEnd('.'), run.ResultMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_circuit_revoked_while_Entra_answered_is_not_shown_the_password()
    {
        using var run = RevealingRun();
        run.Preflight();
        WhileThePasswordIsWritten(run, () =>
            run.Revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged));

        run.Confirm();

        AssertNotShown(run);
        Assert.Equal("PermissionDenied", Text(Assert.Single(run.AuditRows()), "refusalReason"));
    }

    [Fact]
    public void A_reveal_grant_withdrawn_while_Entra_answered_does_not_show_the_password()
    {
        // The page's reveal ask and the service's ask before the write hold; the ask at disclosure does not.
        using var run = RevealingRun();
        run.RevealChecksAllowed = 2;
        run.Preflight();

        run.Confirm();

        AssertNotShown(run);
        Assert.Equal("DestinationNoEmployeeId", Text(Assert.Single(run.AuditRows()), "refusalReason"));
    }

    [Fact]
    public void A_reveal_held_throughout_is_shown_once()
    {
        using var run = RevealingRun();
        run.Preflight();

        run.Confirm();

        Assert.True(run.ResultSuccess, run.ResultMessage);
        Assert.NotNull(run.WrittenPassword);
        Assert.Equal(run.WrittenPassword, run.RevealedPassword);
        Assert.Contains(run.WrittenPassword!, run.RenderedText(), StringComparison.Ordinal);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Revealed", Text(row, "action"));
        Assert.Equal("Revealed", Text(row, "passwordDelivery"));
    }
}
