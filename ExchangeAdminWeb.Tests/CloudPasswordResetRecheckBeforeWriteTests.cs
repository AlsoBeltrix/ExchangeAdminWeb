using System.Text.Json;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Each Cloud Password Reset write - the employee-ID save and the password write - asks the operator's permission again
/// as the last thing the service awaits before the request, with its Graph client and token in hand. An operator whose
/// permission goes after the page's own ask and the protection check sends nothing more to Entra; one whose permission
/// cannot be read at that moment is refused in the shared piece's words; and a refusal after the save is a reset stopped
/// part-way, which says the number was saved and the password was not reset.
/// </summary>
/// <remarks>
/// Driven through the compiled page's handlers over <see cref="CloudPasswordResetPageRun"/>: the real service, a stand-in
/// forest, a stand-in Graph, the real audit writer and a recording mail service. Nothing here reaches a directory, Graph,
/// Secret Server or a mail server.
/// </remarks>
public class CloudPasswordResetRecheckBeforeWriteTests
{
    private const string DomainA = "one.example.test";
    private const string DomainB = "two.example.test";
    private const string Number = "0001234";
    private const string ResetDenied = "You are not authorized to reset cloud passwords.";
    private const string RevealDenied =
        "The password could not be delivered to an owner, and you do not hold the permission to see it on screen.";
    private const string SaveAlert = "Cloud password reset: employee ID";
    private const string ResetAlert = "Cloud password reset";

    /// <summary>Two domains; the owner the account's name points to, and its number, in the second.</summary>
    private static StandInForest Forest()
    {
        var forest = new StandInForest(DomainA, DomainB);
        forest.Add(DomainB, "jdoe", Number, "Jo.Doe@Example.Test", "Jo Doe");
        return forest;
    }

    /// <summary>A run whose account carries its number already, so the password write is the only write.</summary>
    private static CloudPasswordResetPageRun PasswordOnly() => new(Forest()) { AccountEmployeeId = Number };

