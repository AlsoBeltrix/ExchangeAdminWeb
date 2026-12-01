namespace ExchangeAdminWeb.Services;

/// <summary>
/// The on-premises account of the person a right is granted to or taken from, for a write on-premises Exchange makes:
/// the objectGUID of the one account the grantee is synced from, never the string the operator typed.
/// </summary>
/// <remarks>
/// Three answers, and a caller may not read one as another. <see cref="DirectoryObjectGuid"/> set: the account was bound.
/// <see cref="CloudOnly"/>: Exchange Online reports the grantee as not directory-synced, so there is no on-premises
/// account an on-premises entry could name. <see cref="Problem"/> set: the grantee is synced, or could not be read at
/// all, and no single account could be bound - the on-premises write is not made, and that is said.
/// </remarks>
public sealed record OnPremGrantee
{
    private OnPremGrantee(string? directoryObjectGuid, bool cloudOnly, string? problem)
    {
        DirectoryObjectGuid = directoryObjectGuid;
        CloudOnly = cloudOnly;
        Problem = problem;
    }

    /// <summary>The objectGUID of the grantee's on-premises account, when one was bound.</summary>
    public string? DirectoryObjectGuid { get; }

    /// <summary>True when Exchange Online reports the grantee as having no on-premises account.</summary>
    public bool CloudOnly { get; }

    /// <summary>Why no account was bound, when none was and the grantee is not cloud-only.</summary>
    public string? Problem { get; }

    /// <summary>
    /// Exchange Online's own GUID for the recipient this binding was made from: who the Exchange Online half of the change
    /// names, so both halves are for one grantee. Null when the binding was not made from a recipient.
    /// </summary>
    public Guid? ExchangeRecipient { get; init; }

    /// <summary>
    /// True when the account was bound on-premises and Exchange Online holds no recipient for it - asked by the account's
    /// own SID, never concluded from its names: the grantee exists on-premises only, so no Exchange Online entry could
    /// name them. Never set for a lookup that could not be made.
    /// </summary>
    public bool NotInExchangeOnline { get; private init; }

    public static OnPremGrantee Bound(string directoryObjectGuid) => new(directoryObjectGuid, false, null);

    /// <summary>An account bound on-premises that Exchange Online holds no recipient for (<see cref="NotInExchangeOnline"/>).</summary>
    public static OnPremGrantee OnPremOnly(string directoryObjectGuid) => new(directoryObjectGuid, false, null) { NotInExchangeOnline = true };

    public static OnPremGrantee NoOnPremAccount { get; } = new(null, true, null);

    public static OnPremGrantee Unbound(string problem) => new(null, false, problem);

    /// <summary>
    /// True when the binding found one of the Windows principals <see cref="ExchangeServiceBase.WellKnown"/> lists under a
    /// name that does not spell it: nothing was bound, and <see cref="Problem"/> says what the name resolved to and how to
    /// type that principal.
    /// </summary>
    public bool SelectedAWindowsPrincipal { get; private init; }

    /// <summary>No binding: the name resolved to a listed Windows principal it does not spell (<see cref="SelectedAWindowsPrincipal"/>).</summary>
    public static OnPremGrantee WindowsPrincipalSelected(string problem) => new(null, false, problem) { SelectedAWindowsPrincipal = true };
}

/// <summary>
/// What a Send As change on a directory-synced mailbox is handed for the side the mailbox does not live on: the
/// grantee's on-premises account and Exchange Online recipient, and the authorization re-check asked immediately before
/// a side is written.
/// </summary>
/// <param name="Grantee">The grantee as <see cref="PermissionValidator.BindGranteeOnPremAsync"/> bound them.</param>
/// <param name="Reauthorize">Null when the operator may still make the change; otherwise the refusal, and nothing more is written.</param>
/// <param name="MailboxAccount">
/// The mailbox's own on-premises account as <see cref="PermissionValidator.BindMailboxOnPremAsync"/> bound it, for a
/// mailbox whose target check bound none; null when the caller bound none, and the validated mailbox must then carry it.
/// For a mailbox that lives on-premises it is <see cref="PermissionValidator.BindMailboxOnBothSidesAsync"/>'s, whose
/// <see cref="OnPremGrantee.ExchangeRecipient"/> is the recipient that stands for the mailbox in Exchange Online.
/// </param>
public sealed record SendAsOnPrem(OnPremGrantee Grantee, Func<Task<string?>> Reauthorize, OnPremGrantee? MailboxAccount = null);
