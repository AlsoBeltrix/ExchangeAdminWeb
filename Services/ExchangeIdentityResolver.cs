using System.Collections.ObjectModel;
using System.Management.Automation;

namespace ExchangeAdminWeb.Services;

public class ExchangeIdentityResolver : ExchangeServiceBase, IIdentityResolver
{
    public ExchangeIdentityResolver(ExoConnectionPool exoPool, DelineaService delineaService, ILogger<ExchangeIdentityResolver> logger, IConfiguration config)
        : base(exoPool, delineaService, logger, config["OnPremExchange:ServerUri"] ?? "") { }

    /// <inheritdoc />
    public async Task<ResolvedRecipient?> ResolveRecipientAsync(string identity)
    {
        // Deliberately NOT wrapped in a catch-all. This method's null return is consumed as
        // evidence that the recipient does not exist, and a caller may allow an operation on that
        // basis. Collapsing a failure into null here would let an EXO outage present as an
        // affirmative absence and un-protect a principal - or, as the object-id lookup that used to
        // sit here did, clear a self-grant (aud-a28y). Only a confirmed "not found" returns null;
        // everything else propagates.
        //
        // aud-a28x. A config or an enablement that cannot be read is said to be unreadable, not "not
        // configured": the fix is the store, not the Exchange Online Config page.
        if (!_exoPool.TryGetIsConfigured(out var configured))
            throw new InvalidOperationException("Exchange Online's module enablement or its module_config rows could not be read - cannot resolve recipient.");
        if (!configured)
            throw new InvalidOperationException("Exchange Online is not configured - cannot resolve recipient.");

        return await RunPooledQueryAsync<ResolvedRecipient?>((ps, tracker) =>
        {
            ps.AddCommand("Get-Recipient")
              .AddParameter("Identity", identity)
              .AddParameter("ErrorAction", "Stop");

            Collection<PSObject> results;
            try
            {
                results = Invoke(ps, tracker);
            }
            catch (Exception ex) when (IsRecipientNotFound(ex, identity))
            {
                // Affirmative absence: Exchange answered, and the answer is "no such recipient".
                _logger.LogInformation("Exchange Online reports no recipient for {Identity}", identity);
                return null;
            }

            return MapRecipient(results, identity);
        }, allowRetry: true);
    }

    /// <inheritdoc />
    public async Task<ResolvedRecipient?> ResolveRecipientByDirectoryObjectIdAsync(string externalDirectoryObjectId)
    {
        if (!Guid.TryParse(externalDirectoryObjectId?.Trim(), out var objectId) || objectId == Guid.Empty)
            throw new ArgumentException("A directory object id is a GUID.", nameof(externalDirectoryObjectId));

        // ResolveRecipientAsync's guards, for its reasons: an Exchange Online that cannot be asked is never an absence.
        if (!_exoPool.TryGetIsConfigured(out var configured))
            throw new InvalidOperationException("Exchange Online's module enablement or its module_config rows could not be read - cannot resolve recipient.");
        if (!configured)
            throw new InvalidOperationException("Exchange Online is not configured - cannot resolve recipient.");

        return await RunPooledQueryAsync<ResolvedRecipient?>((ps, tracker) =>
        {
            // A filter, not an identity: an identity is matched against every name a recipient has, and answers "no
            // such recipient" as an error. A filter on the object id matches that one property and answers none as none.
            ps.AddCommand("Get-Recipient")
              .AddParameter("Filter", DirectoryObjectIdFilter(objectId))
              .AddParameter("ErrorAction", "Stop");

            return MapRecipientOfDirectoryObject(Invoke(ps, tracker), objectId);
        }, allowRetry: true);
    }

    /// <summary>The <c>Get-Recipient -Filter</c> that matches the recipient of one directory object, and nothing else.</summary>
    internal static string DirectoryObjectIdFilter(Guid objectId) => $"ExternalDirectoryObjectId -eq '{objectId:D}'";

