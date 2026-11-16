namespace ExchangeAdminWeb.Services;

/// <summary>
/// A recipient as Exchange Online resolved it. Returned only when Exchange affirmatively
/// answered; a lookup that could not run throws instead (see
/// <see cref="IIdentityResolver.ResolveRecipientAsync"/>).
/// </summary>
/// <param name="PrimarySmtpAddress">
/// The canonical primary SMTP address. Exchange normalizes any secondary alias to this, which
/// is what lets the protected-principal check re-resolve an alias-addressed target against its
/// real identity.
/// </param>
/// <param name="ExistsOnPrem">
/// True when Exchange reports the recipient as backed by a synced on-premises directory object;
/// false when it reports it cloud-only. Never a guess: a recipient whose sync state Exchange did
/// not report makes the lookup throw (aud-a2b hole 3). "Undetermined" used to read as false,
/// which sent a synced recipient down the cloud-only branch and skipped its group and OU rules.
/// </param>
/// <param name="ExchangeGuid">
/// The mailbox GUID Exchange reports, or null when it reports none (groups, contacts and mail
/// users without a mailbox report all zeros, which is read as none). It names the mailbox an
/// Exchange write is bound to (aud-a2d). It is not how the protected-principal check finds the
/// mailbox's on-premises object: that is <paramref name="OnPremisesSid"/>.
/// </param>
/// <param name="RecipientTypeDetails">
/// Exchange's finer kind of the recipient, or null when it reported none (aud-a60). A Microsoft 365 group's
/// RecipientType names no group; this does (<c>GroupMailbox</c>).
/// </param>
/// <param name="RecipientGuid">
/// Exchange's own GUID for the recipient itself (its <c>Guid</c>), or null when it reported none. Every kind of recipient
/// has one - a group and a mail user as well as a mailbox - so it names a grantee to an Exchange write as the mailbox
/// GUID names a mailbox, where a typed string would be resolved again.
/// </param>
/// <param name="OnPremisesSid">
/// The objectSid of the on-premises account a synced recipient is synced from, canonical, when one was read; null
/// otherwise. Exchange Online does not report it - its <c>Get-User</c> <c>Sid</c> is a cloud-generated SID
/// (docs/ProtectedPrincipalIdentifiers-Plan.md I.1) - so <see cref="IIdentityResolver"/> never fills it. The
/// protected-principal check reads it from Microsoft Graph (<see cref="IOnPremisesSidSource"/>) and binds the target to
/// the one account in the forest that holds it (plan C.2).
/// </param>
public sealed record ResolvedRecipient(
    string PrimarySmtpAddress,
    string? ExternalDirectoryObjectId,
    string? RecipientType,
    bool ExistsOnPrem,
    Guid? ExchangeGuid = null,
    string? RecipientTypeDetails = null,
    string? OnPremisesSid = null,
    Guid? RecipientGuid = null)
{
    /// <summary>Whether Exchange reports a group, by either kind it gave (<see cref="ExchangeRecipientKinds.NamesAGroup"/>).</summary>
    public bool IsGroup => ExchangeRecipientKinds.NamesAGroup(RecipientType, RecipientTypeDetails);
}

/// <summary>Which recipients Exchange reports as groups (aud-a60).</summary>
public static class ExchangeRecipientKinds
{
    /// <summary>
    /// True when either kind Exchange gave names a group: one that carries "Group" - <c>GroupMailbox</c> (a Microsoft 365
    /// group, whose RecipientType is <c>UserMailbox</c>), <c>MailUniversalDistributionGroup</c>,
    /// <c>MailUniversalSecurityGroup</c>, <c>MailNonUniversalGroup</c>, <c>DynamicDistributionGroup</c> and the other group
    /// kinds - or <c>RoomList</c>.
    /// </summary>
    public static bool NamesAGroup(string? recipientType, string? recipientTypeDetails) =>
        CarriesGroup(recipientType) || CarriesGroup(recipientTypeDetails)
        || string.Equals(recipientTypeDetails?.Trim(), "RoomList", StringComparison.OrdinalIgnoreCase);

