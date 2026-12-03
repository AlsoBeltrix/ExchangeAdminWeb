using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// The administrator notification of a permission change whose outcome is unknown. A bulk run's notices to the people it
/// affected - the trustee and the owner of the mailbox or calendar - are <see cref="PermissionChangeDigest"/>'s.
/// </summary>
/// <remarks>
/// Audit finding A24 wired the bulk runs to tell the trustee and the owner (the owner ruling is explicit that mailbox and
/// calendar permission changes notify the affected user). Sweep item 21 moved that notice from here (once per applied row,
/// from inside the loop) to <see cref="PermissionChangeDigest"/>: one mail per affected person after the loop.
/// </remarks>
public static class PermissionChangeNotifier
{
    /// <summary>
    /// What an administrator notification's action carries when an outcome that is not known sits beside a failure: the
    /// subject then reads FAILED, and this says part of the change may have been made all the same.
    /// </summary>
    public const string UnconfirmedSuffix = "_UNCONFIRMED";

    /// <summary>
    /// The action an administrator mail names, and whether its status is NOT CONFIRMED, for a change or a CSV run. When
    /// some outcome is not known and nothing failed, the status says NOT CONFIRMED and the action is left as it is, so the
    /// subject says it once. When a failure sits beside an outcome not known, the status is FAILED and the action is marked
    /// <see cref="UnconfirmedSuffix"/>, so the mail still says part of it may have been made. With no outcome unknown, the
    /// action as it is.
    /// </summary>
    public static (string Action, bool OutcomeUnknown) AdminMailOutcome(string action, bool anyNotKnown, bool anyFailed) =>
        !anyNotKnown ? (action, false) : anyFailed ? (action + UnconfirmedSuffix, false) : (action, true);

    /// <summary>
    /// Whether any right of <paramref name="requested"/> failed outright in <paramref name="result"/>: neither applied nor
    /// one whose outcome is not known. A success has none.
    /// </summary>
    public static bool AnyRightFailed(PermissionResult result, IEnumerable<string> requested) =>
        !result.Success && requested.Any(right =>
            result.AppliedRights?.Contains(right, StringComparer.OrdinalIgnoreCase) != true
            && result.UnconfirmedRights?.Contains(right, StringComparer.OrdinalIgnoreCase) != true);

    /// <summary>
    /// The rows a permission change's administrator notification carries beside its action and status: the mailbox or
    /// calendar, the user whose access it is, and the permission - for a CSV run, the file and its row count - and, when
    /// given, <paramref name="changes"/>: which rights were changed and which were already as asked.
    /// </summary>
    public static IReadOnlyDictionary<string, string> AdminMailRows(string targetMailbox, string affectedUser,
        string permissionType, string? changes = null)
    {
        var rows = new Dictionary<string, string>
        {
            ["Target Mailbox"] = targetMailbox,
            ["Affected User"] = affectedUser,
            ["Permission Type"] = permissionType,
        };
        if (changes is not null)
            rows["Changes"] = changes;
        return rows;
    }