    /// <summary>
    /// <see cref="MapRecipient"/> for a lookup by directory object id: none is null, several fail the lookup, and the one
    /// must carry the object id that was asked for - a row under another id is not an answer to this question.
    /// </summary>
    internal static ResolvedRecipient? MapRecipientOfDirectoryObject(Collection<PSObject> results, Guid objectId)
    {
        var asked = objectId.ToString("D");
        var recipient = MapRecipient(results, $"directory object {asked}");
        if (recipient is null)
            return null;

        if (!Guid.TryParse(recipient.ExternalDirectoryObjectId?.Trim(), out var held) || held != objectId)
        {
            throw new InvalidOperationException(
                $"Exchange Online answered the lookup of directory object {asked} with a recipient under another directory object id.");
        }

        return recipient;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ExchangeGroupMember>> ReadGroupMembersAsync(string group)
    {
        // aud-a52. ResolveRecipientAsync's guards and its pool: an Exchange Online that cannot be read, or is not configured,
        // throws - never an empty membership - and the read is read-only, so a dead session may be retried once.
        if (!_exoPool.TryGetIsConfigured(out var configured))
            throw new InvalidOperationException("Exchange Online's module enablement or its module_config rows could not be read - cannot read the group's members.");
        if (!configured)
            throw new InvalidOperationException("Exchange Online is not configured - cannot read the group's members.");

        return await RunPooledQueryAsync<IReadOnlyList<ExchangeGroupMember>>(
            (ps, tracker) => ExchangeGroupMembers.Read(ps, group, pipeline => Invoke(pipeline, tracker)), allowRetry: true);
    }

    /// <summary>
    /// True only for Exchange's "no such recipient" terminating error about <paramref name="identity"/>, the recipient
    /// the lookup asked for. Every other exception is a failed lookup and must propagate - see the contract on
    /// <see cref="IIdentityResolver.ResolveRecipientAsync"/>.
    /// </summary>
    /// <remarks>
    /// Exchange reports an unknown recipient as a terminating error, not an empty result set. It is read as every other
    /// read in the app reads it (<see cref="ExchangeServiceBase.IsNotFound"/>): from the error record's structure, or
    /// from Exchange's own sentence when it is about the recipient asked for. An error that merely carries the words -
    /// about another object, or with no error record behind it - is a lookup that failed, never an absence.
    /// </remarks>
    internal static bool IsRecipientNotFound(Exception ex, string identity) => IsNotFound(ex, identity);

    /// <summary>
    /// Maps a Get-Recipient result set to a <see cref="ResolvedRecipient"/>. Separated from the
    /// pooled call so the absence/failure boundary is unit-testable without a live EXO session.
    /// </summary>
    internal static ResolvedRecipient? MapRecipient(Collection<PSObject> results, string identity)
    {
        // One identity names one recipient. Several rows are not an answer to take the first of: a caller binds a check,
        // and then a write, to what this returns, so an identity Exchange reads as more than one recipient fails the
        // lookup - as an ambiguous one - rather than naming whichever came first.
        if (results.Count > 1)
        {
            throw new InvalidOperationException(
                $"Exchange Online returned {results.Count} recipients for '{identity}': the identity is ambiguous, and none was taken.");
        }

        var recipient = results.FirstOrDefault();
        if (recipient == null)
            return null;

        var primary = recipient.Properties["PrimarySmtpAddress"]?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(primary))
        {
            // A recipient with no primary address cannot be re-resolved or matched against the
            // protected list. Returning null would report an affirmative absence for a recipient
            // that demonstrably exists - an un-protecting guess. Fail the lookup instead.
            throw new InvalidOperationException(
                $"Exchange Online returned a recipient for '{identity}' with no PrimarySmtpAddress.");
        }

        // aud-a2b hole 3. Sync state decides which rules can apply: a synced recipient is
        // re-resolved in AD so its group, OU and pattern rules run, a cloud-only one is matched
        // against the user rows alone. An unknown state used to read as cloud-only, which is the
        // branch that checks LESS - so the comment that called it conservative was wrong. A
        // recipient whose sync state cannot be read has not been resolved; fail the lookup, the
        // same way a missing primary address does above.
        var synced = IsDirSynced(recipient)
            ?? throw new InvalidOperationException(
                $"Exchange Online returned a recipient for '{identity}' without a readable IsDirSynced.");

        return new ResolvedRecipient(
            PrimarySmtpAddress: primary.Trim(),
            ExternalDirectoryObjectId: recipient.Properties["ExternalDirectoryObjectId"]?.Value?.ToString(),
            RecipientType: recipient.Properties["RecipientType"]?.Value?.ToString(),
            ExistsOnPrem: synced,
            ExchangeGuid: ReadExchangeGuid(recipient),
            RecipientGuid: ReadGuid(recipient, "Guid"),
            RecipientTypeDetails: recipient.Properties["RecipientTypeDetails"]?.Value?.ToString());
    }

    /// <summary>
    /// Exchange's mailbox GUID, or null when the recipient has none. Unlike
    /// <see cref="IsDirSynced"/>, null does not fail the lookup: a group or a contact legitimately
    /// has no mailbox GUID, and only a write bound to a mailbox needs one - where its absence
    /// refuses (aud-a2d, <see cref="ValidatedMailbox"/>). All zeros is Exchange's way of saying
    /// "none", so it is read as null; passing it through would bind a write to a zero GUID.
    /// Shared with <see cref="ExchangeServiceBase"/>'s read-back of a validated mailbox (aud-a2d),
    /// so the GUID a write is checked against is parsed exactly as the GUID the check carried.
    /// </summary>
    internal static Guid? ReadExchangeGuid(PSObject recipient) => ReadGuid(recipient, "ExchangeGuid");

    /// <summary>
    /// A GUID property of a recipient as Exchange returned it, or null when it is absent, unparseable or all zeros. The
    /// recipient's own <c>Guid</c> names the recipient itself - a mailbox, a mail user or a group alike.
    /// </summary>
    internal static Guid? ReadGuid(PSObject recipient, string property)
    {
        var value = recipient.Properties[property]?.Value;
        if (value is PSObject wrapped)
            value = wrapped.BaseObject;

        Guid? parsed = value switch
        {
            Guid g => g,
            string s when Guid.TryParse(s, out var p) => p,
            _ => null
        };

        return parsed == Guid.Empty ? null : parsed;
    }

    /// <summary>
    /// Exchange's directory-synced flag, or null when it is absent or unparseable. Null is not a
    /// third answer the caller may pick a branch for: <see cref="MapRecipient"/> fails the lookup
    /// on it.
    /// </summary>
    private static bool? IsDirSynced(PSObject recipient)
    {
        var value = recipient.Properties["IsDirSynced"]?.Value;
        return value switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => null
        };
    }
}
