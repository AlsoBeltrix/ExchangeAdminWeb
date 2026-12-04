using System.Text.Json;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.Extensions.Logging;
using NSubstitute;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.CloudPasswordReset;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A reset that fails unexpectedly is answered by how far it got: before the password was changed, as a reset that was
/// not attempted; after it and before the password was shown or handed to the mail, as a changed password that was
/// discarded; in the mail step, as a change whose delivery could not be confirmed; and once the password is on the page
/// or the mail server accepted it, as the success it is.
/// </summary>
/// <remarks>
/// Driven through the compiled page's handlers over <see cref="CloudPasswordResetPageRun"/>. The failure is put where it
/// belongs with the page's own seams: its progress channel, its logger and its mail service. Every case counts the audit
/// rows and the mails in total. Nothing here reaches a directory, Graph, Secret Server or a mail server.
/// </remarks>
public class CloudPasswordResetUnexpectedFailureTests
{
    private const string DomainA = "one.example.test";
    private const string DomainB = "two.example.test";
    private const string Number = "0001234";
    private const string Owner = "jo.doe@example.test";
    private const string ResetAlert = "Cloud password reset";
    private const string SaveAlert = "Cloud password reset: employee ID";
    private const string Upn = CloudPasswordResetPageRun.AccountUpn;

    /// <summary>An account whose employee ID leads to one owner with a mailbox: the password is mailed.</summary>
    private static CloudPasswordResetPageRun MailingRun()
    {
        var forest = new StandInForest(DomainA, DomainB);
        forest.Add(DomainB, "jdoe", Number, "Jo.Doe@Example.Test", "Jo Doe");
        return new CloudPasswordResetPageRun(forest) { AccountEmployeeId = Number };
    }

    /// <summary>An account with no employee ID that the fill-in finds an owner for: the number is saved, then the reset.</summary>
    private static CloudPasswordResetPageRun FillingRun()
    {
        var forest = new StandInForest(DomainA, DomainB);
        forest.Add(DomainB, "jdoe", Number, "Jo.Doe@Example.Test", "Jo Doe");
        return new CloudPasswordResetPageRun(forest);
    }

    /// <summary>Nobody answers to the account's name: the password is shown to an operator who may see it.</summary>
    private static CloudPasswordResetPageRun RevealingRun() =>
        new(new StandInForest(DomainA, DomainB)) { CanSeePasswords = true };

