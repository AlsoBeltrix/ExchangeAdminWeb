namespace ExchangeAdminWeb.Models;

public class RoomInfo
{
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string City { get; set; } = "";
    public string Building { get; set; } = "";
    public int Capacity { get; set; }
    public string Floor { get; set; } = "";
    public string FloorLabel { get; set; } = "";
    public string DisplayDeviceName { get; set; } = "";
    public string VideoDeviceName { get; set; } = "";
    public string CountryOrRegion { get; set; } = "";
    public string State { get; set; } = "";
    public string TimeZone { get; set; } = "";
    public string? CustomAttribute9 { get; set; }

    // The room's mail tip as Exchange Online reports it, its text alone; null for none. MailTipReported is false when
    // the read carried no mail tip at all, so that "none" is never read from a tip that was not reported.
    public string? MailTip { get; set; }
    public bool MailTipReported { get; set; }

    // Whether the room is synchronized from on-premises, as Exchange Online reports it; null when it did not say.
    public bool? Synced { get; set; }
    public string RecipientTypeDetails { get; set; } = "";
}

/// <summary>What a Room Type apply does with the mail tip a room holds.</summary>
public enum RoomMailTipAction
{
    /// <summary>The type has no mail tip and the room holds none: nothing is sent.</summary>
    None,

    /// <summary>The type's mail tip is set, on a room that holds none, holds that same text, or did not report its own.</summary>
    Set,

    /// <summary>The type's mail tip is set over a different one the room holds.</summary>
    Replace,

    /// <summary>The type has no mail tip, and the one the room holds is one a room type sets: it is cleared.</summary>
    Clear,

    /// <summary>The type has no mail tip, and the one the room holds does not match a room type's: it is left in place.</summary>
    Leave,

    /// <summary>
    /// The type has no mail tip, and the room's own was not reported by Exchange Online: nothing is cleared. A synced
    /// room whose mail tip on-premises Exchange did not return is <see cref="NotChecked"/>.
    /// </summary>
    NotRead,

    /// <summary>
    /// The room's mail tip could not be read on the side it is written on - on-premises Exchange could not be asked for
    /// a synced room's, or answered for the room without a mail tip value where the type has no mail tip to set over
    /// whatever is there: nothing is sent, and whether a mail tip was to be set, replaced or cleared is not known.
    /// </summary>
    NotChecked,

    /// <summary>
    /// A synced room's mail tip is not managed by this deployment: no on-premises Exchange server is set, so nothing
    /// of it is read or written. <see cref="RoomMailTipChange.New"/> is the type's mail tip when the type has one -
    /// it cannot be set - and null when the type has none.
    /// </summary>
    NotManaged,
}

/// <summary>Whether the mail tip write a Room Type apply planned was made.</summary>
public enum RoomMailTipOutcome
{
    /// <summary>The mail tip asked for is in place.</summary>
    Made,

    /// <summary>It was refused, withheld or never sent: the room's mail tip is as it was.</summary>
    NotMade,

    /// <summary>
    /// It was sent, and whether it was made could not be told; or the room's mail tip could not be read where it is
    /// written (<see cref="RoomMailTipAction.NotChecked"/>), so whether a change was due is not known.
    /// </summary>
    NotKnown,

    /// <summary>
    /// Nothing was read or written: a synced room's mail tip is not managed where no on-premises Exchange server is
    /// set (<see cref="RoomMailTipAction.NotManaged"/>). Not made, not cleared, and not a tip that could not be read.
    /// </summary>
    NotManaged,
}

/// <summary>
/// What a Room Type apply does with a room's mail tip: the <see cref="Action"/>, the text the room held
/// (<see cref="Previous"/>), the type's text (<see cref="New"/>), and whether the tip is written
/// <see cref="OnPremises"/> - a synced room's - or in Exchange Online. Decided once, from the tip read on the side it is
/// written on; the apply acts on it and the Type CSV preview shows it.
/// </summary>
public sealed record RoomMailTipChange(RoomMailTipAction Action, string? Previous, string? New, bool OnPremises)
{
    /// <summary>True when the apply sends a mail tip write.</summary>
    public bool Writes => Action is RoomMailTipAction.Set or RoomMailTipAction.Replace or RoomMailTipAction.Clear;

