using ExchangeAdminWeb.Services;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The administrator notification of a permission change, as a test reads it: the rows it carries, matched in a
/// received call, and the mails a substitute mail service was asked to send, built as the service builds them.
/// </summary>
internal static class PermissionAdminMail
{
    /// <summary>A received call's rows: the target, the user and the permission; a null one is any.</summary>
    public static IReadOnlyDictionary<string, string> Rows(string? target, string? user, string? permission) =>
        Arg.Is<IReadOnlyDictionary<string, string>>(rows => Matches(rows, target, user, p => permission == null || p == permission));

    /// <summary>A received call's rows, the permission matched by <paramref name="permission"/>.</summary>
    public static IReadOnlyDictionary<string, string> Rows(string? target, string? user, Func<string, bool> permission) =>
        Arg.Is<IReadOnlyDictionary<string, string>>(rows => Matches(rows, target, user, permission));

    private static bool Matches(IReadOnlyDictionary<string, string> rows, string? target, string? user, Func<string, bool> permission) =>
        rows.Count == 3
        && rows.TryGetValue("Target Mailbox", out var t) && (target == null || t == target)
        && rows.TryGetValue("Affected User", out var u) && (user == null || u == user)
        && rows.TryGetValue("Permission Type", out var p) && permission(p);

    /// <summary>
    /// Every administrator notification <paramref name="email"/> was asked to send, as the service builds it from the
    /// arguments it was handed: its subject and its body.
    /// </summary>
    public static IReadOnlyList<(string Subject, string Body)> Sent(EmailService email) =>
        email.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync))
            .Select(call => call.GetArguments())
            .Select(a => EmailService.ModuleNotificationMail((string)a[0]!, (string)a[1]!, (string)a[2]!, (bool)a[3]!, (string)a[4]!,
                (IReadOnlyDictionary<string, string>)a[5]!, (string?)a[6], (bool)a[7]!))
            .ToList();
}