    private static bool CarriesGroup(string? kind) => kind?.Contains("Group", StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>
/// A lookup that Exchange Online answered with more than one recipient: the identity names no one recipient, and none
/// was taken. A failed lookup like any other - never an absence - that a caller can tell apart, to refuse naming the
/// identity and why instead of saying Exchange could not be asked.
/// </summary>
public sealed class AmbiguousRecipientException(string identity, int count) : InvalidOperationException(
    $"Exchange Online returned {count} recipients for '{identity}': the identity is ambiguous, and none was taken.")
{
    /// <summary>The identity that was asked for.</summary>
    public string Identity { get; } = identity;

    /// <summary>How many recipients Exchange Online answered with.</summary>
    public int Count { get; } = count;

    /// <summary>The refusal's reason, naming the identity: "'x' matches 2 recipients in Exchange Online".</summary>
    public string Said => $"'{Identity}' matches {Count} recipients in Exchange Online";
}

/// <summary>One member of an Exchange Online group, as Exchange reported it (aud-a52).</summary>
/// <param name="PrimarySmtpAddress">The member's primary address; null when Exchange reported none.</param>
/// <param name="ExternalDirectoryObjectId">The member's directory object id; null when Exchange reported none.</param>
/// <param name="IsDirSynced">Exchange's directory-synced flag for the member; null when it reported none.</param>
public sealed record ExchangeGroupMember(
    string? PrimarySmtpAddress,
    string? ExternalDirectoryObjectId,
    string? RecipientType,
    string? RecipientTypeDetails,
    bool? IsDirSynced)
{
    /// <summary>
    /// sweep-c item 18. The addresses of the cloud groups this member was reached through below the group that was read,
    /// outermost first; empty for the group's own member. Explanation only: the self-grant refusal names the path with it.
    /// </summary>
    public IReadOnlyList<string> Via { get; init; } = [];

    /// <summary>Whether Exchange reports a group, by either kind it gave (<see cref="ExchangeRecipientKinds.NamesAGroup"/>).</summary>
    public bool IsGroup => ExchangeRecipientKinds.NamesAGroup(RecipientType, RecipientTypeDetails);
}

/// <remarks>
/// There is deliberately no object-id-only lookup. <c>ResolveToObjectIdAsync</c> answered a lookup that could not run as
/// null, and the self-grant check took that null for "no such recipient" and cleared the grant (aud-a28y). Every caller asks
/// <see cref="ResolveRecipientAsync"/>, which throws instead.
/// </remarks>
public interface IIdentityResolver
{
    /// <summary>
    /// Resolves an identity through Exchange Online.
    /// </summary>
    /// <returns>
    /// The recipient, or <c>null</c> when Exchange affirmatively reported no such recipient.
    /// </returns>
    /// <exception cref="Exception">
    /// Thrown when the lookup could not be performed at all (EXO unreachable, not configured,
    /// credential failure). Callers MUST distinguish this from a <c>null</c> return: a failed
    /// lookup is not evidence of absence, and treating it as such would let an EXO outage
    /// un-protect a principal. See docs/ProtectedPrincipalResolution-Plan.md, Design.
    /// </exception>
    Task<ResolvedRecipient?> ResolveRecipientAsync(string identity);

    /// <summary>
    /// The one recipient Exchange Online holds for the directory object <paramref name="externalDirectoryObjectId"/>
    /// (the Entra object id): found by that id and by nothing else - no name, address or alias is read.
    /// </summary>
    /// <returns>The recipient, or <c>null</c> when Exchange answered that it holds none for that object.</returns>
    /// <exception cref="Exception">
    /// Thrown, as <see cref="ResolveRecipientAsync"/> throws, when the lookup could not be performed, when Exchange
    /// answers with more than one recipient or with one under another object id - and by a resolver that has no such
    /// lookup. Never null for a question that was not answered.
    /// </exception>
    Task<ResolvedRecipient?> ResolveRecipientByDirectoryObjectIdAsync(string externalDirectoryObjectId) =>
        throw new NotSupportedException("This resolver cannot look a recipient up by its directory object id.");

    /// <summary>
    /// The members of the Exchange Online group <paramref name="group"/>, read through every cloud group nested in it; a
    /// nested group synced from on-premises is listed and not read - its membership is the directory's (aud-a52).
    /// </summary>
    /// <returns>Every member Exchange reported, nested groups' members included; never null.</returns>
    /// <exception cref="Exception">
    /// Thrown when the membership could not be read in full: Exchange Online unreachable, unreadable or not configured, the
    /// group not found, a group of a kind the read does not expand, a dynamic distribution group Exchange reports no member of
    /// (aud-a72), a nested group without an address or a sync state, or
    /// more nested cloud groups than it follows (aud-a61: an exception of its own, so the refusal can name the bound). Never
    /// an empty list standing in for a read that did not complete: the self-grant check takes the answer for evidence.
    /// </exception>
    Task<IReadOnlyList<ExchangeGroupMember>> ReadGroupMembersAsync(string group);
}