    /// <summary>True when the write takes away a text the room held: the audit records that text as the old value.</summary>
    public bool Changes => Action is RoomMailTipAction.Replace or RoomMailTipAction.Clear;

    /// <summary>What will happen to the mail tip, as the Type CSV preview says it for a row.</summary>
    public string Planned => Action switch
    {
        RoomMailTipAction.Set => Previous is null ? $"Set: {New}" : $"Set (the room already holds it): {New}",
        RoomMailTipAction.Replace => $"Replaced: '{Previous}' with '{New}'",
        RoomMailTipAction.Clear => $"Cleared: '{Previous}'",
        RoomMailTipAction.Leave => $"Left in place: '{Previous}' (does not match a mail tip the current room-type settings produce)",
        RoomMailTipAction.NotRead => "Not cleared: the room's mail tip was not reported",
        RoomMailTipAction.NotChecked => "Not checked: the room's mail tip could not be read where it is written",
        RoomMailTipAction.NotManaged => New is null
            ? "Not managed here: no on-premises Exchange server is set"
            : $"Not managed here: no on-premises Exchange server is set, so the type's mail tip cannot be set: {New}",
        _ => "None: the type has no mail tip and the room holds none",
    };
}

public enum RoomType
{
    Standard,
    Video,
    Restricted,
    Exception,
    CEO,
    Executive
}

/// <summary>
/// kd-28. A <see cref="RoomType"/> read from text by its NAME, and only by its name.
/// </summary>
/// <remarks>
/// Enum.TryParse takes a number for any enum, and a comma list it ORs into one value, defined or not: a CSV type of "4"
/// applied CEO - which removes every existing calendar permission - "9" wrote CustomAttribute9 "RoomType:9", and
/// "Video,Restricted" would have applied Exception. Rejecting digits and requiring Enum.IsDefined still lets the comma list
/// through, so the text has to be one of the names.
/// </remarks>
public static class RoomTypeNames
{
    /// <summary>
    /// True, with the type, when <paramref name="text"/>, trimmed, is one of the type names - exactly, or ignoring case when
    /// <paramref name="ignoreCase"/> is true. A number, a comma list, a blank or any other text is false.
    /// </summary>
    public static bool TryParse(string? text, bool ignoreCase, out RoomType type)
    {
        var name = text?.Trim();
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var candidate in Enum.GetValues<RoomType>())
        {
            if (string.Equals(candidate.ToString(), name, comparison))
            {
                type = candidate;
                return true;
            }
        }

        type = default;
        return false;
    }
}

public class RoomFinderPreviewRow
{
    public int RowIndex { get; set; }
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string City { get; set; } = "";
    public string Building { get; set; } = "";
    public int Capacity { get; set; }
    public string Floor { get; set; } = "";
    public string FloorLabel { get; set; } = "";
    public string DisplayDeviceName { get; set; } = "";
    public string VideoDeviceName { get; set; } = "";
    public string CountryOrRegion { get; set; } = "";
    public string State { get; set; } = "";
    public string TimeZone { get; set; } = "";
    public string RoomListName { get; set; } = "";
    public bool RoomListExists { get; set; }
    public bool IsLegacyRoomList { get; set; }
    // Set when a stray city-named list (e.g. "Durham Conference Rooms") exists that differs
    // from the building-named target. Drives an operator warning; nothing is auto-deleted.
    public string? StrayCityRoomListName { get; set; }
    public bool RoomResolved { get; set; }
    public string? ResolveError { get; set; }
    public List<string> Warnings { get; set; } = [];
}

public class RoomTypePreviewRow
{
    public int RowIndex { get; set; }
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    // Nullable: a preview row built for a parse/validation failure (skipped row,
    // invalid type, missing timezone) has no type. Without nullability the enum
    // defaulted to its first value, so failed rows rendered a phantom "Standard"
    // in the preview while the Status column said the type was empty/invalid.
    public RoomType? Type { get; set; }
    public string TimeZone { get; set; } = "";
    public string Site { get; set; } = "none";
    public string Arbiter { get; set; } = "";
    public bool RemoveExistingPermissions { get; set; }
    public string MailTip { get; set; } = "";