    private static string? Text(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The page's progress channel from here on fails at the step labelled <paramref name="step"/>.</summary>
    private static void FailAtStep(CloudPasswordResetPageRun run, string step)
    {
        var handle = Substitute.For<IActivityHandle>();
        handle.When(h => h.Step(step)).Do(_ => throw new InvalidOperationException("The progress channel failed."));
        var progress = Substitute.For<IActivityProgress>();
        progress.Begin(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ActivitySize>()).Returns(handle);
        Set(run.Page, "Progress", progress);
    }

    /// <summary>The page's logger from here on fails on every line <paramref name="throwsOn"/> matches.</summary>
    private static void FailToLog(CloudPasswordResetPageRun run, Func<string, bool> throwsOn) =>
        Set(run.Page, "Logger", new ThrowingLogger<Page> { ThrowsOn = throwsOn });

    /// <summary>Every administrator alert the run sent, whatever its action.</summary>
    private static int AllAdminAlerts(CloudPasswordResetPageRun run) =>
        run.Email.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync));

    private static List<CloudPasswordResetHarness.GraphRecorder.Request> PasswordWrites(CloudPasswordResetPageRun run) =>
        run.Writes.Where(w => w.Body?.Contains("passwordProfile", StringComparison.Ordinal) == true).ToList();

    // ----- before any write -----

    [Fact]
    public void A_failure_before_any_write_is_recorded_as_not_attempted_with_no_alert_as_before()
    {
        using var run = MailingRun();
        run.Preflight();
        FailAtStep(run, "re-reading the account");

        run.Confirm();

        Assert.Empty(run.Writes);
        Assert.Empty(run.OwnerMails);
        Assert.False(run.ResultSuccess);
        Assert.Equal("The reset failed. See the event log for detail.", run.ResultMessage);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("NotAttempted", Text(row, "passwordDelivery"));
        Assert.Equal("GraphReadFailed", Text(row, "refusalReason"));
        Assert.Equal(0, AllAdminAlerts(run));
    }

    // ----- after the employee-ID save, before the password write returned -----

    [Fact]
    public void A_failure_after_the_save_and_before_the_password_write_keeps_the_save_s_row_alert_and_sentence()
    {
        using var run = FillingRun();
        run.Preflight();
        FailAtStep(run, "resetting the password");

        run.Confirm();

        var save = Assert.Single(run.Writes);
        Assert.Contains("\"employeeId\"", save.Body, StringComparison.Ordinal);
        Assert.Empty(PasswordWrites(run));
        Assert.Empty(run.OwnerMails);
        Assert.False(run.ResultSuccess);
        Assert.StartsWith("The reset failed. See the event log for detail. ", run.ResultMessage, StringComparison.Ordinal);

        Assert.Collection(run.AuditRows(),
            saved =>
            {
                Assert.Equal("CloudPasswordReset_EmployeeIdSet", Text(saved, "action"));
                Assert.Equal("Written", Text(saved, "employeeIdFill"));
            },
            reset =>
            {
                Assert.Equal("CloudPasswordReset_Execute", Text(reset, "action"));
                Assert.Equal("NotAttempted", Text(reset, "passwordDelivery"));
            });
        Assert.Single(run.AdminAlerts(SaveAlert));
        Assert.Empty(run.AdminAlerts(ResetAlert));
        Assert.Equal(1, AllAdminAlerts(run));
    }

    // ----- after the password write succeeded, before the password was shown or handed to the mail -----

    [Fact]
    public void A_failure_after_the_password_changed_and_before_it_was_mailed_says_it_was_changed_and_discarded()
    {
        using var run = MailingRun();
        run.Preflight();
        FailAtStep(run, "delivering the password");

        run.Confirm();

        var written = run.WrittenPassword;
        Assert.NotNull(written);
        Assert.Empty(run.OwnerMails);
        Assert.Null(run.RevealedPassword);
        Assert.False(run.ResultSuccess);
        Assert.Equal($"The password for {Upn} was changed but could not be delivered. It has been discarded. Run the reset again.",
            run.ResultMessage);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_DeliveryFailed", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("Discarded", Text(row, "passwordDelivery"));
        Assert.DoesNotContain(written!, run.AuditText(), StringComparison.Ordinal);

        var alert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.False(alert.Success);
        Assert.Equal("Discarded", alert.Details["Delivery"]);
        Assert.Equal(1, AllAdminAlerts(run));
        var mail = Assert.Single(run.AdminMails(ResetAlert));
        Assert.Contains("FAILED", mail.Subject, StringComparison.Ordinal);
        Assert.Contains("The password was changed and the reset failed before it was shown or sent; it is discarded.",
            mail.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(written!, mail.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failure_after_the_password_changed_and_before_it_was_shown_says_it_was_changed_and_discarded()
    {
        using var run = RevealingRun();
        run.Preflight();
        FailAtStep(run, "delivering the password");

        run.Confirm();

        var written = run.WrittenPassword;
        Assert.NotNull(written);
        Assert.Null(run.RevealedPassword);
        Assert.Empty(run.OwnerMails);
        Assert.False(run.ResultSuccess);
        Assert.Equal($"The password for {Upn} was changed but could not be shown. It has been discarded and nobody knows it. Run the reset again.",
            run.ResultMessage);
        Assert.DoesNotContain(written!, run.RenderedText(), StringComparison.Ordinal);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_DeliveryFailed", Text(row, "action"));
        Assert.Equal("Discarded", Text(row, "passwordDelivery"));
        Assert.False(row.GetProperty("revealUsed").GetBoolean());

        var alert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.False(alert.Success);
        Assert.Equal("No", alert.Details["Password revealed to operator"]);
        Assert.Equal("The password was changed and the reset failed before it was shown or sent; it is discarded.",
            alert.Details["Result"]);
        Assert.Equal(1, AllAdminAlerts(run));
    }

    // ----- in the mail step, where it cannot be told whether the mail was accepted -----

    [Fact]
    public void A_mail_step_that_throws_says_the_password_was_changed_and_its_delivery_is_not_confirmed()
    {
        using var run = MailingRun();
        run.Email.SendCloudPasswordResetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>())
            .Returns<Task<PasswordMailOutcome>>(_ => throw new InvalidOperationException("The mail step failed."));
        run.Preflight();

        run.Confirm();

        var written = run.WrittenPassword;
        Assert.NotNull(written);
        Assert.Equal(Owner, (string?)Assert.Single(run.OwnerMails)[0]);
        Assert.Null(run.RevealedPassword);
        Assert.False(run.ResultSuccess);
        Assert.Equal($"The password for {Upn} was changed, but whether it was delivered could not be confirmed. "
            + "Check with the account's owner before running the reset again.", run.ResultMessage);
        Assert.DoesNotContain(written!, run.RenderedText(), StringComparison.Ordinal);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Equal("Unconfirmed", Text(row, "passwordDelivery"));
        Assert.DoesNotContain(written!, run.AuditText(), StringComparison.Ordinal);

        var alert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.False(alert.Success);
        Assert.Equal("Unconfirmed", alert.Details["Delivery"]);
        Assert.Equal(1, AllAdminAlerts(run));
        Assert.Contains("NOT CONFIRMED", Assert.Single(run.AdminMails(ResetAlert)).Subject, StringComparison.Ordinal);
        Assert.Equal("The password was changed and handed to the mail; whether the mail server accepted it could not be confirmed.",
            alert.Details["Result"]);
    }

    [Fact]
    public void A_mail_whose_answer_is_not_known_says_the_password_was_changed_and_its_delivery_is_not_confirmed()
    {
        using var run = MailingRun();
        run.Email.SendCloudPasswordResetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>())
            .Returns(Task.FromResult(PasswordMailOutcome.NotKnown));
        run.Preflight();

        run.Confirm();

        var written = run.WrittenPassword;
        Assert.NotNull(written);
        Assert.Single(run.OwnerMails);
        Assert.Null(run.RevealedPassword);
        Assert.False(run.ResultSuccess);
        Assert.Equal($"The password for {Upn} was changed, but whether it was delivered could not be confirmed. "
            + "Check with the account's owner before running the reset again.", run.ResultMessage);
        Assert.DoesNotContain(written!, run.RenderedText(), StringComparison.Ordinal);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.Equal("Unconfirmed", Text(row, "passwordDelivery"));

        var alert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.False(alert.Success);
        Assert.Equal("Unconfirmed", alert.Details["Delivery"]);
        Assert.Equal(1, AllAdminAlerts(run));
        var mail = Assert.Single(run.AdminMails(ResetAlert));
        Assert.Contains("NOT CONFIRMED", mail.Subject, StringComparison.Ordinal);
        Assert.Contains("The password was changed and handed to the mail; whether the mail server accepted it could not be confirmed.",
            mail.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(written!, mail.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_mail_that_was_certainly_not_sent_still_says_it_could_not_be_delivered_and_was_discarded()
    {
        using var run = MailingRun();
        run.Email.SendCloudPasswordResetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>())
            .Returns(Task.FromResult(PasswordMailOutcome.NotSent));
        run.Preflight();

        run.Confirm();

        Assert.NotNull(run.WrittenPassword);
        Assert.Single(run.OwnerMails);
        Assert.Null(run.RevealedPassword);
        Assert.False(run.ResultSuccess);
        Assert.Equal($"The password for {Upn} was changed but could not be delivered. It has been discarded. Run the reset again.",
            run.ResultMessage);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_DeliveryFailed", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("SendFailed", Text(row, "passwordDelivery"));

        var alert = Assert.Single(run.AdminAlerts(ResetAlert));
        Assert.False(alert.Success);
        Assert.Equal("SendFailed", alert.Details["Delivery"]);
        Assert.Equal(1, AllAdminAlerts(run));
        Assert.Contains("FAILED", Assert.Single(run.AdminMails(ResetAlert)).Subject, StringComparison.Ordinal);
    }

    // ----- after the password was shown, or the mail server accepted it -----

    [Fact]
    public void A_failure_after_the_password_was_shown_leaves_the_success_standing_once()
    {
        using var run = RevealingRun();
        run.Preflight();
        FailToLog(run, line => line.Contains("REVEALED", StringComparison.Ordinal));

        run.Confirm();

        var written = run.WrittenPassword;
        Assert.NotNull(written);
        Assert.Equal(written, run.RevealedPassword);
        Assert.True(run.ResultSuccess, run.ResultMessage);
        Assert.Equal($"The password for {Upn} was reset and is shown below. It has not been emailed.", run.ResultMessage);

        var shown = run.RenderedText();
        Assert.Contains(written!, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("failed", shown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("discarded", shown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not delivered", shown, StringComparison.OrdinalIgnoreCase);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Revealed", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("Revealed", Text(row, "passwordDelivery"));

        Assert.True(Assert.Single(run.AdminAlerts(ResetAlert)).Success);
        Assert.Equal(1, AllAdminAlerts(run));
    }

    [Fact]
    public void A_failure_after_the_mail_was_accepted_leaves_the_success_standing_once()
    {
        // Everything after the acceptance fails: the administrators' mail throws, and so does every log line.
        using var run = MailingRun();
        run.Email.SendAdminNotificationAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(),
                Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(), Arg.Any<bool>())
            .Returns<Task>(_ => throw new InvalidOperationException("The administrators' mail failed."));
        run.Preflight();
        FailToLog(run, _ => true);

        run.Confirm();

        Assert.NotNull(run.WrittenPassword);
        Assert.Single(run.OwnerMails);
        Assert.True(run.ResultSuccess, run.ResultMessage);
        Assert.Equal($"The password for {Upn} was reset and emailed to {Owner}.", run.ResultMessage);

        var shown = run.RenderedText();
        Assert.DoesNotContain("failed", shown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("discarded", shown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not delivered", shown, StringComparison.OrdinalIgnoreCase);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("Sent", Text(row, "passwordDelivery"));

        Assert.True(Assert.Single(run.AdminAlerts(ResetAlert)).Success);
        Assert.Equal(1, AllAdminAlerts(run));
        Assert.False(Field<bool>(run.Page, "isBusy"));
    }

    [Fact]
    public void A_failure_after_the_mailed_reset_was_recorded_and_alerted_writes_neither_again()
    {
        // The line logged once the success row and alert are made fails: the handler's catch answers by the success, and
        // the row and the alert already made stay the only ones.
        using var run = MailingRun();
        run.Preflight();
        FailToLog(run, line => line.Contains("mailed to its owner", StringComparison.Ordinal));

        run.Confirm();

        Assert.Single(run.OwnerMails);
        Assert.True(run.ResultSuccess, run.ResultMessage);
        Assert.Equal($"The password for {Upn} was reset and emailed to {Owner}.", run.ResultMessage);

        var row = Assert.Single(run.AuditRows());
        Assert.Equal("CloudPasswordReset_Execute", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("Sent", Text(row, "passwordDelivery"));

        Assert.True(Assert.Single(run.AdminAlerts(ResetAlert)).Success);
        Assert.Equal(1, AllAdminAlerts(run));
    }

    /// <summary>A logger that fails on the lines it is told to, as a logging provider that fails does.</summary>
    internal sealed class ThrowingLogger<T> : ILogger<T>
    {
        public Func<string, bool>? ThrowsOn { get; init; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (ThrowsOn?.Invoke(formatter(state, exception)) == true)
                throw new InvalidOperationException("The logging provider failed.");
        }
    }
}
