using ExchangeAdminWeb.Services;
using Microsoft.Extensions.DependencyInjection;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The check in front of a ticketed write (<see cref="TicketGate.CheckAsync"/>). The box that feeds it is run in
/// <see cref="TicketBoxBindsOnInputTests"/>; the presence and sanitizing rules themselves are in <see cref="TicketPresenceTests"/>.
/// </summary>
public class TicketGateTests
{
    private const string Ticket = "INC0042";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u0001")]
    [InlineData("\u200B")]
    [InlineData("\u0301")] // a combining mark alone draws nothing
    public async Task ARequiredTicketThatIsMissing_IsRefusedInTheOneWording_AndTheLookupIsNotAsked(string? typed)
    {
        var lookup = new Lookup(refusal: null);

        var check = await new TicketGate(lookup).CheckAsync(typed);

        Assert.Equal("Ticket number is required", check.Refusal);
        Assert.Equal(TicketGate.Sanitize(typed), check.Ticket);
        Assert.Empty(lookup.Asked);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u200B")]
    public async Task AnOptionalTicketLeftEmpty_Passes_AndTheLookupIsNotAsked(string? typed)
    {
        var lookup = new Lookup(refusal: "never");

        var check = await new TicketGate(lookup).CheckAsync(typed, required: false);

        Assert.Null(check.Refusal);
        Assert.Equal("", check.Ticket);
        Assert.Empty(lookup.Asked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATicketThatWasGiven_ComesBackSanitized_AndWithNoLookupRegisteredNothingMoreIsChecked(bool required)
    {
        var check = await new TicketGate().CheckAsync("  INC\u200B0042\t", required);

        Assert.Null(check.Refusal);
        Assert.Equal(Ticket, check.Ticket);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARegisteredLookupThatRefuses_RefusesInItsOwnWords_AndIsAskedAboutTheSanitizedTicket(bool required)
    {
        var lookup = new Lookup(refusal: "That ticket is closed.");

        var check = await new TicketGate(lookup).CheckAsync(TicketPresenceTests.WithZeroWidthSpace(Ticket), required);

        Assert.Equal("That ticket is closed.", check.Refusal);
        Assert.Equal(Ticket, check.Ticket);
        Assert.Equal([Ticket], lookup.Asked);
    }

    [Fact]
    public async Task ARegisteredLookupThatPasses_LetsTheWriteGoOn()
    {
        var lookup = new Lookup(refusal: null);

        var check = await new TicketGate(lookup).CheckAsync(Ticket);

        Assert.Null(check.Refusal);
        Assert.Equal([Ticket], lookup.Asked);
    }

    [Fact]
    public async Task WithServiceNowSwitchedOff_EveryTicketThatWasGivenPasses_AndAMissingOneIsStillRefused()
    {
        var gate = new TicketGate(TestServiceNow.Dormant());

        Assert.Null((await gate.CheckAsync("anything at all")).Refusal);
        Assert.Equal(TicketGate.RequiredMessage, (await gate.CheckAsync(" ")).Refusal);
    }

    [Fact]
    public async Task WithServiceNowSwitchedOn_ATicketItDoesNotHoldIsRefusedInItsWords_AndAMissingOneNeverReachesIt()
    {
        var (serviceNow, requests) = TestServiceNow.Enabled("""{"result":[]}""");
        var gate = new TicketGate(serviceNow);

        Assert.Equal(TicketGate.RequiredMessage, (await gate.CheckAsync("")).Refusal);
        Assert.Empty(requests);

        Assert.Equal($"Ticket validation failed: Ticket {Ticket} not found in ServiceNow", (await gate.CheckAsync(Ticket)).Refusal);
        Assert.Single(requests);
    }

    [Fact]
    public async Task WithServiceNowSwitchedOn_ATicketThatIsNotItsShapeKeepsTheFormatRefusal()
    {
        var (serviceNow, requests) = TestServiceNow.Enabled("""{"result":[]}""");

        var check = await new TicketGate(serviceNow).CheckAsync("CHG 0042");

        Assert.Equal("Ticket validation failed: Ticket number must be letters and digits only.", check.Refusal);
        Assert.Empty(requests);
    }

    [Fact]
    public async Task TheContainerGivesTheGateTheRegisteredLookup_AndAGateWithNoneWhenNoneIsRegistered()
    {
        var lookup = new Lookup(refusal: "refused");
        using var with = new ServiceCollection().AddSingleton<ITicketLookup>(lookup).AddSingleton<TicketGate>().BuildServiceProvider();
        using var without = new ServiceCollection().AddSingleton<TicketGate>().BuildServiceProvider();

        Assert.Equal("refused", (await with.GetRequiredService<TicketGate>().CheckAsync(Ticket)).Refusal);
        Assert.Null((await without.GetRequiredService<TicketGate>().CheckAsync(Ticket)).Refusal);
    }

    private sealed class Lookup(string? refusal) : ITicketLookup
    {
        public List<string> Asked { get; } = [];

        public Task<string?> RefusalAsync(string ticket)
        {
            Asked.Add(ticket);
            return Task.FromResult(refusal);
        }
    }
}