    // What the apply will do with the room's mail tip - set, replaced, cleared or left in place, with the texts - as the
    // preview's MailTip column says it for the row. The type's own tip alone for a room that was not read.
    public string MailTipAction { get; set; } = "";
    public string AdditionalResponse { get; set; } = "";
    public string CustomAttribute9Tag { get; set; } = "";
    public string DefaultCalPermission { get; set; } = "";
    public string AnonymousCalPermission { get; set; } = "";
    public List<string> BookInPolicyGroups { get; set; } = [];
    public List<CalendarPermissionPreview> CalendarPermissions { get; set; } = [];
    public bool RoomResolved { get; set; }
    public string? ResolveError { get; set; }
    public List<string> Warnings { get; set; } = [];
}

public class CalendarPermissionPreview
{
    public string User { get; set; } = "";
    public string AccessRights { get; set; } = "";
}

// -----------------------------------------------------------------------------
// CSV bulk-upload row models + parse results
//
// Email selection mirrors the working SetupRoomType.ps1 reference: take the
// first non-blank identifier column and hand it to Exchange (Get-Mailbox), which
// resolves SMTP, alias, DN, or canonical name. We do NOT require an '@' - real
// Exchange exports put a non-SMTP canonical name in the Identity column, and
// rejecting those was the cause of the "no Apply button" bug (rows silently
// dropped -> empty preview). See docs/ConferenceRooms-CsvFix-Plan.md.
// -----------------------------------------------------------------------------

public class FinderCsvRow
{
    public string Email { get; set; } = "";
    public string City { get; set; } = "";
    public string CountryOrRegion { get; set; } = "";
    public string State { get; set; } = "";
    public string Building { get; set; } = "";
    public int Capacity { get; set; } = 1;
    public string Floor { get; set; } = "";
    public string FloorLabel { get; set; } = "";
    public string DisplayDeviceName { get; set; } = "";
    public string VideoDeviceName { get; set; } = "";
    public string TimeZone { get; set; } = "";
}

public class TypeCsvRow
{
    public string Email { get; set; } = "";
    public string Type { get; set; } = "";
    public string TimeZone { get; set; } = "";
    public string Site { get; set; } = "none";
    public string Arbiter { get; set; } = "";
    public bool RemoveExistingPermissions { get; set; }
}

/// <summary>
/// One CSV data row's parse outcome: either a populated <see cref="Row"/>, or a
/// skip with a human-readable <see cref="SkipReason"/> (the row is never silently
/// dropped). <see cref="AvailableColumns"/> lists the header names found, to help
/// the user diagnose a wrong/missing identity column.
/// </summary>
public class FinderCsvParseResult
{
    public int RowIndex { get; set; }
    public FinderCsvRow? Row { get; set; }
    public string? SkipReason { get; set; }
    public List<string> AvailableColumns { get; set; } = [];
    public bool Skipped => Row == null;
}

/// <inheritdoc cref="FinderCsvParseResult"/>
public class TypeCsvParseResult
{
    public int RowIndex { get; set; }
    public TypeCsvRow? Row { get; set; }
    public string? SkipReason { get; set; }
    public List<string> AvailableColumns { get; set; } = [];
    public bool Skipped => Row == null;
}

public class RoomOperationResult
{
    public string Email { get; set; } = "";
    public bool Success { get; set; }
    // True when an earlier mutating step already committed but a later step failed, so the
    // room is left half-configured (e.g. Set-Place wrote EXO metadata, then the room-list or
    // AD step failed). Distinct from Success=false with no writes. Two-system, multi-step
    // applies are not transactional; the operator/audit record must show the real state
    // rather than a plain failure. Re-running the row is safe (every step is idempotent).
    public bool Partial { get; set; }
    public string Message { get; set; } = "";

