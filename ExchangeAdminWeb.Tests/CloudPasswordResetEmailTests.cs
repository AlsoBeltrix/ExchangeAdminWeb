using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Tests for the owner's password-reset mail body
/// (docs/CloudPasswordReset-Plan.md, "Delivery, and the ordering trap that comes with it").
/// </summary>
/// <remarks>
/// The body is extracted from the send precisely so it can be asserted without SMTP. Its closing
/// line is the only place in the system that tells an owner whether to expect a change prompt,
/// and getting it wrong in either direction produces a support ticket or a lockout.
/// </remarks>
public class CloudPasswordResetEmailTests
{
    private const string Upn = "svc-admin@example.onmicrosoft.com";
    private const string Password = "CORRECT!horse@Battery3";
    private const string Ticket = "INC0012345";

    [Fact]
    public void Body_carries_the_account_the_password_and_the_ticket()
    {
        var body = EmailService.BuildCloudPasswordResetBody(Upn, Password, Ticket, forceChangeAtNextSignIn: true);

        Assert.Contains(Upn, body);
        Assert.Contains("Battery3", body);
        Assert.Contains(Ticket, body);
    }

    [Fact]
    public void Body_never_names_the_operator_field()
    {
        // The plan is explicit that the owner's mail does not identify who performed the reset.
        var body = EmailService.BuildCloudPasswordResetBody(Upn, Password, Ticket, forceChangeAtNextSignIn: true);

        Assert.DoesNotContain("Performed by", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Operator", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Promises_a_change_prompt_only_when_the_flag_is_set()
    {
        var forced = EmailService.BuildCloudPasswordResetBody(Upn, Password, Ticket, forceChangeAtNextSignIn: true);

        Assert.Contains("asked to set a new password", forced);
        Assert.DoesNotContain("keep working until you change it", forced);
    }

    [Fact]
    public void Promises_no_change_prompt_when_the_flag_is_clear()
    {
        // The direction that locks somebody out if it is wrong: an owner told to expect a prompt
        // who does not get one just ignores it, but an owner told nothing who meets a prompt on a
        // client that cannot service it cannot sign in.
        var notForced = EmailService.BuildCloudPasswordResetBody(Upn, Password, Ticket, forceChangeAtNextSignIn: false);

        Assert.Contains("keep working until you change it", notForced);
        Assert.DoesNotContain("asked to set a new password", notForced);
    }

    [Fact]
    public void The_two_flag_states_produce_different_bodies()
    {
        var forced = EmailService.BuildCloudPasswordResetBody(Upn, Password, Ticket, true);
        var notForced = EmailService.BuildCloudPasswordResetBody(Upn, Password, Ticket, false);

        Assert.NotEqual(forced, notForced);
    }

    [Fact]
    public void Html_encodes_every_value_including_the_password()
    {
        // A generated password draws from !@#$%&*?+= and could otherwise break the markup around
        // it - or, with a crafted account name, inject into it.
        var body = EmailService.BuildCloudPasswordResetBody(
            "<script>bad</script>@example.test",
            "pass&word<tag>",
            "<b>INC1</b>",
            forceChangeAtNextSignIn: true);

        Assert.DoesNotContain("<script>", body);
        Assert.Contains("&lt;script&gt;", body);
        Assert.Contains("pass&amp;word&lt;tag&gt;", body);
        Assert.Contains("&lt;b&gt;INC1&lt;/b&gt;", body);
    }

    [Fact]
    public void Tolerates_a_blank_ticket_without_throwing()
    {
        var body = EmailService.BuildCloudPasswordResetBody(Upn, Password, "", forceChangeAtNextSignIn: true);

        Assert.Contains(Upn, body);
    }

    [Fact]
    public void Send_method_is_virtual_so_callers_can_be_tested_without_smtp()
    {
        var method = typeof(EmailService).GetMethod(nameof(EmailService.SendCloudPasswordResetAsync));

        Assert.NotNull(method);
        Assert.True(method!.IsVirtual, "SendCloudPasswordResetAsync must be virtual to be seamable in tests.");
    }

    [Fact]
    public void Send_method_reports_whether_it_sent()
    {
        // Returning void would make a suppressed send indistinguishable from a delivered one, and
        // this caller has already changed the password by the time it asks.
        var method = typeof(EmailService).GetMethod(nameof(EmailService.SendCloudPasswordResetAsync));

        Assert.Equal(typeof(Task<PasswordMailOutcome>), method!.ReturnType);
    }

    [Fact]
    public void Send_method_takes_the_force_change_flag()
    {
        // Without it the closing line cannot match what was actually done.
        var method = typeof(EmailService).GetMethod(nameof(EmailService.SendCloudPasswordResetAsync));
        var parameters = method!.GetParameters().Select(p => p.Name).ToList();

        Assert.Contains("forceChangeAtNextSignIn", parameters);
    }
}

/// <summary>
/// Source-text guards on the SMTP handoff (review finding cpr-5).
/// </summary>
/// <remarks>
/// SendEmailOrThrowAsync needs a mail server to exercise, so these assert its SHAPE. That is the
/// same approach DeployInvariantsTests takes for the deploy scripts, and for the same reason: the
/// property is a control-flow one and a reviewer cannot see it in a diff's outline.
/// </remarks>
public class EmailSendHandoffTests
{
    private static string Source() =>
        File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Services", "EmailService.cs"));

    [Fact]
    public void Disconnect_failures_after_a_successful_send_are_absorbed()
    {
        // The defect: SendAsync succeeds, the server drops during QUIT, DisconnectAsync throws,
        // and the whole method throws - so a caller that must report whether a credential reached
        // its owner reports "no" for a mail that was accepted. The cloud password reset then
        // discards a password the owner already has and audits a delivery failure.
        var source = Source();

        var sendIndex = source.IndexOf("await client.SendAsync(message);", StringComparison.Ordinal);
        Assert.True(sendIndex > 0, "SendAsync call not found - this guard is pinned to the wrong method.");

        var afterSend = source[sendIndex..];
        var disconnectIndex = afterSend.IndexOf("await client.DisconnectAsync", StringComparison.Ordinal);
        Assert.True(disconnectIndex > 0, "DisconnectAsync call not found after SendAsync.");

        // The disconnect must sit inside a try that starts after the send.
        var betweenSendAndDisconnect = afterSend[..disconnectIndex];
        Assert.Contains("try", betweenSendAndDisconnect);
    }

    [Fact]
    public void A_dispose_failure_after_a_successful_send_is_absorbed()
    {
        // The client is created by the send itself, so no test can make its Dispose throw: the shape is what is held.
        // Disposed in a finally, and a failure of it absorbed once the server has accepted the message.
        var source = Source();

        var send = source.IndexOf("await client.SendAsync(message);", StringComparison.Ordinal);
        Assert.True(send > 0, "SendAsync call not found - this guard is pinned to the wrong method.");

        var afterSend = source[send..];
        var accepted = afterSend.IndexOf("accepted = true;", StringComparison.Ordinal);
        var dispose = afterSend.IndexOf("client.Dispose();", StringComparison.Ordinal);
        Assert.True(accepted > 0 && dispose > accepted, "The client must be disposed after the acceptance is noted.");
        Assert.DoesNotContain("using var client", source[..send], StringComparison.Ordinal);

        var tail = afterSend[dispose..];
        Assert.Contains("finally", afterSend[accepted..dispose], StringComparison.Ordinal);
        Assert.Contains("catch (Exception ex) when (accepted)", tail[..Math.Min(200, tail.Length)], StringComparison.Ordinal);
    }

    [Fact]
    public void The_sent_log_line_follows_the_send_not_the_disconnect()
    {
        // Ordering evidence that the handoff, not the cleanup, is what "sent" means here.
        var source = Source();

        var sendIndex = source.IndexOf("await client.SendAsync(message);", StringComparison.Ordinal);
        var sentLogIndex = source.IndexOf("Email sent to {To}", StringComparison.Ordinal);

        Assert.True(sendIndex > 0 && sentLogIndex > sendIndex);
    }
}
