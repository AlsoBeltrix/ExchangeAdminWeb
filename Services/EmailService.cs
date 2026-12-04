using System.Net;
using ExchangeAdminWeb.Models;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// What became of one notification dispatch: how many recipients it was addressed to, and how
/// many accepted it.
/// </summary>
/// <remarks>
/// Audit finding A27. The caller needs this to tell the truth about it. Zero requested is a
/// different event from zero delivered - "nobody is configured to hear about this" versus
/// "the people configured to hear about it did not".
/// </remarks>
public sealed record NotificationDispatch(int Requested, int Delivered, string? FirstError)
{
    public static readonly NotificationDispatch NoRecipient = new(0, 0, null);

    public bool AnyDelivered => Delivered > 0;

    public bool AllDelivered => Requested > 0 && Delivered == Requested;
}

/// <summary>
/// A module notification's stated outcome when it is neither SUCCESS nor FAILED: the words its subject, its header
/// and its Status row carry. <see cref="IsFailure"/> draws the header as a failure's; otherwise it is amber.
/// </summary>
public sealed record ModuleNoticeState(string Label, bool IsFailure = false);

/// <summary>What became of the cloud password reset mail to the account's owner.</summary>
public enum PasswordMailOutcome
{
    /// <summary>The mail server answered that it took the message.</summary>
    Accepted,

    /// <summary>
    /// The owner certainly did not get it: user notifications are off, nothing of the message was transmitted, or the
    /// mail server answered with a refusal.
    /// </summary>
    NotSent,

    /// <summary>The message was being transmitted, or had been, and no definite answer came: it may have been delivered.</summary>
    NotKnown,
}

public class EmailService
{
    private readonly IConfiguration _config;
    private readonly ILogger<EmailService> _logger;
    private readonly string _smtpHost;
    private readonly int _smtpPort;
    private readonly string _smtpUser;
    private readonly string _smtpPass;
    private readonly bool _smtpUseSsl;
    private readonly string _fromAddress;
    private readonly string _fromName;
    private readonly string _adminEmail;
    private readonly bool _notifyUsers;
    private readonly string _appName;

    public EmailService(IConfiguration config, ILogger<EmailService> logger)
    {
        _config = config;
        _logger = logger;
        _smtpHost = config["Email:SmtpHost"] ?? "localhost";
        // aud-a62. int.Parse threw on a port that is not a number, or is blank, and with it this singleton. Such a value is
        // the default, 25, and is named once; a wrong port fails at connect time, as a wrong number always has.
        _smtpPort = ConfigValue.ReadInt(config, "Email:SmtpPort", whenBlank: 25, logger);
        _smtpUser = config["Email:SmtpUsername"] ?? "";
        _smtpPass = config["Email:SmtpPassword"] ?? "";
        // aud-a58. bool.Parse threw on a value that is neither true nor false, and this singleton, and every page that sends
        // mail, failed with it. A mistyped TLS switch is read as on, so mail never goes out in clear text by a typo; the
        // user-notification switch keeps its default, as the Home page reads it.
        _smtpUseSsl = ConfigBoolean.Read(config, "Email:SmtpUseSsl", whenBlank: false, whenNotBoolean: true, logger);
        _fromAddress = config["Email:FromAddress"] ?? "noreply@example.com";
        _fromName = config["Email:FromName"] ?? "Exchange Admin";
        _adminEmail = config["Email:AdminNotificationEmail"] ?? "";
        _notifyUsers = ConfigBoolean.Read(config, "Email:NotifyUsersOnPermissionGrant", whenBlank: false, whenNotBoolean: false, logger);
        _appName = config["Application:Name"] ?? "Exchange Admin";
    }

    /// <summary>
    /// sweep-d item 32. A recipient list as an operator types one: comma- or semicolon-separated, each address trimmed,
    /// blanks dropped, an address named twice kept once (case-insensitively). Every list this service sends to is split
    /// here, so a semicolon list - the separator Outlook itself uses - is never one malformed address that fails to send.
    /// </summary>
    public static IReadOnlyList<string> SplitAddresses(string? list) =>
        (list ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.Trim())
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// sweep-d item 32. The administrators' addresses (<c>Email:AdminNotificationEmail</c>), split as every send splits
    /// them. Empty when none is configured.
    /// </summary>
    public virtual IReadOnlyList<string> AdminRecipients => SplitAddresses(_adminEmail);

    public virtual async Task SendAdminNotificationAsync(
        string performedBy,
        string ipAddress,
        string action,
        bool success,
        string ticketNumber,
        IReadOnlyDictionary<string, string> details,
        string? errorDetail = null,
        bool outcomeUnknown = false)
    {
        if (string.IsNullOrWhiteSpace(_adminEmail))
        {
            _logger.LogWarning("Admin notification email not configured, skipping notification");
            return;
        }

        await SendModuleNotificationAsync(
            _adminEmail, performedBy, ipAddress, action, success, ticketNumber, details, errorDetail, outcomeUnknown);
    }

    /// <summary>
    /// Sends the admin-notification mail to an EXPLICIT recipient list and reports what
    /// happened to it.
    /// </summary>
    /// <remarks>
    /// Audit finding A27. Emergency Disable reads its own NotifySecurityTeam address and then
    /// called the admin overload, so the configured address worked as an on/off switch and
    /// the mail itself went to the global admin list. A module that owns a recipient needs to
    /// be able to name it.
    ///
    /// It returns a <see cref="NotificationDispatch"/> rather than void because the caller has
    /// a claim to make: the Emergency Disable page told the operator "Security team notified"
    /// unconditionally. Per-recipient failures are aggregated, not collapsed into one bool -
    /// Known Failure Class 2.
    /// </remarks>
    public virtual Task<NotificationDispatch> SendModuleNotificationAsync(
        string recipients,
        string performedBy,
        string ipAddress,
        string action,
        bool success,
        string ticketNumber,
        IReadOnlyDictionary<string, string> details,
        string? errorDetail = null,
        bool outcomeUnknown = false) =>
        SendModuleNoticeAsync(recipients, action,
            () => ModuleNotificationMail(performedBy, ipAddress, action, success, ticketNumber, details, errorDetail, outcomeUnknown));

    /// <summary>
    /// The same notification for an outcome that is neither SUCCESS nor FAILED: <paramref name="state"/>'s words
    /// stand where those stand - in the subject, beside the action in the header, and in the Status row.
    /// </summary>
    /// <remarks>
    /// For a run whose steps all worked and which is still not finished, or whose outcome is unknown: sent under
    /// SUCCESS it reads as done, and under FAILED as not done at all. The header is amber, or a failure's when the
    /// state says it is one. Every other caller sends what it sent before, through the overload above.
    /// </remarks>
    public virtual Task<NotificationDispatch> SendModuleNotificationAsync(
        string recipients,
        string performedBy,
        string ipAddress,
        string action,
        ModuleNoticeState state,
        string ticketNumber,
        IReadOnlyDictionary<string, string> details,
        string? errorDetail = null) =>
        SendModuleNoticeAsync(recipients, action,
            () => ModuleNotificationMail(performedBy, ipAddress, action, state, ticketNumber, details, errorDetail));

    /// <summary>
    /// The module notification as it is sent: its subject and its body. Its status is one of three: SUCCESS, FAILED, or -
    /// for an action not a success whose outcome is not known (<paramref name="outcomeUnknown"/>) - NOT CONFIRMED.
    /// </summary>
    internal static (string Subject, string Body) ModuleNotificationMail(
        string performedBy,
        string ipAddress,
        string action,
        bool success,
        string ticketNumber,
        IReadOnlyDictionary<string, string> details,
        string? errorDetail = null,
        bool outcomeUnknown = false)
    {
        var unconfirmed = !success && outcomeUnknown;
        return BuildModuleNotificationMail(performedBy, ipAddress, action,
            success ? "SUCCESS" : unconfirmed ? "NOT CONFIRMED" : "FAILED",
            success ? "#28a745" : unconfirmed ? "#fd7e14" : "#dc3545",
            $"{(success ? "✓" : unconfirmed ? "?" : "✗")} {WebUtility.HtmlEncode(action ?? "")}",
            ticketNumber, details, errorDetail);
    }

    /// <summary>The module notification of a stated outcome as it is sent: its subject and its body.</summary>
    internal static (string Subject, string Body) ModuleNotificationMail(
        string performedBy,
        string ipAddress,
        string action,
        ModuleNoticeState state,
        string ticketNumber,
        IReadOnlyDictionary<string, string> details,
        string? errorDetail) =>
        BuildModuleNotificationMail(performedBy, ipAddress, action,
            state.Label,
            state.IsFailure ? "#dc3545" : "#b8860b",
            $"! {WebUtility.HtmlEncode(action ?? "")} - {WebUtility.HtmlEncode(state.Label)}",
            ticketNumber, details, errorDetail);

