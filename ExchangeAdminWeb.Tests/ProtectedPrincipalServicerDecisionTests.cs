using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The servicer decision is made from the operator's token and the servicer entry alone: what is read only to write the
/// log line beside a grant cannot turn the grant into a refusal.
/// </summary>
public sealed class ProtectedPrincipalServicerDecisionTests : IDisposable
{
    private const string Module = "MailboxPermissions";

    private readonly RecheckBeforeWriteHarness _h = new();

    public void Dispose() => _h.Dispose();

    // A servicer holding the module's grant whose name throws when read: allowed, by the group that grants it, and not
    // answered as an entry that could not be read.
    [Fact]
    public void AServicerWhoseNameThrows_IsAllowed()
    {
        _h.SetServicers(Module, RecheckBeforeWriteHarness.ServicerGroup);

        var decision = _h.Servicers.Evaluate(
            RecheckBeforeWriteHarness.SignedInWithANameThatThrows(RecheckBeforeWriteHarness.OperatorSid), Module);

        Assert.True(decision.Allowed);
        Assert.False(decision.CouldNotBeRead);
        Assert.Equal(RecheckBeforeWriteHarness.ServicerGroup, decision.ServicerGroup);
    }

    // The same account without the grant is refused as before: a denial, not an entry that could not be read.
    [Fact]
    public void AnOperatorWithoutTheGrantWhoseNameThrows_IsDenied()
    {
        _h.SetServicers(Module, "S-1-5-21-1000-2000-3000-9999");

        var decision = _h.Servicers.Evaluate(
            RecheckBeforeWriteHarness.SignedInWithANameThatThrows(RecheckBeforeWriteHarness.OperatorSid), Module);

        Assert.False(decision.Allowed);
        Assert.False(decision.CouldNotBeRead);
    }
}
