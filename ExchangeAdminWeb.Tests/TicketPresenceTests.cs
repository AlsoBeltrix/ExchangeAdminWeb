using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// kd-24. The shared ticket presence rule, and the one form a ticket is recorded in: the typed value with every control
/// character, format character and unpaired surrogate removed, then trimmed (.agents/decisions.md 2026-11-09). A ticket is
/// missing only when nothing visible remains. The pages' and services' own tests drive the rule through each gate; these
/// pin the rule itself.
/// </summary>
public class TicketPresenceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    [InlineData("\u0301")] // marks that draw nothing alone
    [InlineData("\u0301\u0302")]
    [InlineData("\uE000")] // private use
    [InlineData("\u0000")] // kd-24: control only
    [InlineData("\u0000\u0001\u001F")]
    [InlineData("\u007F")]
    [InlineData("\u200B")] // kd-48: format only - zero-width space, bidi marks, BOM, isolates
    [InlineData("\u200E\u200F")]
    [InlineData("\uFEFF")]
    [InlineData("\u202E\u2066")]
    [InlineData("\u200B \u200F")] // format characters around white space
    [InlineData("\u00AD")] // a soft hyphen alone
    public void ATicketWithNothingVisibleLeft_IsMissing(string? ticket)
    {
        Assert.False(TicketGate.IsPresent(ticket));
        Assert.Equal(TicketGate.RequiredMessage, TicketGate.Problem(ticket));
        Assert.Equal("Ticket number is required", TicketGate.RequiredMessage);
    }

    // 2026-11-09: a ticket carrying an invisible character is not refused; it is recorded with the character removed.
    [Theory]
    [InlineData("INC\u200B0042", "INC0042")] // a zero-width space inside a ticket
    [InlineData("INC0042\u200B", "INC0042")]
    [InlineData("\uFEFFINC0042", "INC0042")] // a byte-order mark
    [InlineData("INC\u202E0042", "INC0042")] // bidi marks
    [InlineData("\u200EINC0042\u200F", "INC0042")]
    [InlineData("INC\u00AD0042", "INC0042")] // a soft hyphen
    [InlineData("INC\u00000042", "INC0042")] // control characters
    [InlineData("INC0042\u0007", "INC0042")]
    [InlineData("CHG 0042", "CHG 0042")] // white space inside a ticket is kept
    [InlineData("INC0042 ", "INC0042")] // and trimmed at the ends
    [InlineData("\tINC0042\n", "INC0042")]
    [InlineData("INC0042 \u200B", "INC0042")] // trimmed after the strip, so the space the strip exposed goes too
    [InlineData("e\u0301-42", "e\u0301-42")] // a combining mark on its base letter is kept
    [InlineData("INC-0042/2", "INC-0042/2")]
    public void ATicketIsRecordedSanitized_AndIsPresent(string typed, string recorded)
    {
        Assert.Equal(recorded, TicketGate.Sanitize(typed));
        Assert.True(TicketGate.IsPresent(typed));
        Assert.Null(TicketGate.Problem(typed));
    }

    [Fact]
    public void AnUnpairedSurrogate_IsStripped()
    {
        // In a Fact rather than the theory above: theory data is serialized for the runner, and an unpaired
        // surrogate does not survive that - it arrives as U+FFFD, a visible character, and proves nothing.
        Assert.Equal("INC", TicketGate.Sanitize("INC\uD800"));
        Assert.Equal("INC0042", TicketGate.Sanitize("\uD800INC0042"));
        Assert.Equal("INC0042", TicketGate.Sanitize("INC\uDC000042"));
        Assert.True(TicketGate.IsPresent("INC\uD800"));
        Assert.False(TicketGate.IsPresent("\uDC00"));
        Assert.Equal(TicketGate.RequiredMessage, TicketGate.Problem("\uD800 \uDC00\uDC00"));
        Assert.Equal("INC\uD83D\uDE00", TicketGate.Sanitize("INC\uD83D\uDE00")); // a surrogate pair is one character, kept
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("\u200B", "")]
    [InlineData("INC0042", "INC0042")]
    public void Sanitize_GivesAStringForEveryInput(string? typed, string recorded) =>
        Assert.Equal(recorded, TicketGate.Sanitize(typed));

    [Theory]
    [InlineData("INC0042")]
    [InlineData("REQ1234567")]
    [InlineData("CHG 0042")]
    [InlineData("INC-0042/2")]
    [InlineData("\u00C9T\u00C9-42")] // kd-48: letters beyond ASCII are visible
    [InlineData("e\u0301")] // a combining mark after its base
    [InlineData("INC\uD83D\uDE00")] // a surrogate pair is one character
    public void ATicketAPersonTyped_IsPresent_AndRecordedAsTyped_PunctuationAndSpacesIncluded(string ticket)
    {
        // Validation off means any typed ticket is plain audit metadata (decision 2026-08-31), so
        // the rule must not quietly become the ServiceNow shape.
        Assert.True(TicketGate.IsPresent(ticket));
        Assert.Null(TicketGate.Problem(ticket));
        Assert.Equal(ticket, TicketGate.Sanitize(ticket));
    }

    // For the gates' own tests: a ticket that carries a zero-width space, and the form it must be recorded in.
    internal const string TypedWithZeroWidthSpace = "INC\u200B0042";
    internal const string RecordedSanitized = "INC0042";

    /// <summary><paramref name="ticket"/> as an operator might paste it: a zero-width space after its first three characters.</summary>
    internal static string WithZeroWidthSpace(string ticket) => ticket.Insert(3, ((char)0x200B).ToString());

    [Fact]
    public void WithZeroWidthSpace_CarriesOne_AndSanitizesBack()
    {
        Assert.Equal(TypedWithZeroWidthSpace, WithZeroWidthSpace(RecordedSanitized));
        Assert.Equal(RecordedSanitized.Length + 1, WithZeroWidthSpace(RecordedSanitized).Length);
        Assert.Equal(RecordedSanitized, TicketGate.Sanitize(WithZeroWidthSpace(RecordedSanitized)));
    }

    // A tripwire, reading the pages as text: a page that grew ticket handling of its own would still compile and
    // pass its own tests. Every page takes its ticket from the shared box and judges it by the shared gate.
    private static readonly string[] TicketVariables =
    [
        "ticketNumber", "bulkTicketNumber", "csvFinderTicket", "typeTicketNumber", "csvTypeTicket", "actionTicket",
        "memberTicketNumber", "formTicketNumber", "singleTicketNumber", "pendingActionTicket", "undoTicket", "ticketInput",
    ];

    // Pages that keep a ticket box of their own, each with its reason.
    private static readonly Dictionary<string, string> OwnTicketBox = new(StringComparer.Ordinal)
    {
        ["Comms10k.razor"] = "bound to a property that locks while a confirmation stands; the handler writes the cleaned ticket back into it",
    };

    [Fact]
    public void EveryPageTakesItsTicketFromTheSharedBox_AndJudgesItByTheSharedGate()
    {
        var pages = Directory.GetFiles(Path.GetDirectoryName(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "Home.razor"))!, "*.razor");
        var boxes = 0;
        foreach (var path in pages)
        {
            var name = Path.GetFileName(path);
            var text = File.ReadAllText(path);
            Assert.False(text.Contains("InvisibleCharacter", StringComparison.Ordinal),
                $"{name}: a ticket box still refuses an invisible character; it is sanitized instead.");
            Assert.False(text.Contains("ServiceNowService", StringComparison.Ordinal) || text.Contains("ServiceNow.ValidateTicketAsync", StringComparison.Ordinal),
                $"{name}: the page asks ServiceNow about a ticket itself; that is TicketGate.CheckAsync's to do.");

            foreach (var variable in TicketVariables)
            {
                Assert.False(text.Contains($"IsNullOrWhiteSpace({variable})", StringComparison.Ordinal),
                    $"{name}: the ticket {variable} is judged by string.IsNullOrWhiteSpace, not by TicketGate.");
                Assert.False(text.Contains($"{variable}.Trim()", StringComparison.Ordinal) || text.Contains($"{variable}?.Trim()", StringComparison.Ordinal),
                    $"{name}: the ticket {variable} is read trimmed, so the record can carry an invisible character.");
                if (OwnTicketBox.ContainsKey(name))
                    continue;

                Assert.False(System.Text.RegularExpressions.Regex.IsMatch(text, $"<input\b[^>]*@bind=\"{variable}\""),
                    $"{name}: the ticket {variable} has a hand-written box; use TicketBox, which hands the page the ticket sanitized.");
                Assert.False(text.Contains($"TicketGate.Sanitize({variable})", StringComparison.Ordinal),
                    $"{name}: the ticket {variable} is sanitized on the page; TicketBox has already done it.");
                if (text.Contains($"@bind-Value=\"{variable}\"", StringComparison.Ordinal))
                    boxes++;
                else
                    Assert.False(text.Contains($"TicketGate.IsPresent({variable})", StringComparison.Ordinal),
                        $"{name}: a button is enabled by the ticket {variable}, which no TicketBox is bound to.");
            }
        }

        Assert.True(boxes >= 30, $"only {boxes} ticket boxes were found; the scan is not reading the pages.");
    }
}