    // The operator's permission, asked again immediately before a write, refused it: that write and every one after it
    // in the operation were not sent. Null when no ask refused. With nothing sent before it (Partial and WriteSent
    // false), the operation is the refusal it is: recorded as one, and mailed to no one.
    public ExchangeAdminWeb.Services.WriteRefusal? RecheckRefusal { get; set; }

    // A write command was sent to Exchange before the operation stopped, whatever it came to - refused, answered as
    // already in place, or not answered included. With it set, a refusal at a later ask is not the refusal of an
    // operation that sent nothing.
    public bool WriteSent { get; set; }

    // The on-premises room-list add was not made, nothing sent for it: the group the list's address leads to at the add is
    // not the group checked before the writes, or it can no longer be found and read as itself; the group is no longer in
    // the domain whose writable controller was located before the writes; or no writable controller of its domain could
    // be located for an add no preflight located one for. The row says the room was not added.
    public bool RoomListAddNotMade { get; set; }

    // What to check before re-running a step whose outcome is not known, when it is not the room in Exchange Online.
    public string? NotKnownCheck { get; set; }

    // The identity Exchange returned for a room list this operation created; null when it created none, or Exchange
    // returned none.
    public string? CreatedRoomListIdentity { get; set; }

    public List<RoomOperationStep> Steps { get; set; } = [];
    public bool AdAttributeFixRequired { get; set; }
    public string? AdAttributeDetail { get; set; }

    // The objectGUID of the Active Directory object an AD write in this operation changed -
    // Set-ADUser for City/State/Country, or Set-ADGroup on the on-prem room-list group's member
    // attribute (aud-a2j) - or null when no AD write ran or none succeeded (aud-a2g). Set by the
    // service the moment the write succeeds, so a later step failing (Partial) does not hide it. The
    // audit names a written directory object only from this; it used to name one on every Room
    // Finder row. Since aud-a2n not set for a membership confirmed only by the read-back, nor since
    // aud-a2q for City/State/Country so confirmed.
    public string? WrittenDirectoryObject { get; set; }

    // aud-a2n. Set when the on-prem room-list add's own write was refused, or reported an error, and
    // the group's member attribute read back afterwards held the room: the row succeeded on a
    // membership this operation is not known to have written, so WrittenDirectoryObject names
    // nothing for it and this says why, with the write's error text. The audit records it in that
    // place (ConferenceRoomService.MembershipConfirmedAuditKey). Null otherwise.
    public string? DirectoryMembershipConfirmed { get; set; }

    // aud-a2q. Set when the City/State/Country Set-ADUser reported an error and the attributes read
    // back afterwards held the values it wrote: the row succeeded on values this operation is not
    // known to have written, so WrittenDirectoryObject names nothing for them and this says why, with
    // the write's error text. The audit records it in that place
    // (ConferenceRoomService.AttributesConfirmedAuditKey). The sibling of DirectoryMembershipConfirmed.
    // Null otherwise.
    public string? DirectoryAttributesConfirmed { get; set; }

    // The on-premises side of a Room Type apply on a room synchronized from on-premises: what became of the room type
    // tag on the room's Active Directory account. Null for a room that is not synced, and for an apply refused before
    // any write - neither has an on-premises side. The audit gives it a row of its own.
    public RoomTypeOnPremOutcome? OnPremRoomType { get; set; }

    // The mail tip of a Room Type apply on a room synchronized from on-premises: what became of it on the room's
    // on-premises Exchange recipient, where it is written - Exchange Online refuses it for a synced room. Null for a room
    // that is not synced, for an apply refused before any write, and for an apply that read the room's mail tip there
    // and had none to write or clear. Not read when on-premises Exchange could not be asked for the room, or answered
    // for it without a mail tip value; not managed where no on-premises Exchange server is set. The audit gives it a
    // row of its own, beside the tag's.
    public RoomTypeOnPremOutcome? OnPremMailTip { get; set; }

