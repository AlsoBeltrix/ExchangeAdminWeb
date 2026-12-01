namespace ExchangeAdminWeb.Models;

/// <summary>What became of one side of a Send As change on a directory-synced mailbox.</summary>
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
/// What an inherited allowing entry - one no removal takes away - still does on a side whose removal is settled.
/// </summary>
public enum SendAsInherited
{
    /// <summary>None is left, or none that counts: nothing more to say.</summary>
    None,

    /// <summary>One is left and grants the right: the grantee can still send as the mailbox from this side.</summary>
    StillGrants,

    /// <summary>One is left beside a Deny that may override it: whether the grantee can still send from this side is in doubt.</summary>
    MayStillGrant,
}

/// <summary>
/// What is known of a side that is not as the change wants it, for everyone who is told the other side has the right:
/// three states, said in three ways, never one for another.
/// </summary>
public enum SendAsOwed
{
    /// <summary>Nothing was written there: the write was refused, or never sent. That half remains to be done.</summary>
    NotWritten,

    /// <summary>The write was sent and what became of it is not known: it is checked before anything else is done.</summary>
    OutcomeUnknown,

    /// <summary>The write was accepted and the read-back does not confirm it: it was written, and what is checked is whether it is in effect.</summary>
    WrittenNotConfirmed,
}

/// <summary>
/// One side of a Send As change on a directory-synced mailbox, wherever the mailbox lives: Exchange Online, or the
/// mailbox's on-premises account. Directory sync does not carry Send As, so the right counts as applied only when every
/// side it needs is <see cref="Settled"/>.
/// </summary>
/// <param name="Side"><see cref="ExchangeOnline"/> or <see cref="OnPremises"/>.</param>
/// <param name="State">What became of it.</param>
/// <param name="Reason">Why, for every state but <see cref="SendAsSideState.Confirmed"/>; null when there is nothing to add.</param>
public sealed record SendAsSide(string Side, SendAsSideState State, string? Reason = null)
{
    /// <summary>
    /// The object this side's write was bound to, when it was bound to one other than the mailbox itself: the objectGUID
    /// of the on-premises account on the on-premises side; on the Exchange Online side of a mailbox that lives
    /// on-premises, Exchange Online's own GUID for the recipient that stands for it there.
    /// </summary>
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

    /// <summary>
    /// For a removal settled on this side: what an inherited allowing entry left behind still does. <see cref="Note"/>
    /// carries the words; this is what everyone told of the removal is told by, so nobody reads it out of a sentence.
    /// </summary>
    public SendAsInherited Inherited { get; init; }

    public const string ExchangeOnline = "Exchange Online";
    public const string OnPremises = "on-premises";

    /// <summary>This side as a place a right is written or a sender's mailbox is: "in Exchange Online", "on-premises".</summary>
    public static string In(string side) => side == ExchangeOnline ? "in Exchange Online" : side;

    /// <summary>Whether this side is as the change wants it: confirmed, nothing to change, or not needed.</summary>
    public bool Settled => State is SendAsSideState.Confirmed or SendAsSideState.Unchanged or SendAsSideState.NotNeeded;

    /// <summary>
    /// True for a side found <see cref="SendAsSideState.Unchanged"/> by the write itself: the command was sent, and the
    /// side answered that there was nothing to change. False for one a read found so, before anything was sent.
    /// </summary>
    public bool AnsweredByTheWrite { get; init; }

    /// <summary>
    /// Whether a write naming the grantee was sent on this side: false for a side not attempted, not needed, or found
    /// unchanged by a read before anything was sent.
    /// </summary>
    public bool WriteSent => State is not (SendAsSideState.NotAttempted or SendAsSideState.NotNeeded)
        && !(State == SendAsSideState.Unchanged && !AnsweredByTheWrite);

    /// <summary>
    /// True for a side whose write returned an error and whose read-back then showed it as asked: it is in place, and
    /// nothing says whether this change made it so. Said as found, never as already there and never as changed.
    /// </summary>
    public bool FoundAfterError { get; init; }

    /// <summary>What is known of this side when it is not settled (<see cref="SendAsOwed"/>).</summary>
    public SendAsOwed Owed => State switch
    {
        SendAsSideState.Unknown => SendAsOwed.OutcomeUnknown,
        SendAsSideState.NotConfirmed => SendAsOwed.WrittenNotConfirmed,
        _ => SendAsOwed.NotWritten,
    };

    /// <summary>Whether a write was sent to this side. False for a side that was never asked to change anything.</summary>
    public bool Attempted => AnsweredByTheWrite || State is SendAsSideState.Confirmed or SendAsSideState.Failed
        or SendAsSideState.NotConfirmed or SendAsSideState.Unknown;

    /// <summary>This side in a few words, for a banner, a mail and a record: "Exchange Online: granted and confirmed".</summary>
    public string Describe(bool grant)
    {
        var reason = string.IsNullOrWhiteSpace(Reason) ? "" : $" ({Reason.Trim().TrimEnd('.')})";
        var note = string.IsNullOrWhiteSpace(Note) ? "" : $", but {Note}";
        return State switch
        {
            SendAsSideState.Confirmed => $"{Side}: {(grant ? "granted" : "removed")} and confirmed{note}",
            SendAsSideState.Unchanged when FoundAfterError => $"{Side}: {(grant ? "in place" : "not there")}{note}",
            SendAsSideState.Unchanged => $"{Side}: {(grant ? "already in place" : "was not there")}, nothing changed{note}",
            SendAsSideState.NotNeeded => $"{Side}: not needed{reason}",
            SendAsSideState.NotAttempted => $"{Side}: NOT attempted{reason}",
            SendAsSideState.Failed => $"{Side}: FAILED{reason}",
            SendAsSideState.NotConfirmed => $"{Side}: NOT confirmed{reason}",
            _ => $"{Side}: outcome unknown{reason}",
        };
    }

    /// <summary>
    /// What "confirmed" rests on for a grant, said wherever a side is called confirmed: each side is read for the
    /// grantee's own entries, so an entry for a group the grantee belongs to - a Deny among them - is not read.
    /// </summary>
    public const string WhatAConfirmedGrantRead = "Confirmed from the grantee's own entries; a Deny on a group the grantee belongs to is not read.";

    /// <summary>
    /// Both sides in one line: "Send As - Exchange Online: granted and confirmed; on-premises: granted and confirmed.",
    /// and for a grant a side confirmed, what that confirmation read (<see cref="WhatAConfirmedGrantRead"/>).
    /// </summary>
    public static string Summary(IReadOnlyList<SendAsSide> sides, bool grant) =>
        $"Send As - {string.Join("; ", sides.Select(side => side.Describe(grant)))}."
        + (grant && sides.Any(side => side.State == SendAsSideState.Confirmed) ? " " + WhatAConfirmedGrantRead : "");
}
