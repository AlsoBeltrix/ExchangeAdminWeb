namespace ExchangeAdminWeb.Models;

/// <summary>What became of one side of a Send As change on a directory-synced cloud mailbox.</summary>
public enum SendAsSideState
{
    /// <summary>Written, and the read-back shows it (a grant) or no longer shows it (a removal).</summary>
    Confirmed,

    /// <summary>Nothing to change on this side: already in place for a grant, was not there for a removal.</summary>
    Unchanged,

    /// <summary>This side has no part in the change: the grantee has no account an entry on this side could name.</summary>
    NotNeeded,

    /// <summary>Nothing was sent to this side.</summary>
    NotAttempted,

    /// <summary>The write was sent and this side refused it.</summary>
    Failed,

    /// <summary>The write was accepted, and the read-back does not bear it out or could not be made.</summary>
    NotConfirmed,

    /// <summary>The write was sent and its session failed before this side answered.</summary>
    Unknown,
}

/// <summary>
/// One side of a Send As change on a directory-synced cloud mailbox: Exchange Online, or the mailbox's on-premises
/// account. Directory sync does not carry Send As, so the right counts as applied only when every side it needs is
/// <see cref="Settled"/>.
/// </summary>
/// <param name="Side"><see cref="ExchangeOnline"/> or <see cref="OnPremises"/>.</param>
/// <param name="State">What became of it.</param>
/// <param name="Reason">Why, for every state but <see cref="SendAsSideState.Confirmed"/>; null when there is nothing to add.</param>
public sealed record SendAsSide(string Side, SendAsSideState State, string? Reason = null)
{
    /// <summary>The objectGUID of the on-premises account this side was written to, when a write was sent to one.</summary>
    public string? DirectoryObject { get; init; }

    /// <summary>
    /// Who this side's commands named as the grantee: Exchange's own GUID for the recipient on the Exchange Online side,
    /// the objectGUID of the recipient's on-premises account on the on-premises side when a write was sent. Never typed.
    /// </summary>
    public string? Grantee { get; init; }

    /// <summary>
    /// What a settled side still has to say: a removal that is done, or had nothing to do, and leaves an inherited entry
    /// that still grants the right. Said after the side's state; it does not change it.
    /// </summary>
    public string? Note { get; init; }

    public const string ExchangeOnline = "Exchange Online";
    public const string OnPremises = "on-premises";

    /// <summary>Whether this side is as the change wants it: confirmed, nothing to change, or not needed.</summary>
    public bool Settled => State is SendAsSideState.Confirmed or SendAsSideState.Unchanged or SendAsSideState.NotNeeded;

    /// <summary>Whether a write was sent to this side. False for a side that was never asked to change anything.</summary>
    public bool Attempted => State is SendAsSideState.Confirmed or SendAsSideState.Failed or SendAsSideState.NotConfirmed
        or SendAsSideState.Unknown;

    /// <summary>This side in a few words, for a banner, a mail and a record: "Exchange Online: granted and confirmed".</summary>
    public string Describe(bool grant)
    {
        var reason = string.IsNullOrWhiteSpace(Reason) ? "" : $" ({Reason.Trim().TrimEnd('.')})";
        var note = string.IsNullOrWhiteSpace(Note) ? "" : $", but {Note}";
        return State switch
        {
            SendAsSideState.Confirmed => $"{Side}: {(grant ? "granted" : "removed")} and confirmed{note}",
            SendAsSideState.Unchanged => $"{Side}: {(grant ? "already in place" : "was not there")}, nothing changed{note}",
            SendAsSideState.NotNeeded => $"{Side}: not needed{reason}",
            SendAsSideState.NotAttempted => $"{Side}: NOT attempted{reason}",
            SendAsSideState.Failed => $"{Side}: FAILED{reason}",
            SendAsSideState.NotConfirmed => $"{Side}: NOT confirmed{reason}",
            _ => $"{Side}: outcome unknown{reason}",
        };
    }

    /// <summary>Both sides in one line: "Send As - Exchange Online: granted and confirmed; on-premises: granted and confirmed."</summary>
    public static string Summary(IReadOnlyList<SendAsSide> sides, bool grant) =>
        $"Send As - {string.Join("; ", sides.Select(side => side.Describe(grant)))}.";
}
