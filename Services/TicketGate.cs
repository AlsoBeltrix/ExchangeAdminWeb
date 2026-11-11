using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// A further check a ticket must pass once one was given, such as a lookup in a ticketing system. At most one is
/// registered; <see cref="TicketGate"/> asks it and nothing else does.
/// </summary>
public interface ITicketLookup
{
    /// <summary>Null when <paramref name="ticket"/> passes, otherwise the refusal as the operator reads it.</summary>
    Task<string?> RefusalAsync(string ticket);
}

/// <summary>What <see cref="TicketGate.CheckAsync"/> made of a typed ticket.</summary>
/// <param name="Ticket">The ticket as it is recorded: sanitized, "" when none was given.</param>
/// <param name="Refusal">Null when the write may go on, otherwise why it may not, as the operator reads it.</param>
public readonly record struct TicketCheck(string Ticket, string? Refusal);

/// <summary>
/// The one place a ticket passes before a write: the form it is recorded in (<see cref="Sanitize"/>), whether one
/// was given at all (<see cref="IsPresent"/>), and the check in front of the write (<see cref="CheckAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// A ticket is recorded as typed with every character that is never part of a ticket removed - control
/// characters, Unicode format characters such as a zero-width space or a bidi mark, and unpaired surrogates - then
/// trimmed. A pasted "INC0042" carrying a zero-width space is recorded as "INC0042"; it is not refused. Removing
/// every format character, not just one standing alone, also keeps a bidi mark from making a ticket that only
/// displays as "INC0042" a different record of the same click.
/// </para>
/// <para>
/// Present means: after sanitizing, at least one visible character remains. Visible means not white space,
/// and not a character that draws nothing by itself: a combining mark, an unassigned or private-use code
/// point. White space inside a ticket stays ("CHG 0042").
/// </para>
/// <para>
/// Deliberately not the ServiceNow shape (<see cref="ServiceNowService.TicketNumberPattern"/>): any ticket a
/// person typed is plain audit metadata, punctuation and spaces included, and the pattern guards only what is put
/// into a ServiceNow query. The check and the record use the same <see cref="Sanitize"/>d string, so they agree.
/// </para>
/// </remarks>
public sealed class TicketGate
{
    /// <summary>The words a missing ticket is refused with, everywhere.</summary>
    public const string RequiredMessage = "Ticket number is required";

    private readonly ITicketLookup? _lookup;

    /// <param name="lookup">The registered further check, or null when none is: presence is then the whole check.</param>
    public TicketGate(ITicketLookup? lookup = null) => _lookup = lookup;

    /// <summary>
    /// The check in front of a write. The ticket comes back sanitized either way. A required ticket that is not
    /// present is refused with <see cref="RequiredMessage"/>; an optional one may be empty. A ticket that was given
    /// is then put to the registered <see cref="ITicketLookup"/>, when there is one.
    /// </summary>
    public async Task<TicketCheck> CheckAsync(string? typed, bool required = true)
    {
        var ticket = Sanitize(typed);
        if (required && Problem(ticket) is { } missing)
            return new TicketCheck(ticket, missing);

        if (ticket.Length > 0 && _lookup is not null && await _lookup.RefusalAsync(ticket) is { } refused)
            return new TicketCheck(ticket, refused);

        return new TicketCheck(ticket, null);
    }

    /// <summary>
    /// The ticket as it is judged and recorded: <paramref name="typed"/> with every control character, Unicode
    /// format character and unpaired surrogate removed, then trimmed. Everything else is kept - white space inside
    /// the ticket, punctuation, and a combining mark on its base. "" for null.
    /// </summary>
    public static string Sanitize(string? typed)
    {
        if (string.IsNullOrEmpty(typed))
            return "";

        StringBuilder? kept = null;
        var rest = typed.AsSpan();
        var position = 0;
        while (!rest.IsEmpty)
        {
            var status = Rune.DecodeFromUtf16(rest, out var rune, out var consumed);
            var drop = status != OperationStatus.Done // an unpaired surrogate is not text at all
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format;
            if (drop)
                kept ??= new StringBuilder(typed, 0, position, typed.Length);
            else
                kept?.Append(rest[..consumed]);
            rest = rest[consumed..];
            position += consumed;
        }

        return (kept?.ToString() ?? typed).Trim();
    }

    /// <summary>
    /// True when <paramref name="ticket"/>, sanitized, is a ticket at all; see the class remarks. A button is
    /// enabled by this, so it and the check behind it agree.
    /// </summary>
    public static bool IsPresent([NotNullWhen(true)] string? ticket) => Problem(ticket) is null;


    /// <summary>
    /// Why <paramref name="ticket"/> is not a ticket: null when, sanitized, it is one, and <see cref="RequiredMessage"/>
    /// when nothing visible remains.
    /// </summary>
    public static string? Problem(string? ticket)
    {
        var rest = Sanitize(ticket).AsSpan();
        while (!rest.IsEmpty)
        {
            Rune.DecodeFromUtf16(rest, out var rune, out var consumed); // sanitized: every rune decodes
            rest = rest[consumed..];

            if (!Rune.IsWhiteSpace(rune) && !DrawsNothingAlone(Rune.GetUnicodeCategory(rune)))
                return null;
        }

        return RequiredMessage;
    }

    /// <summary>
    /// <see cref="Problem"/> in a caller's own words: null when present, <paramref name="whenMissing"/> when no visible
    /// ticket was given - for the checks that refuse a missing ticket in words of their own.
    /// </summary>
    public static string? Describe(string? ticket, string whenMissing) => Problem(ticket) is null ? null : whenMissing;

    private static bool DrawsNothingAlone(UnicodeCategory category) => category is
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or
        UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse;

    /// <summary>
    /// The refusal for a missing ticket, as a ServiceNow result, or null when one was given - for the
    /// pages whose check is <c>Refusal(ticket) ?? await ServiceNow.ValidateTicketAsync(ticket)</c>, with
    /// <c>ticket</c> already <see cref="Sanitize"/>d.
    /// </summary>
    public static TicketValidationResult? Refusal(string? ticket) =>
        Problem(ticket) is { } problem ? new TicketValidationResult { IsValid = false, Message = problem } : null;
}