    // What a Room Type apply decided to do with the room's mail tip, and the text the room held, on whichever side the
    // tip is written. Null for an apply refused, or failed, before the room's mail tip was read; not checked, with no
    // text, when a synced room's could not be read on-premises; not managed where no on-premises Exchange server is
    // set. Whether the write it names was made is the result's to say; the audit records the text it takes away as
    // the old value.
    public RoomMailTipChange? MailTip { get; set; }

    // Whether the mail tip write MailTip names was made, for an apply that planned one: made when it is in place, not
    // made when it was refused, withheld or never sent, not known when it was sent and its outcome could not be told.
    // Not known, too, for an apply that could not read a synced room's mail tip on-premises: whether a change was due
    // is not known. Not managed where no on-premises Exchange server is set. Null when the mail tip was read and the
    // apply planned no write. The audit records it beside the planned old and new values.
    public RoomMailTipOutcome? MailTipOutcome { get; set; }

    // The objectGUID of the Active Directory object a synced room's mail tip was written on, when the read-back showed
    // the write. Apart from WrittenDirectoryObject, which for a Room Type apply is the room type tag's alone: the two
    // writes go to the same account, and the audit names which of them an identifier belongs to.
    public string? MailTipWrittenDirectoryObject { get; set; }

    // Set, with the step that refused, when a Room Type apply was refused before anything was sent to Exchange Online or
    // Active Directory because of the room's sync state or its on-premises preflight. The audit records it as refusedAt,
    // with mutationAttempted false. Null otherwise.
    public string? RefusedBeforeWrite { get; set; }

    // True when a write of the apply was sent and whether it was written is not known - an Exchange Online write whose
    // answer did not come back, or an on-premises write whose read-back could not be made: not a success, and not a change
    // known to have failed. The audit files the row Undetermined.
    public bool Undetermined { get; set; }

    // What a Room Type apply that reached its writes came to, each kind of outcome apart. Null for an apply refused or
    // failed before any write, and for a Room Finder apply, whose message says it.
    public RoomWriteTally? Tally { get; set; }

    // What the apply found already in place rather than wrote, as the result says it: seen in place before the apply sent
    // anything for it, or answered by Exchange or the directory as already so - a calendar permission Exchange answered
    // was there, a removal it answered was not needed, a room already on its room list. Null when nothing was. It never
    // makes a success anything else.
    public string? AlreadyInPlace { get; set; }

    // The kinds of what AlreadyInPlace says, from a closed list: CalendarPermission, PermissionRemoval, RoomListMembership.
    public List<string> AlreadyInPlaceKinds { get; } = [];

    // At least one write of a Room Finder apply was answered as done by its own command. A write whose reply was lost, or
    // that reported an error, and that a read then showed in place is not one of them. A Room Type apply says the same in
    // its Tally.
    public bool ConfirmedWrite { get; set; }

    // What a Room Finder apply sent, got no answer or an error for, and then read back in place: in place, and who made it
    // so is not known. A Room Type apply says the same in its Tally.
    public List<string> InPlaceAfterLostReply { get; } = [];

    // At least one write of the apply was answered as done by its own command.
    public bool KnownWritten => ConfirmedWrite || Tally is { Written.Count: > 0 };

    // What the apply read back in place after a write that got no answer or an error, whichever kind of apply it was.
    public IReadOnlyList<string> InPlaceAfterLostReplyItems => Tally?.InPlaceAfterLostReply ?? InPlaceAfterLostReply;
}

/// <summary>
/// What one apply came to, each kind of outcome apart, in the words its result uses: what its own command was answered
/// as having written; what was in place before it sent anything for it, or was answered as already so; what it sent,
/// got no answer or an error for, and then read back in place; what was sent with its outcome not known; what was
/// refused or failed; and what was not attempted.
/// </summary>
public sealed class RoomWriteTally
{
    public List<string> Written { get; } = [];
    public List<string> AlreadyInPlace { get; } = [];
    public List<string> InPlaceAfterLostReply { get; } = [];
    public List<string> NotConfirmed { get; } = [];
    public List<string> FailedOrRefused { get; } = [];
    public List<string> NotAttempted { get; } = [];

    // The apply stopped at a write whose outcome is not known.
    public bool StoppedAtUnknown { get; set; }