    private static string? Text(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void AssertRefusedAtTheRecheck(JsonElement row)
    {
        Assert.Equal("Authorization", Text(row, "refusedAt"));
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        Assert.True(row.GetProperty(WriteRefusal.AtRecheckKey).GetBoolean());
    }

    // ----- the page's own first ask -----

    // The page opened under another account and the reset refused at its first ask: the refusal row and the alert name the
    // account the ask read, not the page-load account; and one that read no usable account says Unknown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_refusal_at_the_first_ask_is_recorded_and_alerted_under_the_account_the_ask_read(bool readNoAccount)
    {
        using var run = PasswordOnly();
        run.Preflight();
        RecheckBeforeWriteHarness.SetField(run.Page, "currentUser", @"CONTOSO\opened-the-page");
        if (readNoAccount)
        {
            run.CurrentOperator = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, @"CONTOSO\no-account-sid")], "Negotiate"));
        }
        else
        {
            run.ResetChecksAllowed = 0;
        }

        run.Confirm();

        Assert.Empty(run.Writes);
        Assert.False(run.ResultSuccess);
        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal(readNoAccount ? "Unknown" : "operator", Text(row, "user"));

        var alert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.Equal(readNoAccount ? "Unknown" : @"CONTOSO\operator", alert.Details["Performed by"]);
        var mail = Assert.Single(run.AdminMails(ResetAlert));
        Assert.DoesNotContain("opened-the-page", mail.Body, StringComparison.Ordinal);
    }

    // With no circuit address, the page opened under one account with its cached address and the reset clicked under
    // another and refused at its first ask: the row and the alert carry the clicker's own cached address; and when the ask
    // read no account, not the page-opener's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_refusal_at_the_first_ask_carries_the_address_of_the_account_it_names(bool readNoAccount)
    {
        var opener = $@"CONTOSO\opener-{Guid.NewGuid():N}";
        var clicker = $@"CONTOSO\clicker-{Guid.NewGuid():N}";
        using var run = PasswordOnly();
        run.Preflight();
        run.ClientInfo.IpAddress = "Unknown";
        run.ClientInfo.StoreForUser(opener, "10.0.0.7", "agent");
        run.ClientInfo.StoreForUser(clicker, "10.0.0.8", "agent");
        RecheckBeforeWriteHarness.SetField(run.Page, "currentUser", opener);
        RecheckBeforeWriteHarness.SetField(run.Page, "clientIpAddress", "10.0.0.7");
        run.CurrentOperator = readNoAccount
            ? new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, clicker)], "Negotiate"))
            : RecheckBeforeWriteHarness.SignedIn(clicker, "S-1-5-21-1000-2000-3000-4004");
        run.ResetChecksAllowed = 0;

        run.Confirm();

        Assert.Empty(run.Writes);
        var expected = readNoAccount ? "Unknown" : "10.0.0.8";
        var row = Assert.Single(run.AuditRows());
        Assert.Equal(expected, Text(row, "ip"));
        var alert = Assert.Single(NSubstitute.SubstituteExtensions.ReceivedCalls(run.Email), call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)
            && Equals(call.GetArguments()[2], ResetAlert));
        Assert.Equal(expected, alert.GetArguments()[1]);
    }

    // ----- every row and alert of a reset names the account its first ask read, with that account's address -----

    /// <summary>The page opened under one account, the circuit holding another now, as <see cref="ClickActorCases"/> sets them.</summary>
    private static void OpenedByAnotherAccount(CloudPasswordResetPageRun run, bool noCircuitAddress = false) =>
        ClickActorCases.OpenedByAnotherAccount(run.ClientInfo, run.Page, noCircuitAddress,
            () => run.CurrentOperator = RecheckBeforeWriteHarness.SignedIn(ClickActorCases.Clicker, ClickActorCases.ClickerSid));

    /// <summary>Every row and administrator alert names the account and carries the address, and every alert's details say who performed it.</summary>
    private static void AssertEveryRecordNames(CloudPasswordResetPageRun run, string? account, string address)
    {
        ClickActorCases.AssertEveryRecordNames(run.AuditRows(), run.Email, account, address);
        var alerts = run.AdminAlerts(ResetAlert).Concat(run.AdminAlerts(SaveAlert)).ToList();
        Assert.NotEmpty(alerts);
        foreach (var alert in alerts)
            Assert.Equal(account ?? "Unknown", alert.Details["Performed by"]);
    }

    // The page opened under one account and the reset - the employee-ID save and the password write - clicked under
    // another, who is allowed: every row and both alerts name the account that clicked, with the circuit's address.
    [Fact]
    public void An_allowed_reset_clicked_under_another_account_is_recorded_and_alerted_under_the_account_that_clicked()
    {
        using var run = new CloudPasswordResetPageRun(Forest());
        run.Preflight();
        OpenedByAnotherAccount(run);

        run.Confirm();

        Assert.True(run.ResultSuccess, run.ResultMessage);
        Assert.Equal(2, run.Writes.Count);
        Assert.Single(run.AdminAlerts(SaveAlert));
        AssertEveryRecordNames(run, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account with an address of its own: an allowed reset carries the address of the
    // account that clicked, never the page-opener's.
    [Fact]
    public void An_allowed_reset_with_no_circuit_address_carries_the_address_of_the_account_that_clicked()
    {
        using var run = new CloudPasswordResetPageRun(Forest());
        run.Preflight();
        OpenedByAnotherAccount(run, noCircuitAddress: true);

        run.Confirm();

        Assert.True(run.ResultSuccess, run.ResultMessage);
        AssertEveryRecordNames(run, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // The service's ask before the password write refuses after the circuit came to hold yet another account, or was
    // marked revoked: the refusal is recorded and alerted under the account that clicked, with its address.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_refusal_at_the_services_ask_after_the_account_changed_again_is_recorded_under_the_account_that_clicked(bool byRevokingTheCircuit)
    {
        using var run = PasswordOnly();
        run.Preflight();
        OpenedByAnotherAccount(run, noCircuitAddress: true);
        var answer = run.Backend.Graph.Respond;
        run.Backend.Graph.Respond = request =>
        {
            // The confirm's re-read of the account, after the page's ask and the protection check.
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath.StartsWith("/v1.0/users/", StringComparison.Ordinal))
            {
                if (byRevokingTheCircuit)
                    run.Revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged);
                else
                    run.CurrentOperator = RecheckBeforeWriteHarness.SignedIn(ClickActorCases.Other, ClickActorCases.OtherSid);
            }

            return answer!(request);
        };

        run.Confirm();

        Assert.Empty(run.Writes);
        Assert.False(run.ResultSuccess);
        var row = Assert.Single(run.AuditRows());
        Assert.Equal(byRevokingTheCircuit ? "Authorization" : WriteRefusal.AccountChangedStep, Text(row, "refusedAt"));
        AssertEveryRecordNames(run, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the reset is made as it would have been, nothing escapes the
    // handler, and its rows and alerts name no account rather than the page-opener.
    [Fact]
    public void An_account_whose_name_throws_resets_as_it_would_have_and_names_no_account()
    {
        using var run = new CloudPasswordResetPageRun(Forest());
        run.Preflight();
        OpenedByAnotherAccount(run);
        run.CurrentOperator = RecheckBeforeWriteHarness.SignedInWithANameThatThrows(ClickActorCases.ClickerSid);

        run.Confirm();

        Assert.True(run.ResultSuccess, run.ResultMessage);
        Assert.Equal(2, run.Writes.Count);
        AssertEveryRecordNames(run, null, ClickActorCases.CircuitAddress);
    }

    // ----- the password write, the only write of the click -----

    [Fact]
    public void Permission_withdrawn_after_the_protection_check_sends_no_password_and_records_the_refusal()
    {
        using var run = PasswordOnly();
        run.ResetChecksAllowed = 1;

        run.Preflight();
        run.Confirm();

        // The page's own ask passed, the account was checked, and the service's ask before the write refused.
        Assert.NotEmpty(run.Protection.Asked);
        Assert.Equal(2, run.ResetChecks);
        Assert.Empty(run.Writes);
        Assert.Null(run.RevealedPassword);
        Assert.Empty(run.OwnerMails);

        Assert.False(run.ResultSuccess);
        Assert.Equal(ResetDenied, run.ResultMessage);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("PermissionDenied", Text(row, "refusalReason"));
        Assert.Equal("NotAttempted", Text(row, "passwordDelivery"));
        Assert.Equal(ResetDenied, Text(row, "error"));
        AssertRefusedAtTheRecheck(row);

        var alert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.False(alert.Success);
        Assert.Equal("PermissionDenied", alert.Details["Refused because"]);
    }

    [Fact]
    public void A_permission_that_cannot_be_read_before_the_password_write_is_refused_as_unreadable_and_sends_nothing()
    {
        using var run = PasswordOnly();
        run.ResetChecksReadable = 1;

        run.Preflight();
        run.Confirm();

        Assert.Equal(2, run.ResetChecks);
        Assert.Empty(run.Writes);
        Assert.Empty(run.OwnerMails);
        Assert.False(run.ResultSuccess);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, run.ResultMessage);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        Assert.Equal("PermissionUnreadable", Text(row, "refusalReason"));
        AssertRefusedAtTheRecheck(row);

        var alert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.Equal("PermissionUnreadable", alert.Details["Refused because"]);
    }

    [Fact]
    public void The_circuit_marked_revoked_after_the_protection_check_sends_no_password_while_the_operator_still_holds_the_permission()
    {
        // The operator and the policy still pass; only the circuit's own revocation mark is set, once the confirm has
        // re-read the account - after the page's ask and the protection check. A page or service reading another
        // CircuitRevocation than the circuit's would send the write.
        using var run = PasswordOnly();
        run.Preflight();

        var answer = run.Backend.Graph.Respond;
        run.Backend.Graph.Respond = request =>
        {
            if (request.Method == HttpMethod.Get && request.Uri.AbsolutePath.StartsWith("/v1.0/users/", StringComparison.Ordinal))
                run.Revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged);
            return answer!(request);
        };

        run.Confirm();

        Assert.NotEmpty(run.Protection.Asked);
        Assert.Empty(run.Writes);
        Assert.Empty(run.OwnerMails);
        Assert.False(run.ResultSuccess);
        Assert.Equal(ResetDenied, run.ResultMessage);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal("PermissionDenied", Text(row, "refusalReason"));
        AssertRefusedAtTheRecheck(row);
    }

    [Fact]
    public void A_refusal_is_shown_on_the_rendered_page_even_where_the_module_configuration_cannot_be_read()
    {
        // The run's module configuration names no Graph secret, so the page renders its not-configured notice - as it
        // would where the configuration could not be read at the render after a refusal for an unreadable store.
        using var run = PasswordOnly();
        run.ResetChecksReadable = 1;
        run.Preflight();
        run.Confirm();

        Assert.False(run.Backend.Service.IsAvailable);
        var shown = run.RenderedText();
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, shown, StringComparison.Ordinal);
        Assert.Contains("Microsoft Graph is not configured for this module.", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_revealed_password_is_shown_with_its_result_when_the_secret_id_is_removed_before_the_render()
    {
        // Nobody answers to the account's name, so the reset reveals the password; the module's Secret ID is removed
        // between the accepted write and the render.
        using var run = new CloudPasswordResetPageRun(
            new StandInForest(DomainA, DomainB),
            new Dictionary<string, string>(CloudPasswordResetPageRun.FillOn) { ["GraphDelineaSecretId"] = "4242" })
        {
            CanSeePasswords = true,
        };
        Assert.True(run.Backend.Service.IsAvailable);

        run.Preflight();
        run.Confirm();
        Assert.True(run.ResultSuccess, run.ResultMessage);
        Assert.NotNull(run.WrittenPassword);

        run.Backend.ModuleConfig.SaveModuleConfig(CloudPasswordResetService.ModuleId,
            new Dictionary<string, string>(CloudPasswordResetPageRun.FillOn));
        Assert.False(run.Backend.Service.IsAvailable);

        var shown = run.RenderedText();
        Assert.Contains($"The password for {CloudPasswordResetPageRun.AccountUpn} was reset and is shown below.", shown, StringComparison.Ordinal);
        Assert.Contains(run.WrittenPassword!, shown, StringComparison.Ordinal);
        Assert.Contains("Microsoft Graph is not configured for this module.", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void The_page_of_a_module_that_is_not_configured_renders_its_notice()
    {
        using var run = PasswordOnly();

        Assert.False(run.Backend.Service.IsAvailable);
        var shown = run.RenderedText();
        Assert.Contains("Microsoft Graph is not configured for this module.", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Check account", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Permission_held_throughout_the_password_write_is_asked_again_and_sent()
    {
        using var run = PasswordOnly();

        run.Preflight();
        run.Confirm();

        Assert.True(run.ResultSuccess, run.ResultMessage);
        Assert.Equal(2, run.ResetChecks);
        var write = Assert.Single(run.Writes);
        Assert.Contains("\"passwordProfile\"", write.Body, StringComparison.Ordinal);
        Assert.Single(run.OwnerMails);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.False(row.TryGetProperty("refusedAt", out _));
    }

    [Fact]
    public void The_reveal_permission_withdrawn_before_the_password_write_shows_and_writes_nothing()
    {
        // Nobody answers to the account's name, so the password would be shown on screen: the reveal permission is
        // required of the write as well, and asked again immediately before it.
        using var run = new CloudPasswordResetPageRun(new StandInForest(DomainA, DomainB))
        {
            CanSeePasswords = true,
            RevealChecksAllowed = 1,
        };

        run.Preflight();
        run.Confirm();

        Assert.Empty(run.Writes);
        Assert.Null(run.RevealedPassword);
        Assert.False(run.ResultSuccess);
        Assert.Equal(RevealDenied, run.ResultMessage);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal("DestinationNoEmployeeId", Text(row, "refusalReason"));
        Assert.Equal("NotAttempted", Text(row, "passwordDelivery"));
        Assert.False(row.GetProperty("revealUsed").GetBoolean());
        AssertRefusedAtTheRecheck(row);
    }

    // ----- the employee-ID save, then the password write: two writes in one click -----

    [Fact]
    public void A_permission_that_cannot_be_read_before_the_save_is_refused_as_unreadable_and_sends_nothing()
    {
        using var run = new CloudPasswordResetPageRun(Forest()) { ResetChecksReadable = 1 };

        run.Preflight();
        run.Confirm();

        Assert.Equal(2, run.ResetChecks);
        Assert.Empty(run.Writes);
        Assert.Empty(run.AdminAlerts(SaveAlert));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, run.ResultMessage);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal("Planned", Text(row, "employeeIdFill"));
        Assert.Equal("PermissionUnreadable", Text(row, "refusalReason"));
        AssertRefusedAtTheRecheck(row);
    }

    [Fact]
    public void Permission_withdrawn_between_the_save_and_the_password_write_keeps_the_save_and_says_the_password_was_not_reset()
    {
        using var run = new CloudPasswordResetPageRun(Forest()) { ResetChecksAllowed = 2 };

        run.Preflight();
        run.Confirm();

        // The save went; the password write did not.
        Assert.Equal(3, run.ResetChecks);
        var save = Assert.Single(run.Writes);
        Assert.Equal("""{"employeeId":"0001234"}""", save.Body);
        Assert.Null(run.WrittenPassword);
        Assert.Empty(run.OwnerMails);

        Assert.False(run.ResultSuccess);
        Assert.Equal(
            "The reset stopped part-way: the permission to reset could no longer be confirmed (You are not authorized to reset cloud passwords). "
            + $"The password was not reset. The employee ID {Number} was saved on the account.",
            run.ResultMessage);

        Assert.Collection(run.AuditRows(),
            saved =>
            {
                Assert.Equal("CloudPasswordReset_EmployeeIdSet", Text(saved, "action"));
                Assert.Equal("Success", Text(saved, "result"));
                Assert.Equal("Written", Text(saved, "employeeIdFill"));
            },
            refused =>
            {
                Assert.Equal("CloudPasswordReset_Execute", Text(refused, "action"));
                Assert.Equal("Failed", Text(refused, "result"));
                Assert.Equal("PermissionDenied", Text(refused, "refusalReason"));
                Assert.Equal("NotAttempted", Text(refused, "passwordDelivery"));
                Assert.Equal("Written", Text(refused, "employeeIdFill"));
                Assert.Equal(
                    $"The password write was not attempted: {ResetDenied.TrimEnd('.')}. The employee ID {Number} was saved on the account.",
                    Text(refused, "error"));
                AssertRefusedAtTheRecheck(refused);
            });

        var saveAlert = Assert.Single(run.AdminAlerts(SaveAlert));
        Assert.True(saveAlert.Success);
        var resetAlert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.False(resetAlert.Success);
        Assert.Equal("Written", resetAlert.Details["Employee ID filled in"]);
        Assert.Equal("PermissionDenied", resetAlert.Details["Refused because"]);
        Assert.Equal(
            $"The password write was not attempted: {ResetDenied.TrimEnd('.')}. The employee ID {Number} was saved on the account.",
            resetAlert.Details["Result"]);
    }

    [Fact]
    public void A_permission_that_cannot_be_read_between_the_two_writes_says_so_and_never_that_nothing_was_written()
    {
        using var run = new CloudPasswordResetPageRun(Forest()) { ResetChecksReadable = 2 };

        run.Preflight();
        run.Confirm();

        Assert.Single(run.Writes);
        Assert.Null(run.WrittenPassword);
        Assert.Equal(
            "The reset stopped part-way: the permission to reset could no longer be confirmed (Authorization could not be re-checked). "
            + $"The password was not reset. The employee ID {Number} was saved on the account.",
            run.ResultMessage);
        Assert.DoesNotContain("Nothing was written", run.ResultMessage, StringComparison.Ordinal);

        const string Recorded = $"The password write was not attempted: Authorization could not be re-checked. The employee ID {Number} was saved on the account.";
        var refused = run.AuditRows().Single(row => Text(row, "action") == "CloudPasswordReset_Execute");
        Assert.Equal(Recorded, Text(refused, "error"));
        Assert.Equal("PermissionUnreadable", Text(refused, "refusalReason"));
        Assert.Equal("Written", Text(refused, "employeeIdFill"));
        AssertRefusedAtTheRecheck(refused);

        var resetAlert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.Equal("PermissionUnreadable", resetAlert.Details["Refused because"]);
        Assert.Equal(Recorded, resetAlert.Details["Result"]);
    }

    [Fact]
    public void Permission_withdrawn_after_a_save_whose_answer_was_lost_records_that_the_password_write_was_not_attempted()
    {
        using var run = new CloudPasswordResetPageRun(Forest())
        {
            ResetChecksAllowed = 2,
            SaveAnswer = () => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."),
        };

        run.Preflight();
        run.Confirm();

        Assert.Single(run.Writes);
        Assert.Null(run.WrittenPassword);

        const string Recorded = $"The password write was not attempted: {ResetDenied}"
            + " The employee ID was sent to Entra ID but no answer came back, so it is not known whether it was saved.";
        var refused = run.AuditRows().Single(row => Text(row, "action") == "CloudPasswordReset_Execute");
        Assert.Equal(Recorded, Text(refused, "error"));
        Assert.Equal("PermissionDenied", Text(refused, "refusalReason"));
        Assert.Equal("WriteIndeterminate", Text(refused, "employeeIdFill"));
        AssertRefusedAtTheRecheck(refused);

        var resetAlert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.Equal(Recorded, resetAlert.Details["Result"]);
        Assert.Equal("WriteIndeterminate", resetAlert.Details["Employee ID filled in"]);
    }

    [Fact]
    public void A_logger_that_throws_on_the_refusal_before_the_save_leaves_it_a_refusal_and_nothing_is_sent()
    {
        using var run = new CloudPasswordResetPageRun(Forest()) { ResetChecksAllowed = 1 };
        run.Backend.Log.ThrowsOn = line => line.Contains("refused by the authorization re-check", StringComparison.Ordinal);

        run.Preflight();
        run.Confirm();

        // Refused at the save: nothing sent, and the reset did not go on to the password write.
        Assert.Equal(2, run.ResetChecks);
        Assert.Empty(run.Writes);
        Assert.Equal(ResetDenied, run.ResultMessage);
        var row = Assert.Single(run.AuditRows());
        Assert.Equal("PermissionDenied", Text(row, "refusalReason"));
        AssertRefusedAtTheRecheck(row);
    }

    [Fact]
    public void A_logger_that_throws_on_the_refusal_before_the_password_write_leaves_it_a_refusal()
    {
        using var run = PasswordOnly();
        run.ResetChecksAllowed = 1;
        run.Backend.Log.ThrowsOn = line => line.Contains("refused by the authorization re-check", StringComparison.Ordinal);

        run.Preflight();
        run.Confirm();

        Assert.Empty(run.Writes);
        Assert.Equal(ResetDenied, run.ResultMessage);
        var row = Assert.Single(run.AuditRows());
        Assert.Equal("NotAttempted", Text(row, "passwordDelivery"));
        Assert.Equal("PermissionDenied", Text(row, "refusalReason"));
        AssertRefusedAtTheRecheck(row);
    }

    [Fact]
    public void Permission_held_throughout_both_writes_is_asked_before_each()
    {
        using var run = new CloudPasswordResetPageRun(Forest());

        run.Preflight();
        run.Confirm();

        Assert.True(run.ResultSuccess, run.ResultMessage);
        Assert.Equal(3, run.ResetChecks);
        Assert.Equal(2, run.Writes.Count);
        Assert.NotNull(run.WrittenPassword);
    }
}