    /// <summary>
    /// aud-a70 (15). The administrator notification of a single change its handler's catch files Undetermined - a write that
    /// may have been made, and so a mutating action administrators are told of (Constitution, Notifications): NOT CONFIRMED
    /// under its own action, the banner as its detail. Sent only when <paramref name="filed"/>
    /// is Undetermined: a failure before the write, or at the connection, wrote nothing. No user or owner notification - they
    /// say access changed, which nobody can say here. A throw is logged against the target, and the result stands.
    /// kd-44 added a notice to the user and the owner that the change could not be confirmed; the owner's ruling of 2026-10-27
    /// ("remove to affected target, keep to admin", <c>.agents/decisions.md</c>) took it out again: administrators alone.
    /// </summary>
    public static async Task NotifyAdminIfUnconfirmedAsync(AuditResult filed, EmailService email, string performedBy,
        string ipAddress, string action, string target, string user, string permissionType, string ticket, string detail,
        ILogger logger)
    {
        if (filed != AuditResult.Undetermined)
            return;

        try
        {
            await email.SendAdminNotificationAsync(performedBy, ipAddress, action, false, ticket,
                AdminMailRows(target, user, permissionType), detail, outcomeUnknown: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The administrator notification for {Target} could not be sent; the change stands", target);
        }
    }
}

/// <summary>
/// Sweep item 21. What a bulk permission run tells the people it affected: one mail per person, after the loop.
/// </summary>
/// <remarks>
/// The A24 fix notified the trustee and the owner from inside the loop, once per applied row, so a 200-row file could send
/// 400 mails one after another and a trustee granted fifty mailboxes got fifty. The owner's ruling of 2026-11-03
/// (<c>.agents/decisions.md</c>, "Bulk-run notifications"): one digest per affected person after the loop, and no mail for a
/// row Exchange treated as a no-op. Each row's changed rights are recorded as the row completes; <see cref="SendAsync"/>
/// sends, per trustee, one mail listing every mailbox or calendar granted or removed to them in the run, and per owner one
/// mail listing every change on their mailbox or calendar. A person with a single change gets the same mail a single-row
/// change sends. Addresses are grouped case-insensitively. Every send is attempted on its own: one failing does not
/// suppress another, and none can change a row's outcome - each row is already applied and audited.
/// </remarks>
public sealed class PermissionChangeDigest
{
    private readonly Dictionary<string, List<(string Target, string Permission)>> _byTrustee = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string User, string Permission)>> _byOwner = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _trusteeOrder = [];
    private readonly List<string> _ownerOrder = [];

    /// <summary>Records one row's change. Nothing changed (<paramref name="changedRights"/> empty) records nothing.</summary>
    /// <param name="changedRights">What the row changed: applied, and not answered by Exchange as a no-op.</param>
    /// <param name="trusteeLabel">How the target is named to the trustee.</param>
    /// <param name="ownerTarget">The mailbox or calendar owner's address.</param>
    /// <param name="user">The trustee.</param>
    /// <param name="trusteeNotified">False for a trustee that is no person to mail - a calendar's built-in entry: only the owner is told.</param>
    public void Record(IReadOnlyList<string> changedRights, string trusteeLabel, string ownerTarget, string user, bool trusteeNotified = true)
    {
        if (changedRights.Count == 0)
            return;

        var permType = string.Join("+", changedRights);

        if (trusteeNotified)
        {
            if (!_byTrustee.TryGetValue(user, out var granted))
            {
                _byTrustee[user] = granted = [];
                _trusteeOrder.Add(user);
            }
            granted.Add((trusteeLabel, permType));
        }

        if (!_byOwner.TryGetValue(ownerTarget, out var onTheirs))
        {
            _byOwner[ownerTarget] = onTheirs = [];
            _ownerOrder.Add(ownerTarget);
        }
        onTheirs.Add((user, permType));
    }

    /// <summary>Sends one mail per trustee and one per owner recorded. Never throws for a failed send.</summary>
    public async Task SendAsync(EmailService email, string performedBy, bool isGrant, ILogger logger)
    {
        foreach (var user in _trusteeOrder)
        {
            var changes = _byTrustee[user];
            try
            {
                if (changes.Count == 1)
                    await email.SendUserNotificationAsync(user, changes[0].Target, performedBy, changes[0].Permission, isGrant);
                else
                    await email.SendUserDigestNotificationAsync(user, changes, performedBy, isGrant);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to notify {User} of {Count} permission change(s) in a bulk run", user, changes.Count);
            }
        }

        foreach (var owner in _ownerOrder)
        {
            var changes = _byOwner[owner];
            try
            {
                if (changes.Count == 1)
                    await email.SendOwnerNotificationAsync(owner, changes[0].User, performedBy, changes[0].Permission, isGrant);
                else
                    await email.SendOwnerDigestNotificationAsync(owner, changes, performedBy, isGrant);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to notify the owner of {Target} of {Count} permission change(s) in a bulk run", owner, changes.Count);
            }
        }
    }
}