    // Something the apply set out to do is known not done: refused, failed, or not attempted - whatever it was not
    // attempted for, a stop at a write whose outcome is not known included. Only an apply whose unanswered write is the
    // one thing not done has nothing known not done.
    public bool AnythingKnownNotDone => FailedOrRefused.Count > 0 || NotAttempted.Count > 0;

    /// <summary>
    /// An on-premises write, <paramref name="what"/>, counted by what became of it. One never sent - the write session
    /// could not connect, a check before it withheld it - is not attempted, never failed or refused, with its reason.
    /// </summary>
    public void Add(string what, RoomTypeOnPremOutcome side)
    {
        if (side is { State: RoomTypeOnPremState.Failed, Sent: false })
        {
            NotAttempted.Add(side.Reason is { Length: > 0 } reason ? $"{what} (not sent: {reason.Trim().TrimEnd('.')})" : what);
            return;
        }
        var kind = side.State switch
        {
            RoomTypeOnPremState.Written => Written,
            RoomTypeOnPremState.ConfirmedInPlace => InPlaceAfterLostReply,
            RoomTypeOnPremState.Unknown => NotConfirmed,
            RoomTypeOnPremState.Failed => FailedOrRefused,
            _ => NotAttempted,
        };
        kind.Add(what);
    }
}

/// <summary>
/// What became of one on-premises write of a Room Type apply on a synced room: the room type tag, on the room's Active
/// Directory account, or the mail tip, on its on-premises Exchange recipient.
/// </summary>
public enum RoomTypeOnPremState
{
    /// <summary>The write was sent and the value read back as written.</summary>
    Written,

    /// <summary>The write reported an error and the value read back in place all the same.</summary>
    ConfirmedInPlace,

    /// <summary>The value is not there: the write was refused before it was sent, or was sent and the read-back does not show it.</summary>
    Failed,

    /// <summary>The write was sent and its effect could not be read back.</summary>
    Unknown,

    /// <summary>
    /// Never started: the Exchange Online side did not complete, or - for the tag - a step of it failed; or the operator's
    /// permission, asked again before it, refused it or an earlier write.
    /// </summary>
    NotAttempted,

    /// <summary>
    /// Not read: the value could not be read on-premises, so nothing was sent and whether a change was due there is not
    /// known. The mail tip's, when on-premises Exchange could not be asked for the room or answered for it without a
    /// mail tip value.
    /// </summary>
    NotRead,

    /// <summary>
    /// Not managed: the mail tip of a synced room where no on-premises Exchange server is set. Nothing was read or
    /// sent, and nothing can be until a server is set.
    /// </summary>
    NotManaged,
}

/// <summary>
/// One on-premises write of a Room Type apply - the tag or the mail tip: its <see cref="State"/>, whether the write was
/// <see cref="Sent"/>, the <see cref="Reason"/> when the value is not confirmed written by this apply, and the objectGUID
/// of the <see cref="DirectoryObject"/> the write was sent to, when one was.
/// </summary>
public sealed record RoomTypeOnPremOutcome(RoomTypeOnPremState State, bool Sent, string? Reason, string? DirectoryObject)
{
    /// <summary>The outcome of the attribute write as the service's directory write reported it.</summary>
    public static RoomTypeOnPremOutcome Of(string? error, string? written, string? confirmed, bool sent, bool unknown, string? directoryObject) =>
        error is null
            ? written is not null
                ? new(RoomTypeOnPremState.Written, sent, null, written)
                : new(RoomTypeOnPremState.ConfirmedInPlace, sent, confirmed, sent ? directoryObject : null)
            : new(unknown ? RoomTypeOnPremState.Unknown : RoomTypeOnPremState.Failed, sent, error, sent ? directoryObject : null);
}

public class RoomOperationStep
{
    public string Stage { get; set; } = "";
    public bool Success { get; set; }

    // The step was sent and its outcome is not known: neither done nor failed. Success is false beside it.
    public bool NotConfirmed { get; set; }
    public string? Error { get; set; }
}