    /// <summary>
    /// The one shape both are: <paramref name="status"/> is the stated outcome, <paramref name="headerHtml"/> the
    /// header line, already encoded. An <paramref name="errorDetail"/> of several lines - a CSV run's failed rows - is
    /// shown one line under another.
    /// </summary>
    private static (string Subject, string Body) BuildModuleNotificationMail(
        string performedBy,
        string ipAddress,
        string action,
        string status,
        string headerColour,
        string headerHtml,
        string ticketNumber,
        IReadOnlyDictionary<string, string> details,
        string? errorDetail)
    {
        var subject = $"[Admin] {action} - {status} - Ticket #{ticketNumber}";
        var h = (string s) => WebUtility.HtmlEncode(s ?? "");

        var detailRows = string.Join("\n", details.Select(kv =>
            $"<tr><td>{h(kv.Key)}</td><td>{h(kv.Value)}</td></tr>"));

        var body = $@"<!DOCTYPE html>
<html>
<head>
    <style>
        body {{ font-family: Arial, sans-serif; }}
        .header {{ background: {headerColour}; color: white; padding: 10px; }}
        .content {{ padding: 20px; }}
        table {{ border-collapse: collapse; width: 100%; }}
        td {{ padding: 8px; border-bottom: 1px solid #ddd; }}
        td:first-child {{ font-weight: bold; width: 150px; }}
    </style>
</head>
<body>
    <div class=""header"">
        <h2>{headerHtml}</h2>
    </div>
    <div class=""content"">
        <table>
            <tr><td>Ticket Number</td><td><strong>{h(ticketNumber)}</strong></td></tr>
            <tr><td>Action</td><td>{h(action)}</td></tr>
            <tr><td>Status</td><td>{h(status)}</td></tr>
            {detailRows}
            <tr><td>Performed By</td><td>{h(performedBy)}</td></tr>
            <tr><td>IP Address</td><td>{h(ipAddress)}</td></tr>
            <tr><td>Timestamp (UTC)</td><td>{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}</td></tr>
            {(string.IsNullOrWhiteSpace(errorDetail) ? "" : $"<tr><td>Error</td><td style=\"color: red;\">{h(errorDetail).Replace("\n", "<br>")}</td></tr>")}
        </table>
    </div>
</body>
</html>";

        return (subject, body);
    }

    // Sends one notification to each address, every failure counted rather than the first one ending the run.
    private async Task<NotificationDispatch> SendModuleNoticeAsync(
        string recipients, string action, Func<(string Subject, string Body)> mail)
    {
        var addresses = SplitAddresses(recipients);

        if (addresses.Count == 0)
            return NotificationDispatch.NoRecipient;

        var (subject, body) = mail();

        var delivered = 0;
        string? firstError = null;

        foreach (var email in addresses)
        {
            try
            {
                await SendEmailOrThrowAsync(email, subject, body);
                delivered++;
            }
            catch (Exception ex)
            {
                firstError ??= ex.Message;
                _logger.LogError(ex, "Failed to send {Action} notification to {To}: {Message}", action, email, ex.Message);
            }
        }

        return new NotificationDispatch(addresses.Count, delivered, firstError);
    }

    /// <summary>
    /// Whether a notice is of a calendar level that was set ("Calendar &lt;level&gt;", a grant): it is told by the level the
    /// entry was left at, never as access granted, since a level of None or one lower than before takes access away.
    /// </summary>
    internal static bool IsCalendarLevelSet(string? permissionType, bool isGrant) =>
        isGrant && permissionType is { } permission && permission.StartsWith("Calendar ", StringComparison.Ordinal)
            && !string.Equals(permission, "Calendar Access", StringComparison.Ordinal);

    public virtual async Task SendUserNotificationAsync(
        string userEmail,
        string targetMailbox,
        string performedBy,
        string permissionType,
        bool isGrant = true)
    {
        if (!_notifyUsers)
        {
            _logger.LogDebug("User notifications disabled, skipping notification to {Email}", userEmail);
            return;
        }

        var (subject, body) = UserMail(targetMailbox, performedBy, permissionType, isGrant);
        await SendEmailAsync(userEmail, subject, body);
    }

    /// <summary>The subject and body <see cref="SendUserNotificationAsync"/> sends.</summary>
    internal static (string Subject, string Body) UserMail(string targetMailbox, string performedBy, string permissionType, bool isGrant)
    {
        var levelSet = IsCalendarLevelSet(permissionType, isGrant);
        var subject = levelSet ? "Calendar Access Changed" : isGrant ? "Mailbox Access Granted" : "Mailbox Access Removed";
        var intro = levelSet ? "Your access to the following calendar has been set to the level below:"
            : $"Your access to the following mailbox has been {(isGrant ? "granted" : "removed")}:";
        var byWord = levelSet ? "Set" : isGrant ? "Granted" : "Removed";
        var request = levelSet ? "change" : isGrant ? "access" : "removal";
        var headerText = levelSet ? "Calendar Access Changed" : isGrant ? "📬 Mailbox Access Granted" : "📪 Mailbox Access Removed";
        var headerColor = levelSet ? "#0078d4" : isGrant ? "#0078d4" : "#dc3545";

        var h = (string s) => WebUtility.HtmlEncode(s ?? "");
        var body = $@"<!DOCTYPE html>
<html>
<head>
    <style>
        body {{ font-family: Arial, sans-serif; color: #333; }}
        .container {{ max-width: 600px; margin: 0 auto; padding: 20px; }}
        .header {{ background: {headerColor}; color: white; padding: 20px; border-radius: 5px 5px 0 0; }}
        .content {{ background: #f9f9f9; padding: 20px; border: 1px solid #ddd; border-top: none; }}
        .footer {{ background: #f0f0f0; padding: 15px; border-radius: 0 0 5px 5px; font-size: 12px; color: #666; }}
        .warning {{ background: #fff3cd; border: 1px solid #ffc107; padding: 10px; margin: 15px 0; border-radius: 3px; }}
        .details {{ background: white; padding: 10px; margin: 10px 0; border-left: 3px solid {headerColor}; }}
    </style>
</head>
<body>
    <div class=""container"">
        <div class=""header"">
            <h2>{h(headerText)}</h2>
        </div>
        <div class=""content"">
            <p>Hello,</p>
            <p>{intro}</p>
            <div class=""details"">
                <strong>Mailbox:</strong> {h(targetMailbox)}<br>
                <strong>Permission:</strong> {h(permissionType)}<br>
                <strong>{byWord} by:</strong> {h(performedBy)}<br>
                <strong>Date:</strong> {DateTime.Now:MMMM dd, yyyy 'at' h:mm tt}
            </div>
            {(isGrant && permissionType.Contains("FullAccess") ? "<p>This mailbox may automatically appear in your Outlook if AutoMapping is enabled.</p>" : "")}
            {(!isGrant && permissionType.Contains("FullAccess") ? "<p>If the mailbox was previously auto-mapped to your Outlook, it may take up to 24 hours to disappear, or you may need to restart Outlook.</p>" : "")}
            <div class=""warning"">
                <strong>⚠️ Important:</strong> If you were unaware of this change or did not request this {request}, please contact the IT Service Desk immediately.
            </div>
        </div>
        <div class=""footer"">
            <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
            <p>© {DateTime.Now.Year} Your organization. All rights reserved.</p>
        </div>
    </div>
</body>
</html>";

        return (subject, body);
    }

    public virtual async Task SendOwnerNotificationAsync(
        string ownerEmail,
        string grantedUser,
        string performedBy,
        string permissionType,
        bool isGrant = true)
    {
        if (!_notifyUsers)
        {
            _logger.LogDebug("User notifications disabled, skipping notification to {Email}", ownerEmail);
            return;
        }

        var (subject, body) = OwnerMail(grantedUser, performedBy, permissionType, isGrant);
        await SendEmailAsync(ownerEmail, subject, body);
    }

    /// <summary>The subject and body <see cref="SendOwnerNotificationAsync"/> sends.</summary>
    internal static (string Subject, string Body) OwnerMail(string grantedUser, string performedBy, string permissionType, bool isGrant)
    {
        var isCalendar = permissionType.Contains("Calendar");
        var resourceType = isCalendar ? "calendar" : "mailbox";

        var levelSet = IsCalendarLevelSet(permissionType, isGrant);
        var subject = levelSet
            ? "Access to Your Calendar Has Been Changed"
            : isGrant
            ? $"Access to Your {(isCalendar ? "Calendar" : "Mailbox")} Has Been Granted"
            : $"Access to Your {(isCalendar ? "Calendar" : "Mailbox")} Has Been Removed";
        var intro = levelSet
            ? $"The access of {WebUtility.HtmlEncode(grantedUser)} to your calendar has been set to the level below:"
            : $"The following user has been {(isGrant ? "granted access to" : "removed access from")} your {resourceType}:";
        var byWord = levelSet ? "Set" : isGrant ? "Granted" : "Removed";
        var headerText = levelSet
            ? "Calendar Access Changed"
            : isGrant
            ? (isCalendar ? "📅 Calendar Access Granted" : "🔑 Mailbox Access Granted")
            : (isCalendar ? "🔒 Calendar Access Removed" : "🔒 Mailbox Access Removed");
        var headerColor = levelSet || isGrant ? "#ffc107" : "#28a745";

        var permissionDetails = "";
        if (levelSet && permissionType.EndsWith(" None", StringComparison.Ordinal))
            permissionDetails = "<p><strong>None</strong> gives the user no access to the items in your calendar.</p>";
        else if (isGrant || levelSet)
        {
            if (permissionType.Contains("FullAccess"))
                permissionDetails = "<p><strong>Full Access</strong> allows the user to read, send, and manage all items in your mailbox.</p>";
            else if (permissionType.Contains("SendAs"))
                permissionDetails = "<p><strong>Send As</strong> allows the user to send email as if it came from you.</p>";
            else if (permissionType.Contains("Editor"))
                permissionDetails = "<p><strong>Editor</strong> allows the user to read and modify items in your calendar.</p>";
            else if (permissionType.Contains("Reviewer"))
                permissionDetails = "<p><strong>Reviewer</strong> allows the user to read items in your calendar.</p>";
        }

        var h = (string s) => WebUtility.HtmlEncode(s ?? "");
        var body = $@"<!DOCTYPE html>
<html>
<head>
    <style>
        body {{ font-family: Arial, sans-serif; color: #333; }}
        .container {{ max-width: 600px; margin: 0 auto; padding: 20px; }}
        .header {{ background: {headerColor}; color: white; padding: 20px; border-radius: 5px 5px 0 0; }}
        .content {{ background: #f9f9f9; padding: 20px; border: 1px solid #ddd; border-top: none; }}
        .footer {{ background: #f0f0f0; padding: 15px; border-radius: 0 0 5px 5px; font-size: 12px; color: #666; }}
        .warning {{ background: #fff3cd; border: 1px solid #ffc107; padding: 10px; margin: 15px 0; border-radius: 3px; }}
        .details {{ background: white; padding: 10px; margin: 10px 0; border-left: 3px solid {headerColor}; }}
    </style>
</head>
<body>
    <div class=""container"">
        <div class=""header"">
            <h2>{h(headerText)}</h2>
        </div>
        <div class=""content"">
            <p>Hello,</p>
            <p>{intro}</p>
            <div class=""details"">
                <strong>User:</strong> {h(grantedUser)}<br>
                <strong>Permission:</strong> {h(permissionType)}<br>
                <strong>{byWord} by:</strong> {h(performedBy)}<br>
                <strong>Date:</strong> {DateTime.Now:MMMM dd, yyyy 'at' h:mm tt}
            </div>
            {permissionDetails}
            <div class=""warning"">
                <strong>⚠️ Security Notice:</strong> If you did not authorize this change or have concerns about this access, please contact the IT Service Desk immediately.
            </div>
        </div>
        <div class=""footer"">
            <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
            <p>© {DateTime.Now.Year} Your organization. All rights reserved.</p>
        </div>
    </div>
</body>
</html>";

        return (subject, body);
    }

    /// <summary>
    /// Sweep item 21. One mail to the trustee of a bulk permission run, listing every mailbox or calendar the run changed
    /// their access to, where the run used to send one <see cref="SendUserNotificationAsync"/> per row. Gated by the same
    /// <c>NotifyUsersOnPermissionGrant</c> switch. <paramref name="changes"/> pairs how each target is named to the trustee
    /// (a calendar as "<c>address (Calendar)</c>") with the permission that changed.
    /// </summary>
    public virtual async Task SendUserDigestNotificationAsync(
        string userEmail,
        IReadOnlyList<(string Target, string Permission)> changes,
        string performedBy,
        bool isGrant)
    {
        if (!_notifyUsers)
        {
            _logger.LogDebug("User notifications disabled, skipping notification to {Email}", userEmail);
            return;
        }

        var (subject, body) = UserDigestMail(changes, performedBy, isGrant);
        await SendEmailAsync(userEmail, subject, body);
    }

    /// <summary>The subject and body <see cref="SendUserDigestNotificationAsync"/> sends.</summary>
    internal static (string Subject, string Body) UserDigestMail(IReadOnlyList<(string Target, string Permission)> changes, string performedBy, bool isGrant)
    {
        var levelSet = changes.Count > 0 && changes.All(change => IsCalendarLevelSet(change.Permission, isGrant));
        var subject = levelSet ? "Calendar Access Changed" : isGrant ? "Mailbox Access Granted" : "Mailbox Access Removed";
        var headerText = subject;
        var headerColor = levelSet || isGrant ? "#0078d4" : "#dc3545";
        var actionWord = levelSet ? "set to the level listed beside each" : isGrant ? "granted" : "removed";
        var anyFullAccess = changes.Any(c => c.Permission.Contains("FullAccess", StringComparison.Ordinal));

        var h = (string s) => WebUtility.HtmlEncode(s ?? "");
        var rows = string.Concat(changes.Select(c => $"<tr><td>{h(c.Target)}</td><td>{h(c.Permission)}</td></tr>"));
        var body = $@"<!DOCTYPE html>
<html>
<head>
    <style>
        body {{ font-family: Arial, sans-serif; color: #333; }}
        .container {{ max-width: 600px; margin: 0 auto; padding: 20px; }}
        .header {{ background: {headerColor}; color: white; padding: 20px; border-radius: 5px 5px 0 0; }}
        .content {{ background: #f9f9f9; padding: 20px; border: 1px solid #ddd; border-top: none; }}
        .footer {{ background: #f0f0f0; padding: 15px; border-radius: 0 0 5px 5px; font-size: 12px; color: #666; }}
        .warning {{ background: #fff3cd; border: 1px solid #ffc107; padding: 10px; margin: 15px 0; border-radius: 3px; }}
        .details {{ background: white; padding: 10px; margin: 10px 0; border-left: 3px solid {headerColor}; }}
        table {{ border-collapse: collapse; width: 100%; }}
        th, td {{ text-align: left; padding: 4px 8px; border-bottom: 1px solid #eee; }}
    </style>
</head>
<body>
    <div class=""container"">
        <div class=""header"">
            <h2>{h(headerText)}</h2>
        </div>
        <div class=""content"">
            <p>Hello,</p>
            <p>Your access to the following {changes.Count} mailboxes and calendars has been {actionWord}:</p>
            <div class=""details"">
                <table><tr><th>Mailbox</th><th>{(levelSet ? "Access set to" : "Permission")}</th></tr>{rows}</table>
                <strong>{(levelSet ? "Set" : isGrant ? "Granted" : "Removed")} by:</strong> {h(performedBy)}<br>
                <strong>Date:</strong> {DateTime.Now:MMMM dd, yyyy 'at' h:mm tt}
            </div>
            {(isGrant && anyFullAccess ? "<p>A mailbox with Full Access may automatically appear in your Outlook if AutoMapping is enabled.</p>" : "")}
            {(!isGrant && anyFullAccess ? "<p>If a mailbox was previously auto-mapped to your Outlook, it may take up to 24 hours to disappear, or you may need to restart Outlook.</p>" : "")}
            <div class=""warning"">
                <strong>Important:</strong> If you were unaware of this change or did not request this {(levelSet ? "change" : isGrant ? "access" : "removal")}, please contact the IT Service Desk immediately.
            </div>
        </div>
        <div class=""footer"">
            <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
            <p>&copy; {DateTime.Now.Year} Your organization. All rights reserved.</p>
        </div>
    </div>
</body>
</html>";

        return (subject, body);
    }

    /// <summary>
    /// Sweep item 21. One mail to the owner of a mailbox or calendar a bulk permission run changed, listing every user whose
    /// access to it the run granted or removed, where the run used to send one <see cref="SendOwnerNotificationAsync"/> per
    /// row. Gated by the same <c>NotifyUsersOnPermissionGrant</c> switch. A permission naming "Calendar" makes it a calendar
    /// notice, as <see cref="SendOwnerNotificationAsync"/> decides.
    /// </summary>
    public virtual async Task SendOwnerDigestNotificationAsync(
        string ownerEmail,
        IReadOnlyList<(string User, string Permission)> changes,
        string performedBy,
        bool isGrant)
    {
        if (!_notifyUsers)
        {
            _logger.LogDebug("User notifications disabled, skipping notification to {Email}", ownerEmail);
            return;
        }

        var (subject, body) = OwnerDigestMail(changes, performedBy, isGrant);
        await SendEmailAsync(ownerEmail, subject, body);
    }

    /// <summary>The subject and body <see cref="SendOwnerDigestNotificationAsync"/> sends.</summary>
    internal static (string Subject, string Body) OwnerDigestMail(IReadOnlyList<(string User, string Permission)> changes, string performedBy, bool isGrant)
    {
        var isCalendar = changes.Any(c => c.Permission.Contains("Calendar", StringComparison.Ordinal));
        var resource = isCalendar ? "Calendar" : "Mailbox";
        var levelSet = changes.Count > 0 && changes.All(change => IsCalendarLevelSet(change.Permission, isGrant));
        var subject = levelSet ? "Access to Your Calendar Has Been Changed"
            : isGrant ? $"Access to Your {resource} Has Been Granted" : $"Access to Your {resource} Has Been Removed";
        var headerText = levelSet ? "Calendar Access Changed" : isGrant ? $"{resource} Access Granted" : $"{resource} Access Removed";
        var headerColor = levelSet || isGrant ? "#ffc107" : "#28a745";
        var intro = levelSet
            ? $"The access of the following {changes.Count} users to your calendar has been set to the level listed beside each:"
            : $"The following {changes.Count} users have been {(isGrant ? "granted access to" : "removed from")} your {resource.ToLowerInvariant()}:";

        var h = (string s) => WebUtility.HtmlEncode(s ?? "");
        var rows = string.Concat(changes.Select(c => $"<tr><td>{h(c.User)}</td><td>{h(c.Permission)}</td></tr>"));
        var body = $@"<!DOCTYPE html>
<html>
<head>
    <style>
        body {{ font-family: Arial, sans-serif; color: #333; }}
        .container {{ max-width: 600px; margin: 0 auto; padding: 20px; }}
        .header {{ background: {headerColor}; color: white; padding: 20px; border-radius: 5px 5px 0 0; }}
        .content {{ background: #f9f9f9; padding: 20px; border: 1px solid #ddd; border-top: none; }}
        .footer {{ background: #f0f0f0; padding: 15px; border-radius: 0 0 5px 5px; font-size: 12px; color: #666; }}
        .warning {{ background: #fff3cd; border: 1px solid #ffc107; padding: 10px; margin: 15px 0; border-radius: 3px; }}
        .details {{ background: white; padding: 10px; margin: 10px 0; border-left: 3px solid {headerColor}; }}
        table {{ border-collapse: collapse; width: 100%; }}
        th, td {{ text-align: left; padding: 4px 8px; border-bottom: 1px solid #eee; }}
    </style>
</head>
<body>
    <div class=""container"">
        <div class=""header"">
            <h2>{h(headerText)}</h2>
        </div>
        <div class=""content"">
            <p>Hello,</p>
            <p>{intro}</p>
            <div class=""details"">
                <table><tr><th>User</th><th>{(levelSet ? "Access set to" : "Permission")}</th></tr>{rows}</table>
                <strong>{(levelSet ? "Set" : isGrant ? "Granted" : "Removed")} by:</strong> {h(performedBy)}<br>
                <strong>Date:</strong> {DateTime.Now:MMMM dd, yyyy 'at' h:mm tt}
            </div>
            <div class=""warning"">
                <strong>Security Notice:</strong> If you did not authorize this change or have concerns about this access, please contact the IT Service Desk immediately.
            </div>
        </div>
        <div class=""footer"">
            <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
            <p>&copy; {DateTime.Now.Year} Your organization. All rights reserved.</p>
        </div>
    </div>
</body>
</html>";

        return (subject, body);
    }

    /// <summary>
    /// Tells the mailbox owner what an administrator did to their auto-reply: enabled, scheduled
    /// (with its window) or disabled. Gated by the same <c>NotifyUsersOnPermissionGrant</c> switch
    /// as the other affected-user notifications, and virtual so it is test-seamable like them.
    /// </summary>
    /// <remarks>
    /// Audit finding aud-a7d. This used to take a two-way word, "enabled" or "disabled", so a
    /// Scheduled write told the owner their auto-reply "has been enabled" and named no window. It
    /// takes the request that was written instead - the caller's captured request (aud-a7b), never
    /// a re-read of the form.
    /// </remarks>
    public virtual async Task SendOofNotificationAsync(string targetEmail, string performedBy, OutOfOfficeRequest request)
    {
        if (!_notifyUsers)
            return;

        var (subject, body) = BuildOofNotification(performedBy, request, DateTimeOffset.UtcNow);
        await SendEmailAsync(targetEmail, subject, body);
    }

    /// <summary>
    /// The affected-user auto-reply notification for one written request. Extracted from the send
    /// so it is assertable without SMTP. Every caller-supplied value is HTML-encoded.
    /// </summary>
    internal static (string Subject, string Body) BuildOofNotification(string performedBy, OutOfOfficeRequest request, DateTimeOffset changedAt)
    {
        var h = (string s) => WebUtility.HtmlEncode(s ?? "");
        var (headerText, action, subjectWord, headerColor) = request.State switch
        {
            "Disabled" => ("Auto-Reply Disabled", "disabled", "Disabled", "#28a745"),
            "Scheduled" => ("Auto-Reply Scheduled", "scheduled", "Scheduled", "#0078d4"),
            _ => ("Auto-Reply Enabled", "enabled", "Enabled", "#0078d4"),
        };
        var window = request.State == "Scheduled" && request.StartTime is { } start && request.EndTime is { } end
            ? $@"
            <p><strong>From:</strong> {h(When(start, request.ScheduleZone))}<br>
               <strong>Until:</strong> {h(When(end, request.ScheduleZone))}</p>"
            : "";

        // aud-a7e. Each time with the zone it was entered in and that zone's offset at that time, so the
        // owner - who may be in another zone - can tell which moment is meant. The zone's name comes from
        // the same helper the page's label uses. A Scheduled write without a zone is refused before it
        // is made, so the first arm is not expected to run; it says so rather than drop the zone silently.
        static string When(DateTime wallClock, TimeZoneInfo? zone) => zone is null
            ? $"{wallClock:MMMM dd, yyyy 'at' h:mm tt} (time zone not recorded)"
            : $"{wallClock:MMMM dd, yyyy 'at' h:mm tt} ({OutOfOfficeRequest.ZoneName(zone)}, {OutOfOfficeRequest.OffsetAt(wallClock, zone)})";

        // aud-a7f. The change's instant in UTC, labelled UTC; it used to be this server's clock with no
        // zone. UTC rather than the operator's zone: the reader is the mailbox owner, who may be anywhere
        // and has no tie to the operator's browser, and the request carries a zone only when Scheduled.
        static string Changed(DateTimeOffset at) => $"{at.UtcDateTime:MMMM dd, yyyy 'at' h:mm tt} UTC";

        var body = $@"<!DOCTYPE html>
<html>
<head>
    <style>
        body {{ font-family: Arial, sans-serif; color: #333; }}
        .container {{ max-width: 600px; margin: 0 auto; padding: 20px; }}
        .header {{ background: {headerColor}; color: white; padding: 20px; border-radius: 5px 5px 0 0; }}
        .content {{ background: #f9f9f9; padding: 20px; border: 1px solid #ddd; border-top: none; }}
        .footer {{ background: #f0f0f0; padding: 15px; border-radius: 0 0 5px 5px; font-size: 12px; color: #666; }}
        .warning {{ background: #fff3cd; border: 1px solid #ffc107; padding: 10px; margin: 15px 0; border-radius: 3px; }}
    </style>
</head>
<body>
    <div class=""container"">
        <div class=""header"">
            <h2>{h(headerText)}</h2>
        </div>
        <div class=""content"">
            <p>Hello,</p>
            <p>Your mailbox auto-reply (Out of Office) has been <strong>{h(action)}</strong> by an administrator.</p>{window}
            <p><strong>Changed by:</strong> {h(performedBy)}<br>
               <strong>Date:</strong> {h(Changed(changedAt))}</p>
            <div class=""warning"">
                <strong>Important:</strong> If you were unaware of this change or did not request it, please contact the IT Service Desk immediately.
            </div>
        </div>
        <div class=""footer"">
            <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
        </div>
    </div>
</body>
</html>";

        return ($"Your Auto-Reply Has Been {subjectWord}", body);
    }

    /// <summary>
    /// Notifies a user that they were added to or removed from an on-premises security group
    /// (self-service group management, plan docs/SelfServiceGroupManagement-Plan.md AC10; Constitution
    /// "Notifications" - a change to a user's access must additionally notify the affected user). Gated
    /// by the same <c>NotifyUsersOnPermissionGrant</c> switch as the other affected-user notifications,
    /// and virtual so it is test-seamable like the admin-notification overloads.
    /// </summary>
    /// <param name="userEmail">The affected member's primary SMTP address.</param>
    /// <param name="groupName">The security group's display name.</param>
    /// <param name="performedBy">The self-service owner who made the change.</param>
    /// <param name="isAdd">True when the user was added; false when removed.</param>
    public virtual async Task SendGroupMembershipUserNotificationAsync(
        string userEmail,
        string groupName,
        string performedBy,
        bool isAdd)
    {
        if (!_notifyUsers)
        {
            _logger.LogDebug("User notifications disabled, skipping group-membership notification to {Email}", userEmail);
            return;
        }

        var subject = isAdd
            ? "You Have Been Added to a Security Group"
            : "You Have Been Removed from a Security Group";
        var headerText = isAdd ? "Security Group Membership Added" : "Security Group Membership Removed";
        var actionWord = isAdd ? "added to" : "removed from";
        var headerColor = isAdd ? "#0078d4" : "#28a745";

        var h = (string s) => WebUtility.HtmlEncode(s ?? "");
        var body = $@"<!DOCTYPE html>
<html>
<head>
    <style>
        body {{ font-family: Arial, sans-serif; color: #333; }}
        .container {{ max-width: 600px; margin: 0 auto; padding: 20px; }}
        .header {{ background: {headerColor}; color: white; padding: 20px; border-radius: 5px 5px 0 0; }}
        .content {{ background: #f9f9f9; padding: 20px; border: 1px solid #ddd; border-top: none; }}
        .footer {{ background: #f0f0f0; padding: 15px; border-radius: 0 0 5px 5px; font-size: 12px; color: #666; }}
        .warning {{ background: #fff3cd; border: 1px solid #ffc107; padding: 10px; margin: 15px 0; border-radius: 3px; }}
        .details {{ background: white; padding: 10px; margin: 10px 0; border-left: 3px solid {headerColor}; }}
    </style>
</head>
<body>
    <div class=""container"">
        <div class=""header"">
            <h2>{h(headerText)}</h2>
        </div>
        <div class=""content"">
            <p>Hello,</p>
            <p>Your membership of the following security group has been {actionWord}:</p>
            <div class=""details"">
                <strong>Group:</strong> {h(groupName)}<br>
                <strong>{(isAdd ? "Added" : "Removed")} by:</strong> {h(performedBy)}<br>
                <strong>Date:</strong> {DateTime.Now:MMMM dd, yyyy 'at' h:mm tt}
            </div>
            <div class=""warning"">
                <strong>Important:</strong> Security group membership can change your access to systems and resources. If you were unaware of this change or did not request it, please contact the IT Service Desk immediately.
            </div>
        </div>
        <div class=""footer"">
            <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
        </div>
    </div>
</body>
</html>";

        await SendEmailAsync(userEmail, subject, body);
    }

    /// <summary>
    /// Whether affected-user mail is enabled for this DEPLOYMENT
    /// (Email:NotifyUsersOnPermissionGrant). This switch outranks anything a module asks for, so a
    /// caller that offers the user-notification choice must be able to say on screen that a ticked
    /// box will send nothing - otherwise the control is decorative
    /// (docs/IntuneDeviceManagement-Plan.md D2 / S6, the idm-3 class).
    /// </summary>
    public virtual bool UserNotificationsEnabled => _notifyUsers;

    /// <summary>
    /// Tells a device's primary user that an administrator acted on their device
    /// (docs/IntuneDeviceManagement-Plan.md S6 / D2). Its own method rather than an overload of
    /// SendUserNotificationAsync or SendGroupMembershipUserNotificationAsync, whose subjects and
    /// bodies are mailbox- and group-specific.
    /// </summary>
    /// <remarks>
    /// RETURNS WHETHER IT ACTUALLY SENT, so the caller records a suppressed send instead of assuming
    /// one happened: false when the app-wide _notifyUsers gate is off, and false when the SMTP send
    /// failed. "Was the user told?" is an audit question, and a silent no is indistinguishable from
    /// a failure.
    ///
    /// The body names the device, the action and the ticket, and NOTHING else - deliberately no
    /// operator name and no action parameters. On a wipe it may reach a mailbox the user can now only
    /// open elsewhere, and on a lost or stolen device whoever holds it may read it.
    /// </remarks>
    public virtual async Task<bool> SendDeviceActionUserNotificationAsync(
        string userEmail,
        string deviceName,
        string actionLabel,
        string ticketNumber)
    {
        if (!_notifyUsers)
        {
            _logger.LogDebug("User notifications disabled, skipping device-action notification to {Email}", userEmail);
            return false;
        }

        var subject = $"[Exchange Admin] Device action: {actionLabel} - {deviceName}";
        var body = BuildDeviceActionUserBody(deviceName, actionLabel, ticketNumber);

        try
        {
            // SendEmailOrThrowAsync rather than the swallowing SendEmailAsync: a caller that must
            // report whether the mail went cannot be handed a true it did not earn.
            await SendEmailOrThrowAsync(userEmail, subject, body);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send device-action notification to {Email}: {Message}", userEmail, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// The affected-user body for a device action. Extracted from the send so it is assertable
    /// without SMTP. Device, action, ticket - nothing else (D2), every value HTML-encoded.
    /// </summary>
    internal static string BuildDeviceActionUserBody(string deviceName, string actionLabel, string ticketNumber)
    {
        var h = (string s) => WebUtility.HtmlEncode(s ?? "");
        return $@"<html>
<body style=""font-family: Segoe UI, Arial, sans-serif; color: #222;"">
    <div style=""max-width: 640px; margin: 0 auto;"">
        <h2>Device action notice</h2>
        <p>An administrator has carried out the following action on a device registered to you:</p>
        <table style=""border-collapse: collapse;"" cellpadding=""6"">
            <tr><td><strong>Device</strong></td><td>{h(deviceName)}</td></tr>
            <tr><td><strong>Action</strong></td><td>{h(actionLabel)}</td></tr>
            <tr><td><strong>Ticket</strong></td><td>{h(ticketNumber)}</td></tr>
        </table>
        <p>If you were not expecting this, contact the IT Service Desk and quote the ticket number.</p>
        <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
    </div>
</body>
</html>";
    }

    /// <summary>
    /// Sends a reset Entra ID cloud-only account password to the account's owner
    /// (docs/CloudPasswordReset-Plan.md, "Delivery, and the ordering trap that comes with it").
    /// </summary>
    /// <remarks>
    /// Its own method rather than an overload: every other user-facing mail here is mailbox-,
    /// group- or device-specific, and none of them carries a credential.
    ///
    /// RETURNS WHAT BECAME OF THE MAIL. The caller has already changed the password by the time
    /// this runs and cannot undo it, so "was the owner told?" decides whether the reset is
    /// reported as complete, as changed-but-undelivered, or as changed with its delivery not
    /// confirmed. <see cref="PasswordMailOutcome.NotSent"/> is answered only when it is certain;
    /// when a failure cannot be placed before the hand-over or read as the server's refusal, the
    /// answer is <see cref="PasswordMailOutcome.NotKnown"/>.
    ///
    /// <paramref name="forceChangeAtNextSignIn"/> exists so the closing line matches what was
    /// actually done. It must never promise a prompt that will not appear: an owner expecting one
    /// and not getting it raises a ticket, and an owner not expecting one who meets it on a client
    /// that cannot service the change is locked out.
    ///
    /// The body names the account, the ticket and the password. It does NOT name the operator.
    /// </remarks>
    public virtual async Task<PasswordMailOutcome> SendCloudPasswordResetAsync(
        string ownerEmail,
        string targetUpn,
        string password,
        string ticketNumber,
        bool forceChangeAtNextSignIn)
    {
        if (!_notifyUsers)
        {
            // No address and no target in this line: the send did not happen, and the interesting
            // fact is the switch, not who it would have gone to.
            _logger.LogWarning("User notifications are disabled; a cloud password reset mail was NOT sent");
            return PasswordMailOutcome.NotSent;
        }

        var subject = $"[Exchange Admin] Password reset: {targetUpn}";
        var body = BuildCloudPasswordResetBody(targetUpn, password, ticketNumber, forceChangeAtNextSignIn);

        var transmitting = false;
        try
        {
            // SendEmailOrThrowAsync, not the swallowing SendEmailAsync: a caller that must report
            // whether a credential reached its owner cannot be handed a true it did not earn.
            // Nothing else is in this try: whatever fails once the mail server has accepted the
            // mail, the answer is that it was sent.
            await SendEmailOrThrowAsync(ownerEmail, subject, body, transmitting: () => transmitting = true);
        }
        catch (Exception ex)
        {
            var outcome = PasswordMailOutcomeOf(ex, transmitting);

            // ex.Message only. The body held a password and must never reach a log through an
            // exception's ToString().
            // A logging provider that fails decides nothing: the answer is the send's.
            AuthorizationRecheck.Report(() => _logger.LogError(
                outcome == PasswordMailOutcome.NotKnown
                    ? "The cloud password reset mail for {TargetUpn} was handed to the mail server and no definite answer came; it may have been delivered: {Message}"
                    : "Failed to send the cloud password reset mail for {TargetUpn}: {Message}",
                targetUpn, ex.Message));
            return outcome;
        }

        AuthorizationRecheck.Report(() =>
            _logger.LogInformation("Cloud password reset mail accepted by the mail server for {TargetUpn}", targetUpn));
        return PasswordMailOutcome.Accepted;
    }

    /// <summary>
    /// What a failed send of the password mail means. Before the message was handed over (the connection or the sign-in
    /// failed) nothing was sent. During the hand-over, only the server's own failure status is a refusal: MailKit reports
    /// a reply the server gave to a command as <see cref="SmtpCommandException"/> with that status, and a broken
    /// conversation - an I/O error, a time-out, a protocol error, a cancellation - as anything else, after which the
    /// message may have been queued.
    /// </summary>
    internal static PasswordMailOutcome PasswordMailOutcomeOf(Exception failure, bool transmitting)
    {
        if (!transmitting)
            return PasswordMailOutcome.NotSent;

        return failure is SmtpCommandException { StatusCode: var status } && (int)status >= 400
            ? PasswordMailOutcome.NotSent
            : PasswordMailOutcome.NotKnown;
    }

    /// <summary>
    /// The owner's mail body for a cloud password reset. Extracted from the send so it is
    /// assertable without SMTP.
    /// </summary>
    /// <remarks>
    /// The closing line is conditional on <paramref name="forceChangeAtNextSignIn"/> and is the
    /// reason this takes the flag at all. Every value is HTML-encoded, the password included: a
    /// generated password contains characters from the separator set and an unencoded one could
    /// break the markup around it.
    /// </remarks>
    internal static string BuildCloudPasswordResetBody(
        string targetUpn,
        string password,
        string ticketNumber,
        bool forceChangeAtNextSignIn)
    {
        var h = (string s) => WebUtility.HtmlEncode(s ?? "");

        var closing = forceChangeAtNextSignIn
            ? "You will be asked to set a new password the first time you sign in with this one."
            : "This password will keep working until you change it. Please change it when convenient.";

        return $@"<html>
<body style=""font-family: Segoe UI, Arial, sans-serif; color: #222;"">
    <div style=""max-width: 640px; margin: 0 auto;"">
        <h2>Password reset</h2>
        <p>The password for the account below has been reset by an administrator.</p>
        <table style=""border-collapse: collapse;"" cellpadding=""6"">
            <tr><td><strong>Account</strong></td><td>{h(targetUpn)}</td></tr>
            <tr><td><strong>New password</strong></td><td><code>{h(password)}</code></td></tr>
            <tr><td><strong>Ticket</strong></td><td>{h(ticketNumber)}</td></tr>
        </table>
        <p>{h(closing)}</p>
        <p>If you were not expecting this, contact the IT Service Desk immediately and quote the ticket number.</p>
        <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
    </div>
</body>
</html>";
    }

    /// <summary>
    /// The path of the Downloadable Reports page, relative to the app's base URL. Must stay in step
    /// with the @page directive on Components/Pages/MessageTraceReports.razor.
    /// </summary>
    internal const string MessageTraceReportsPath = "message-analysis/reports";

    /// <summary>
    /// Notifies that a Message Analysis detail export is ready, with a LINK to the Downloadable
    /// Reports page. The export itself is deliberately NOT attached
    /// (docs/MessageTraceDownloadLink-Plan.md): the data stays behind the app's login gate, so an
    /// arbitrary notification recipient can never receive message content, only a pointer that
    /// demands authentication and the module's Trace Search permission.
    ///
    /// Recipients come from the caller (the operator's submitted set, D4) and are used as given.
    /// The configured admin address is NOT merged in: admins are never recipients of trace data.
    /// Fail-soft: a send failure is logged, never thrown into the bulk-job result.
    /// </summary>
    public virtual async Task SendMessageTraceResultAsync(
        IReadOnlyList<string> recipients,
        int messageCount,
        string ticket,
        string performedBy,
        DateTime expiresAtUtc)
    {
        var to = NormalizeRecipients(recipients);
        if (to.Count == 0)
        {
            _logger.LogWarning("Message Analysis detail export has no recipient; skipping send");
            return;
        }

        var subject = $"[Exchange Admin] Message Analysis detail export ready - {messageCount} message(s) - Ticket #{ticket}";
        var body = BuildMessageTraceReadyBody(ResolveReportsUrl(), _appName, messageCount, ticket,
            performedBy, expiresAtUtc, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

        foreach (var recipient in to)
        {
            await SendEmailAsync(recipient, subject, body);
        }
    }

    /// <summary>
    /// Notifies that a Message Analysis detail export could NOT be stored, so there is nothing to
    /// download and the trace must be re-run (openreview F1).
    ///
    /// This exists because removing the attachment made the saved file the sole delivery. Without
    /// this branch a disk-full or permissions failure would send a "ready" mail pointing at a file
    /// that never existed, which the reports page would render as Expired - indistinguishable from
    /// ordinary retention, leading the operator to conclude they simply waited too long.
    /// </summary>
    public virtual async Task SendMessageTraceFailureAsync(
        IReadOnlyList<string> recipients,
        int messageCount,
        string ticket,
        string performedBy)
    {
        var to = NormalizeRecipients(recipients);
        if (to.Count == 0)
        {
            _logger.LogWarning("Message Analysis detail export failure notice has no recipient; skipping send");
            return;
        }

        var subject = $"[Exchange Admin] Message Analysis detail export FAILED - {messageCount} message(s) - Ticket #{ticket}";
        var body = BuildMessageTraceFailureBody(messageCount, ticket, performedBy,
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

        foreach (var recipient in to)
        {
            await SendEmailAsync(recipient, subject, body);
        }
    }

    /// <summary>
    /// Trims, drops blanks, and de-duplicates case-insensitively. Unlike the resolver this replaced,
    /// it adds nothing: the admin address is never merged into a trace-export recipient set, and a
    /// caller that supplies nothing gets no send rather than a silent fallback to some other mailbox.
    /// </summary>
    internal static IReadOnlyList<string> NormalizeRecipients(IEnumerable<string?>? recipients)
    {
        if (recipients is null)
            return [];

        return recipients
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Splits an operator-typed recipient box into addresses and reports the malformed ones.
    ///
    /// Comma or semicolon separated; the accepted set is exactly what
    /// <see cref="NormalizeRecipients"/> would keep, so what the page validates is what the send
    /// uses. A cleared box is valid and yields no addresses (plan D4: the pre-fill is a default, not
    /// a floor). Format only - no domain allow-listing, because the mail carries a login-gated link
    /// rather than the data (plan D4, "no domain allow-listing").
    /// </summary>
    internal static IReadOnlyList<string> ParseRecipientInput(string? input, out IReadOnlyList<string> invalid)
    {
        var bad = new List<string>();
        invalid = bad;

        if (string.IsNullOrWhiteSpace(input))
            return [];

        var candidates = input.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries);
        var good = new List<string>(candidates.Length);
        foreach (var candidate in candidates)
        {
            var trimmed = candidate.Trim();
            if (trimmed.Length == 0)
                continue;
            if (IsPlausibleAddress(trimmed))
                good.Add(trimmed);
            else
                bad.Add(trimmed);
        }

        return NormalizeRecipients(good);
    }

    /// <summary>
    /// A deliberately loose shape check: one at-sign, something either side, a dot in the domain, no
    /// whitespace. Rejecting valid-but-unusual addresses would block an operator from a delivery
    /// they are entitled to, and the address is only ever used as an SMTP recipient here.
    /// </summary>
    private static bool IsPlausibleAddress(string value)
    {
        if (value.Any(char.IsWhiteSpace))
            return false;

        var at = value.IndexOf('@');
        if (at <= 0 || at != value.LastIndexOf('@') || at == value.Length - 1)
            return false;

        var domain = value[(at + 1)..];
        var dot = domain.IndexOf('.');
        return dot > 0 && dot < domain.Length - 1;
    }

    /// <summary>
    /// The absolute URL of the Downloadable Reports page, or null when it cannot be built.
    ///
    /// Returns null - never a relative path - when Application:PublicBaseUrl is unset or is not an
    /// absolute URI (openreview F3). An email client has no origin to resolve a relative path
    /// against, so a bare "/message-analysis/reports" href renders as a dead link, which is worse
    /// than no link: it reads as a broken app and gives the operator nothing to act on. The caller
    /// falls back to prose. Deliberately does NOT guess a scheme and host, and deliberately does not
    /// fail the send - the job has already completed by this point and a mail-formatting problem
    /// must never change a job result.
    /// </summary>
    internal string? ResolveReportsUrl()
    {
        var baseUrl = _config["Application:PublicBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            _logger.LogWarning(
                "Application:PublicBaseUrl is not configured; the Message Analysis export email will describe the reports page in prose instead of linking to it");
            return null;
        }

        baseUrl = baseUrl.Trim();
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed))
        {
            _logger.LogWarning(
                "Application:PublicBaseUrl '{BaseUrl}' is not an absolute URL; omitting the link from the Message Analysis export email rather than emitting one an email client cannot resolve",
                baseUrl);
            return null;
        }

        return $"{parsed.ToString().TrimEnd('/')}/{MessageTraceReportsPath}";
    }

    /// <summary>
    /// The ready-and-linked body. Extracted from the send so it is assertable without SMTP.
    /// Every interpolated value is HTML-encoded.
    /// </summary>
    internal static string BuildMessageTraceReadyBody(
        string? reportsUrl,
        string appName,
        int messageCount,
        string ticket,
        string performedBy,
        DateTime expiresAtUtc,
        string generatedAt)
    {
        var h = (string s) => WebUtility.HtmlEncode(s ?? "");
        var where = reportsUrl is null
            ? $@"<p>Sign in to {h(appName)} and open the <strong>Downloadable Reports</strong> page
           (Message Analysis) to download it.</p>"
            : $@"<p><a href=""{h(reportsUrl)}"">Open the Downloadable Reports page</a> to download it.</p>";

        return $@"<html>
<body style=""font-family: Segoe UI, Arial, sans-serif; color: #222;"">
    <div style=""max-width: 640px; margin: 0 auto;"">
        <h2>Message Analysis - Delivery Detail Export</h2>
        <p>The delivery-detail export you requested is ready.</p>
        {where}
        <p>You will be asked for a ticket number when you download it; the ticket is recorded with
           the download for audit. Downloading requires your Windows sign-in and the Trace Search
           permission in Message Analysis - the export is not attached to this email.</p>
        <table style=""border-collapse: collapse;"" cellpadding=""6"">
            <tr><td><strong>Messages</strong></td><td>{messageCount}</td></tr>
            <tr><td><strong>Ticket</strong></td><td>{h(ticket)}</td></tr>
            <tr><td><strong>Requested by</strong></td><td>{h(performedBy)}</td></tr>
            <tr><td><strong>Generated</strong></td><td>{h(generatedAt)}</td></tr>
            <tr><td><strong>Available until</strong></td><td>{h(expiresAtUtc.ToString("yyyy-MM-dd"))} (UTC)</td></tr>
        </table>
        <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
    </div>
</body>
</html>";
    }

    /// <summary>The save-failed body: no link, because there is nothing to download.</summary>
    internal static string BuildMessageTraceFailureBody(
        int messageCount,
        string ticket,
        string performedBy,
        string generatedAt)
    {
        var h = (string s) => WebUtility.HtmlEncode(s ?? "");

        return $@"<html>
<body style=""font-family: Segoe UI, Arial, sans-serif; color: #222;"">
    <div style=""max-width: 640px; margin: 0 auto;"">
        <h2>Message Analysis - Delivery Detail Export Failed</h2>
        <p>The delivery-detail export you requested could <strong>not be stored</strong>, so there is
           nothing to download. Please re-run the trace. If it fails again, contact your
           administrator - the server may be out of disk space or unable to write to the export
           directory.</p>
        <table style=""border-collapse: collapse;"" cellpadding=""6"">
            <tr><td><strong>Messages</strong></td><td>{messageCount}</td></tr>
            <tr><td><strong>Ticket</strong></td><td>{h(ticket)}</td></tr>
            <tr><td><strong>Requested by</strong></td><td>{h(performedBy)}</td></tr>
            <tr><td><strong>Attempted</strong></td><td>{h(generatedAt)}</td></tr>
        </table>
        <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
    </div>
</body>
</html>";
    }

    // ---- a Send As applied on one side of a synced mailbox whose other half is owed (owner ruling 2026-11-12) ------

    /// <summary>
    /// The words the half-applied mails are written in, for whichever half is owed: the side that has the right, the
    /// side that does not, and a sender's mailbox on each.
    /// </summary>
    /// <param name="Owed">The side still owed, as an adjective: "on-premises", "Exchange Online".</param>
    /// <param name="DoneWhere">Where the right was written: "in Exchange Online", "on-premises".</param>
    /// <param name="OwedWhere">Where it was not: "on-premises", "in Exchange Online".</param>
    /// <param name="WorksFrom">A sender's mailbox the right works from, in the administrators' words.</param>
    /// <param name="WorksFromSaidToPeople">The same, as the grantee and the owner are told it.</param>
    /// <param name="WorksFromPlural">The same, in the plural, for a subject line.</param>
    /// <param name="NotFrom">A sender's mailbox it does not work from yet.</param>
    private sealed record HalfAppliedWords(string Owed, string DoneWhere, string OwedWhere, string WorksFrom, string WorksFromSaidToPeople,
        string WorksFromPlural, string NotFrom)
    {
        public static HalfAppliedWords For(bool exchangeOnlineOwed) => exchangeOnlineOwed
            ? new("Exchange Online", "on-premises", "in Exchange Online", "an on-premises mailbox", "an on-premises mailbox",
                "on-premises mailboxes", "a cloud (Exchange Online) mailbox")
            : new("on-premises", "in Exchange Online", "on-premises", "a cloud mailbox", "a cloud (Exchange Online) mailbox",
                "cloud mailboxes", "an on-premises mailbox");
    }

    /// <summary>
    /// The administrators' follow-up for a Send As that one side of a synced mailbox confirmed and whose other half is
    /// not done: a mail of its own, beside the change's ordinary notification, naming the mailbox, the grantee and the
    /// reason.
    /// </summary>
    /// <param name="exchangeOnlineOwed">
    /// Which half is owed: false for the on-premises half of a cloud mailbox, true for the Exchange Online half of a
    /// mailbox that lives on-premises.
    /// </param>
    /// <param name="settledSideUnchanged">
    /// True when the side that is in order was already so before this change - the entry already in place for a grant,
    /// already absent for a removal - so the mail does not say this change granted, removed or confirmed it.
    /// </param>
    /// <param name="settledSideFoundAfterError">
    /// True when the side that is in order was found so after its write returned an error: it is in place, and nothing
    /// shows whether this change made it so - so the mail says neither that it was written nor that it already was.
    /// </param>
    /// <param name="owed">
    /// What is known of the other side (<see cref="SendAsOwed"/>): nothing was written there; its outcome is not
    /// known; or it was written and is not confirmed. The mail says whichever it is, and what to do about that one.
    /// </param>
    /// <param name="settledSideStillAllows">
    /// For a removal: what an entry the removal does not take - inherited, or for a wider right - still does on the side
    /// that is in order. The mails then say the entry was removed there, and that the grantee can, or may, still send.
    /// </param>
    public virtual async Task SendHalfOwedAdminNotificationAsync(string performedBy, string ipAddress, string targetMailbox,
        string grantee, bool isGrant, string reason, string ticketNumber, string? peopleNotTold = null, bool exchangeOnlineOwed = false,
        bool settledSideUnchanged = false, bool settledSideFoundAfterError = false, SendAsOwed owed = SendAsOwed.NotWritten,
        SendAsInherited settledSideStillAllows = SendAsInherited.None)
    {
        if (string.IsNullOrWhiteSpace(_adminEmail))
        {
            _logger.LogWarning("Admin notification email not configured, skipping the follow-up notification for a Send As half owed");
            return;
        }

        var (subject, body) = HalfOwedAdminMail(performedBy, ipAddress, targetMailbox, grantee, isGrant, reason, ticketNumber, peopleNotTold, exchangeOnlineOwed,
            settledSideUnchanged, settledSideFoundAfterError, owed, settledSideStillAllows);
        foreach (var email in SplitAddresses(_adminEmail))
            await SendEmailAsync(email, subject, body);
    }

    /// <summary>
    /// Tells the grantee of a Send As whose entry is in place on one side, and that sending from the other side's
    /// mailboxes may not work - or, for a removal, that an entry on the other side may still allow it - until IT
    /// completes the other half. Never that sending works: what was observed is the entry.
    /// </summary>
    /// <param name="owedWrittenNotConfirmed">
    /// True when the other half was written and is not confirmed (<see cref="SendAsOwed.WrittenNotConfirmed"/>): the
    /// mail says IT is checking it, not that it is still to be done.
    /// </param>
    /// <param name="settledSideStillAllows">As on <see cref="SendHalfOwedAdminNotificationAsync"/>.</param>
    public virtual async Task SendHalfAppliedUserNotificationAsync(string userEmail, string targetMailbox, string performedBy, bool isGrant,
        bool exchangeOnlineOwed = false, bool owedWrittenNotConfirmed = false, SendAsInherited settledSideStillAllows = SendAsInherited.None)
    {
        if (!_notifyUsers)
        {
            _logger.LogDebug("User notifications disabled, skipping notification to {Email}", userEmail);
            return;
        }

        var (subject, body) = HalfAppliedUserMail(targetMailbox, performedBy, isGrant, exchangeOnlineOwed, owedWrittenNotConfirmed, settledSideStillAllows);
        await SendEmailAsync(userEmail, subject, body);
    }

    /// <summary>The mailbox owner's copy of <see cref="SendHalfAppliedUserNotificationAsync"/>, naming the grantee.</summary>
    public virtual async Task SendHalfAppliedOwnerNotificationAsync(string ownerEmail, string grantedUser, string performedBy, bool isGrant,
        bool exchangeOnlineOwed = false, bool owedWrittenNotConfirmed = false, SendAsInherited settledSideStillAllows = SendAsInherited.None)
    {
        if (!_notifyUsers)
        {
            _logger.LogDebug("User notifications disabled, skipping notification to {Email}", ownerEmail);
            return;
        }

        var (subject, body) = HalfAppliedOwnerMail(grantedUser, performedBy, isGrant, exchangeOnlineOwed, owedWrittenNotConfirmed, settledSideStillAllows);
        await SendEmailAsync(ownerEmail, subject, body);
    }

    /// <param name="peopleNotTold">
    /// Null when the grantee and the mailbox owner were mailed that the other part is pending; otherwise why they
    /// were not, in a few words. The mail says whichever is true.
    /// </param>
    internal static (string Subject, string Body) HalfOwedAdminMail(string performedBy, string ipAddress, string targetMailbox,
        string grantee, bool isGrant, string reason, string ticketNumber, string? peopleNotTold = null, bool exchangeOnlineOwed = false,
        bool settledSideUnchanged = false, bool settledSideFoundAfterError = false, SendAsOwed owed = SendAsOwed.NotWritten,
        SendAsInherited settledSideStillAllows = SendAsInherited.None)
    {
        var w = HalfAppliedWords.For(exchangeOnlineOwed);

        // What is true of the side that is in order: written and confirmed by this change, as it already was, or found
        // so after its write returned an error - in place, with nothing to show whether this change made it so. A
        // removal there that leaves an entry it does not take is said of the entry, never of the right.
        var stillAllowed = !isGrant && settledSideStillAllows != SendAsInherited.None;
        var still = settledSideStillAllows == SendAsInherited.StillGrants;
        var done = settledSideFoundAfterError ? (isGrant ? "in place" : stillAllowed ? "entry absent" : "absent")
            : settledSideUnchanged ? (isGrant ? "already in place" : stillAllowed ? "entry already absent" : "already absent")
            : (isGrant ? "granted" : stillAllowed ? "entry removed" : "removed");
        var settled = settledSideFoundAfterError
            ? $"is {(isGrant ? "in place" : stillAllowed ? "absent as an entry" : "absent")} {w.DoneWhere}, where Exchange returned an error for the write and whether this change made it so is not known,"
            : settledSideUnchanged
            ? (isGrant ? $"was already in place {w.DoneWhere}, where this change wrote nothing,"
                : stillAllowed ? $"had no entry of its own {w.DoneWhere}, where this change removed nothing," : $"was already absent {w.DoneWhere}, where this change removed nothing,")
            : (isGrant ? $"was granted {w.DoneWhere} and confirmed,"
                : stillAllowed ? $"had its own entry removed {w.DoneWhere} and confirmed," : $"was removed {w.DoneWhere} and confirmed,");
        // What was observed of the side in order, for a grant: the grantee's own entry is there - never that sending
        // works, which a Deny on a group the grantee belongs to (not read) can still stop. Followed by where.
        var observed = $"An entry naming {grantee} (a Deny on a group they belong to is not read) is in place";
        var stillThere = !stillAllowed ? ""
            : $" An entry the removal does not take - inherited, or for a wider right - {(still ? "still lets" : "may still let")} {grantee} send as the mailbox from {w.WorksFrom}.";
        // The other side, by what is known of it. Three states, and each has its own words and its own next step: a
        // half that was not written is completed; one whose outcome is not known is checked before anything is done,
        // and is not said to have failed; one that was written and is not confirmed is checked for being in effect.
        var (owedHalf, heading) = owed switch
        {
            SendAsOwed.OutcomeUnknown => ($"{w.Owed} outcome not known", $"Follow-up needed: the {w.Owed} half of a Send As is not known"),
            SendAsOwed.WrittenNotConfirmed => ($"{w.Owed} half written, not confirmed", $"Follow-up needed: the {w.Owed} half of a Send As is not confirmed"),
            _ => ($"{w.Owed} half owed", $"Follow-up needed: the {w.Owed} half of a Send As is owed"),
        };
        var subject = $"[Exchange Admin] FOLLOW-UP - Send As {done} {w.DoneWhere}{(!stillAllowed ? "" : still ? " and still allowed there" : " and may still be allowed there")}, "
            + $"{owedHalf} - {targetMailbox} - Ticket #{ticketNumber}";
        var said = owed switch
        {
            SendAsOwed.OutcomeUnknown => isGrant
                ? $"Send As on {targetMailbox} for {grantee} {settled} and whether it was completed {w.OwedWhere} is NOT known: the write was sent there, and what became of it could not be established. "
                  + $"{observed} {w.DoneWhere}; what became of the {w.Owed} write is not known, so whether sending from {w.NotFrom} works is not known."
                : $"Send As on {targetMailbox} for {grantee} {settled} and whether the removal was completed {w.OwedWhere} is NOT known: the write was sent there, and what became of it could not be established. "
                  + $"An {w.Owed} entry may still let {grantee} send as the mailbox from {w.NotFrom}.",
            SendAsOwed.WrittenNotConfirmed => isGrant
                ? $"Send As on {targetMailbox} for {grantee} {settled} and the write was accepted {w.OwedWhere} as well, where it is NOT confirmed: the reason below says why. "
                  + $"{observed} {w.DoneWhere}; {w.OwedWhere} the write was accepted and its read-back does not confirm it, so sending from {w.NotFrom} may not work until the {w.Owed} entry has been checked."
                : $"Send As on {targetMailbox} for {grantee} {settled} and the removal was accepted {w.OwedWhere} as well, where it is NOT confirmed: the reason below says why. "
                  + $"An {w.Owed} entry that still shows may let {grantee} send as the mailbox from {w.NotFrom} until it is gone.",
            _ => isGrant
                ? $"Send As on {targetMailbox} for {grantee} {settled} but it was NOT completed {w.OwedWhere}. "
                  + $"{observed} {w.DoneWhere}; nothing was written {w.OwedWhere} (the reason below says why), so sending from {w.NotFrom} may not work until the {w.Owed} entry is added."
                : $"Send As on {targetMailbox} for {grantee} {settled} but the removal was NOT completed {w.OwedWhere}. "
                  + $"An {w.Owed} entry may still let {grantee} send as the mailbox from {w.NotFrom} until it is removed.",
        };
        var next = owed switch
        {
            SendAsOwed.OutcomeUnknown =>
                $"The change is recorded as undetermined, not as failed. Check the {w.Owed} entries for the grantee before anything else is done: the write may have taken. ",
            SendAsOwed.WrittenNotConfirmed =>
                $"The change is recorded as failed, with the {w.Owed} side marked not confirmed: the {w.Owed} write was accepted. Check the {w.Owed} entries for the grantee "
                + "against the reason below - an entry that does not show yet may only be late, and one a Deny puts in doubt is in effect only once that Deny is dealt with. ",
            _ => $"The change is recorded as failed. Complete the {w.Owed} half by hand, or run the change again once the cause is fixed. ",
        };
        var pending = owed == SendAsOwed.WrittenNotConfirmed ? "was accepted and is being checked" : "is pending";
        return (subject, PlainMail(heading, "#dc3545",
            [
                said + stillThere,
                next
                + (peopleNotTold is null
                    ? $"The grantee and the mailbox owner have been told that the {w.Owed} part {pending}."
                    : $"The grantee and the mailbox owner have NOT been told: {peopleNotTold.Trim().TrimEnd('.')}."),
            ],
            [
                ("Mailbox", targetMailbox), ("Grantee", grantee), ("Reason", reason), ("Ticket Number", ticketNumber),
                ("Performed By", performedBy), ("IP Address", ipAddress), ("Timestamp (UTC)", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")),
            ]));
    }

    /// <param name="owedWrittenNotConfirmed">
    /// The other part was written and is not confirmed: said as written and being checked, with what may not work
    /// meanwhile - never as a part still to be done.
    /// </param>
    /// <param name="settledSideStillAllows">As on <see cref="SendHalfOwedAdminNotificationAsync"/>.</param>
    internal static (string Subject, string Body) HalfAppliedUserMail(string targetMailbox, string performedBy, bool isGrant, bool exchangeOnlineOwed = false,
        bool owedWrittenNotConfirmed = false, SendAsInherited settledSideStillAllows = SendAsInherited.None)
    {
        var w = HalfAppliedWords.For(exchangeOnlineOwed);
        var waits = owedWrittenNotConfirmed ? "being checked" : "pending";
        var stillAllowed = !isGrant && settledSideStillAllows != SendAsInherited.None;
        var removed = stillAllowed ? "Send As Entry Removed" : "Mailbox Access Removed";
        var subject = isGrant
            ? $"Mailbox Access Granted - in place for {w.WorksFromPlural}, {w.Owed} {waits}"
            : $"{removed} - {w.Owed} removal {waits}";
        var entryForYou = $"The entry for you is in place {w.DoneWhere}, for sending from {w.WorksFromSaidToPeople}.";
        var entryRemoved = $"Your own Send As entry on the mailbox below has been removed {w.DoneWhere}, but another entry there "
            + $"{(settledSideStillAllows == SendAsInherited.StillGrants ? "still allows" : "may still allow")} you to send as this mailbox from {w.WorksFromSaidToPeople}.";
        var said = (isGrant, owedWrittenNotConfirmed) switch
        {
            (false, false) when stillAllowed => $"{entryRemoved} An {w.Owed} entry may still allow "
                + $"sending as this mailbox from {w.NotFrom} until IT completes the removal. IT has been told; you do not need to do anything.",
            (false, true) when stillAllowed => $"{entryRemoved} The {w.Owed} removal has been accepted as well, and IT is checking that it is in effect"
                + $": until then, an {w.Owed} entry may still allow sending as this mailbox from {w.NotFrom}. IT has been told; you do not need to do anything.",
            (true, false) => $"You have been granted Send As on the mailbox below. {entryForYou} "
                + $"Sending as this mailbox from {w.NotFrom} may not work until IT completes the {w.Owed} part. IT has been told; you do not need to do anything.",
            (true, true) => $"You have been granted Send As on the mailbox below. {entryForYou} "
                + $"The {w.Owed} part has been accepted as well, and IT is checking that it is in effect: until then, sending as this mailbox from {w.NotFrom} may not work. "
                + "IT has been told; you do not need to do anything.",
            (false, false) => $"Your Send As access to the mailbox below has been removed {w.DoneWhere}. An {w.Owed} entry may still allow "
                + $"sending as this mailbox from {w.NotFrom} until IT completes the removal. IT has been told; you do not need to do anything.",
            (false, true) => $"Your Send As access to the mailbox below has been removed {w.DoneWhere}. The {w.Owed} removal has been accepted as well, and IT is checking that it is in effect"
                + $": until then, an {w.Owed} entry may still allow sending as this mailbox from {w.NotFrom}. IT has been told; you do not need to do anything.",
        };
        return (subject, PlainMail(isGrant ? $"Mailbox Access Granted - {w.Owed} part {waits}" : $"{removed} - {w.Owed} removal {waits}",
            isGrant ? "#0078d4" : "#dc3545",
            [
                "Hello,", said,
                $"If you were unaware of this change or did not request this {(isGrant ? "access" : "removal")}, please contact the IT Service Desk immediately.",
            ],
            [
                ("Mailbox", targetMailbox), ("Permission", "SendAs"), (isGrant ? "Granted by" : "Removed by", performedBy),
                ("Date", DateTime.Now.ToString("MMMM dd, yyyy 'at' h:mm tt")),
            ]));
    }

    /// <param name="owedWrittenNotConfirmed">As on <see cref="HalfAppliedUserMail"/>.</param>
    /// <param name="settledSideStillAllows">As on <see cref="SendHalfOwedAdminNotificationAsync"/>.</param>
    internal static (string Subject, string Body) HalfAppliedOwnerMail(string grantedUser, string performedBy, bool isGrant, bool exchangeOnlineOwed = false,
        bool owedWrittenNotConfirmed = false, SendAsInherited settledSideStillAllows = SendAsInherited.None)
    {
        var w = HalfAppliedWords.For(exchangeOnlineOwed);
        var waits = owedWrittenNotConfirmed ? "being checked" : "pending";
        var stillAllowed = !isGrant && settledSideStillAllows != SendAsInherited.None;
        var removed = stillAllowed ? "A Send As Entry on Your Mailbox Has Been Removed" : "Access to Your Mailbox Has Been Removed";
        var subject = isGrant
            ? $"Access to Your Mailbox Has Been Granted - {w.Owed} part {waits}"
            : $"{removed} - {w.Owed} removal {waits}";
        var entryForThem = $"The entry for them is in place {w.DoneWhere}, for sending from {w.WorksFromSaidToPeople}.";
        var entryRemoved = $"The Send As entry for {grantedUser} on your mailbox has been removed {w.DoneWhere}, but another entry there "
            + $"{(settledSideStillAllows == SendAsInherited.StillGrants ? "still lets" : "may still let")} them send as your mailbox from {w.WorksFromSaidToPeople}.";
        var said = (isGrant, owedWrittenNotConfirmed) switch
        {
            (false, false) when stillAllowed => $"{entryRemoved} An {w.Owed} entry may still let them "
                + $"send as your mailbox from {w.NotFrom} until IT completes the removal.",
            (false, true) when stillAllowed => $"{entryRemoved} The {w.Owed} removal has been accepted as well, and IT is checking that it is in effect"
                + $": until then, an {w.Owed} entry may still let them send as your mailbox from {w.NotFrom}.",
            (true, false) => $"{grantedUser} has been granted Send As on your mailbox. {entryForThem} "
                + $"Sending as your mailbox from {w.NotFrom} may not work until IT completes the {w.Owed} part.",
            (true, true) => $"{grantedUser} has been granted Send As on your mailbox. {entryForThem} "
                + $"The {w.Owed} part has been accepted as well, and IT is checking that it is in effect: until then, sending as your mailbox from {w.NotFrom} may not work.",
            (false, false) => $"Send As on your mailbox has been removed for {grantedUser} {w.DoneWhere}. An {w.Owed} entry may still let them "
                + $"send as your mailbox from {w.NotFrom} until IT completes the removal.",
            (false, true) => $"Send As on your mailbox has been removed for {grantedUser} {w.DoneWhere}. The {w.Owed} removal has been accepted as well, and IT is checking that it is in effect"
                + $": until then, an {w.Owed} entry may still let them send as your mailbox from {w.NotFrom}.",
        };
        return (subject, PlainMail(isGrant ? $"Mailbox Access Granted - {w.Owed} part {waits}" : $"{(stillAllowed ? "Send As Entry Removed" : "Mailbox Access Removed")} - {w.Owed} removal {waits}",
            isGrant ? "#ffc107" : "#28a745",
            [
                "Hello,", said,
                "If you were unaware of this change, please contact the IT Service Desk immediately.",
            ],
            [
                ("User", grantedUser), ("Permission", "SendAs"), (isGrant ? "Granted by" : "Removed by", performedBy),
                ("Date", DateTime.Now.ToString("MMMM dd, yyyy 'at' h:mm tt")),
            ]));
    }

    /// <summary>A plain mail: a heading, paragraphs, and a table of details. Every value is HTML-encoded.</summary>
    private static string PlainMail(string heading, string headerColor, IReadOnlyList<string> paragraphs, IReadOnlyList<(string Label, string Value)> details)
    {
        var h = (string s) => WebUtility.HtmlEncode(s ?? "");
        var said = string.Concat(paragraphs.Select(p => $"<p>{h(p)}</p>"));
        var rows = string.Concat(details.Select(d => $"<tr><td>{h(d.Label)}</td><td>{h(d.Value)}</td></tr>"));
        return $@"<!DOCTYPE html>
<html>
<head>
    <style>
        body {{ font-family: Arial, sans-serif; color: #333; }}
        .header {{ background: {headerColor}; color: white; padding: 10px; }}
        .content {{ padding: 20px; }}
        table {{ border-collapse: collapse; width: 100%; }}
        td {{ padding: 8px; border-bottom: 1px solid #ddd; }}
        td:first-child {{ font-weight: bold; width: 150px; }}
    </style>
</head>
<body>
    <div class=""header""><h2>{h(heading)}</h2></div>
    <div class=""content"">
        {said}
        <table>{rows}</table>
        <p>This is an automated notification from Exchange Admin. Please do not reply to this email.</p>
    </div>
</body>
</html>";
    }

    private async Task SendEmailAsync(
        string to,
        string subject,
        string htmlBody,
        byte[]? attachmentBytes = null,
        string? attachmentFileName = null)
    {
        try
        {
            await SendEmailOrThrowAsync(to, subject, htmlBody, attachmentBytes, attachmentFileName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email to {To}: {Message}", to, ex.Message);
        }
    }

    /// <param name="transmitting">
    /// Called once, immediately before the message itself is handed to the mail server: a throw before it is certain to
    /// have sent nothing. Callers that do not ask are unaffected.
    /// </param>
    private async Task SendEmailOrThrowAsync(
        string to,
        string subject,
        string htmlBody,
        byte[]? attachmentBytes = null,
        string? attachmentFileName = null,
        Action? transmitting = null)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(_fromName, _fromAddress));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;

        var builder = new BodyBuilder { HtmlBody = htmlBody };
        if (attachmentBytes is not null && !string.IsNullOrWhiteSpace(attachmentFileName))
            builder.Attachments.Add(attachmentFileName, attachmentBytes);
        message.Body = builder.ToMessageBody();

        var client = new SmtpClient();
        var accepted = false;
        try
        {
            var secureOptions = _smtpUseSsl
                ? SecureSocketOptions.SslOnConnect
                : SecureSocketOptions.None;
            await client.ConnectAsync(_smtpHost, _smtpPort, secureOptions);

            if (!string.IsNullOrWhiteSpace(_smtpUser))
                await client.AuthenticateAsync(_smtpUser, _smtpPass);

            transmitting?.Invoke();
            await client.SendAsync(message);
            accepted = true;
            await AfterTheAcceptanceAsync(client, to, subject);
        }
        finally
        {
            // Once the mail was accepted, a client that fails to dispose changes nothing about the send.
            try
            {
                client.Dispose();
            }
            catch (Exception ex) when (accepted)
            {
                AuthorizationRecheck.Report(() =>
                    _logger.LogWarning("Disposing the SMTP client after a successful send to {To} failed: {Message}", to, ex.Message));
            }
        }
    }

    // What follows the mail server's acceptance of a message: cleanup only, none of which may report the send as failed.
    private async Task AfterTheAcceptanceAsync(SmtpClient client, string to, string subject)
    {

        // THE HANDOFF IS COMPLETE HERE. Everything below is cleanup, and a failure in cleanup
        // must not be reported as a failure to send.
        //
        // DisconnectAsync sends QUIT and waits for the server, which can throw on a dropped
        // connection AFTER the message has been accepted. This method's contract is "throws if
        // the mail was not handed over", and callers act on that: the cloud password reset
        // discards a live credential and audits a delivery failure when this throws. A failed
        // QUIT, or a log line that fails, would make it discard a password the owner had
        // already received.
        //
        // Absorbed rather than rethrown for every caller, not just that one: no caller of this
        // method wants a successful send reported as a failure because the socket closed badly
        // or a logging provider failed.
        try
        {
            await client.DisconnectAsync(true);
        }
        catch (Exception ex)
        {
            AuthorizationRecheck.Report(() =>
                _logger.LogWarning("SMTP disconnect after a successful send to {To} failed: {Message}", to, ex.Message));
        }

        AuthorizationRecheck.Report(() => _logger.LogInformation("Email sent to {To}: {Subject}", to, subject));
    }
}
