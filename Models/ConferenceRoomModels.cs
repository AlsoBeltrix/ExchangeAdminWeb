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
    public string? MailTip { get; set; }
    public string RecipientTypeDetails { get; set; } = "";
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
    // that is not synced, for an apply refused before any write, and for an apply with no mail tip to write or clear
    // there. The audit gives it a row of its own, beside the tag's.
    public RoomTypeOnPremOutcome? OnPremMailTip { get; set; }

    // Set, with the step that refused, when a Room Type apply was refused before anything was sent to Exchange Online or
    // Active Directory because of the room's sync state or its on-premises preflight. The audit records it as refusedAt,
    // with mutationAttempted false. Null otherwise.
    public string? RefusedBeforeWrite { get; set; }

    // True when a write of the apply was sent and whether it was written is not known - an Exchange Online write whose
    // answer did not come back, or an on-premises write whose read-back could not be made: not a success, and not a change
    // known to have failed. The audit files the row Undetermined.
    public bool Undetermined { get; set; }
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

    /// <summary>Never started: the Exchange Online side did not complete, or - for the tag - a step of it failed.</summary>
    NotAttempted,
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
    public string? Error { get; set; }
}
