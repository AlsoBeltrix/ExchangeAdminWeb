using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The one fail-closed authorization re-check: the caller's answer passes through, and a check that is missing, throws
/// or does not answer within its bound refuses, in the same words.
/// </summary>
public sealed class AuthorizationRecheckTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger = Substitute.For<ILogger>();

    private bool Warned() => _logger.ReceivedCalls().Any(call =>
        call.GetMethodInfo().Name == "Log" && Equals(call.GetArguments()[0], LogLevel.Warning));

    [Fact]
    public async Task AnOperatorStillAuthorized_IsNotRefused()
    {
        Assert.Null(await AuthorizationRecheck.RefusalAsync(() => Task.FromResult<string?>(null), _logger, "a test write"));
        Assert.False(Warned());
    }

    [Fact]
    public async Task TheCallersRefusal_IsHandedBackInItsOwnWords()
    {
        var refusal = await AuthorizationRecheck.RefusalAsync(() => Task.FromResult<string?>("Authorization denied."), _logger, "a test write");

        Assert.Equal("Authorization denied.", refusal);
    }

    [Fact]
    public async Task NoCheckHandedOver_Refuses()
    {
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten,
            await AuthorizationRecheck.RefusalAsync((Func<Task<string?>>?)null, _logger, "a test write"));
        Assert.True(Warned());
    }

    // ---- everything a write was allowed on, asked as one call -------------------------------------------------

    private const string Rule = "User: alex.morgan@example.test";
    private static readonly WriteRefusal NotServiced =
        new("The target is protected.", WriteRefusal.ProtectedPrincipalStep, $"Protected principal - matched rules: {Rule}");

    [Fact]
    public async Task AnAuthorityWhoseOperatorHoldsThePolicy_AllowsTheWrite()
    {
        var authority = WriteAuthorityStandIn.Allowing();

        Assert.Null(await AuthorizationRecheck.RefusalAsync(authority, _logger, "a test write"));
        Assert.Null(authority.ServicedNote);
    }

    [Fact]
    public async Task AnAuthorityWhoseOperatorNoLongerHoldsThePolicy_RefusesInThePolicysWords_AtTheAuthorizationStep()
    {
        var authority = WriteAuthorityStandIn.Permission(_ => false)
            .Requiring("Another", "Not reached.")
            .ForTarget(TargetProtection.NotProtected);

        var refusal = await AuthorizationRecheck.RefusalAsync(authority, _logger, "a test write");

        Assert.NotNull(refusal);
        Assert.Equal(WriteAuthorityStandIn.Denied, refusal.Message);
        Assert.Equal(WriteRefusal.AuthorizationStep, refusal.RefusedAt);
        Assert.False(refusal.CouldNotBeMade);
    }

    // Each policy stated is asked: the second one's refusal is its own words and its own record.
    [Fact]
    public async Task EveryPolicyStatedIsAsked_AndTheOneNotHeldRefuses()
    {
        var authority = WriteAuthorityStandIn.Permission(policy => policy == WriteAuthorityStandIn.Policy)
            .Requiring("Granular", "The granular permission is not held.", "Authorization denied - Granular")
            .ForTarget(TargetProtection.NotProtected);

        var refusal = await authority.AskAsync();

        Assert.NotNull(refusal);
        Assert.Equal("The granular permission is not held.", refusal.Message);
        Assert.Equal("Authorization denied - Granular", refusal.Recorded);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("throws")]
    public async Task AnAuthorityThatIsMissingOrCannotBeAsked_Refuses_AsACheckThatCouldNotBeMade(string how)
    {
        var authority = how == "none" ? null : WriteAuthorityStandIn.Throwing();

        var refusal = await AuthorizationRecheck.RefusalAsync(authority, _logger, "a test write");

        Assert.NotNull(refusal);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, refusal.Message);
        Assert.True(refusal.CouldNotBeMade);
        Assert.Equal(WriteRefusal.AuthorizationStep, refusal.RefusedAt);
    }

    // What a module adds beyond its policies is asked of the operator as read at that ask, after the policies.
    [Fact]
    public async Task WhatAModuleAdds_IsAskedOfTheOperatorReadAtThatAsk_AndItsRefusalIsTheAnswer()
    {
        var asked = new List<string?>();
        var authority = WriteAuthorityStandIn.Permission(_ => true)
            .Also(async ask =>
            {
                asked.Add(ask.Operator.Identity?.Name);
                return await ask.Holds("Level2") ? new WriteRefusal("Not at this level.", "LevelCheck") : null;
            })
            .ForTarget(TargetProtection.NotProtected);

        var refusal = await authority.AskAsync();

        Assert.Equal(["CONTOSO\\operator"], asked);
        Assert.NotNull(refusal);
        Assert.Equal("LevelCheck", refusal.RefusedAt);
    }

    // The first ask of a permission is the write's check; every later one, of it or of its authority, is a re-check,
    // and a refusal says which it was.
    [Fact]
    public async Task ARefusalSaysWhetherItWasFoundAtTheFirstCheckOrAtARecheck()
    {
        var holds = false;
        var permission = WriteAuthorityStandIn.Permission(_ => holds);

        var first = await permission.AskOperatorAsync();
        var second = await permission.ForTarget(TargetProtection.NotProtected).AskAsync();

        Assert.False(first.Granted);
        Assert.False(first.Refusal.AtRecheck);
        Assert.False(first.Refusal.Extra().ContainsKey(WriteRefusal.AtRecheckKey));
        Assert.NotNull(second);
        Assert.True(second.AtRecheck);
        Assert.Equal(true, second.Extra()[WriteRefusal.AtRecheckKey]);
        Assert.Equal(WriteRefusal.AuthorizationStep, second.Extra()["refusedAt"]);
        Assert.Equal(false, second.Extra()["mutationAttempted"]);
    }

    // ---- a protected target: who may service it is decided again at every ask ---------------------------------

    [Fact]
    public async Task AProtectedTargetItsOperatorMayService_IsAllowed_WithTheNoteOfTheGrant()
    {
        using var h = new AttributeEditorHarness();
        h.SetServicers(AttributeEditorHarness.ServicerSid);
        var authority = ServicerPermission().ForTarget(Protected(h));

        Assert.Null(await authority.AskAsync());
        Assert.Equal(
            $"Protected principal serviced by an authorised operator - matched rules: {Rule}; authorised by {AttributeEditorHarness.ServicerSid}",
            authority.ServicedNote);
    }

    // The realistic withdrawal: an administrator edits the module's servicer entry between two asks. The operator is
    // the same, and holds every policy; only an ask that decides the grant again refuses.
    [Fact]
    public async Task TheServicerEntryRemovedBetweenTwoAsks_RefusesTheSecond_InTheProtectedTargetsWords()
    {
        using var h = new AttributeEditorHarness();
        h.SetServicers(AttributeEditorHarness.ServicerSid);
        var authority = ServicerPermission().ForTarget(Protected(h));
        Assert.Null(await authority.AskAsync());

        h.SetServicers();
        var refusal = await authority.AskAsync();

        Assert.NotNull(refusal);
        Assert.Equal(NotServiced.Message, refusal.Message);
        Assert.Equal(NotServiced.Recorded, refusal.Recorded);
        Assert.Equal(WriteRefusal.ProtectedPrincipalStep, refusal.RefusedAt);
        Assert.True(refusal.AtRecheck);
    }

    // The entry changed to another group the operator is in: still serviced, and the note is the last ask's.
    [Fact]
    public async Task TheServicerEntryChangedBetweenTwoAsks_AllowsBoth_AndTheNoteNamesTheGrantOfTheLastAsk()
    {
        using var h = new AttributeEditorHarness();
        h.SetServicers(AttributeEditorHarness.ServicerSid);
        var authority = ServicerPermission().ForTarget(Protected(h));
        Assert.Null(await authority.AskAsync());

        h.SetServicers(AttributeEditorHarness.OperatorSid);
        Assert.Null(await authority.AskAsync());

        Assert.EndsWith($"authorised by {AttributeEditorHarness.OperatorSid}", authority.ServicedNote, StringComparison.Ordinal);
    }

    // An unreadable servicer entry says nothing about the grant: refused.
    [Fact]
    public async Task AServicerEntryThatCannotBeRead_Refuses()
    {
        using var h = new AttributeEditorHarness();
        h.SetServicers(AttributeEditorHarness.ServicerSid);
        var authority = ServicerPermission().ForTarget(Protected(h));
        h.SectionStore.ReadsFail = true;

        var refusal = await authority.AskAsync();

        Assert.NotNull(refusal);
        Assert.Equal(WriteRefusal.ProtectedPrincipalStep, refusal.RefusedAt);
        Assert.Null(authority.ServicedNote);
    }

    [Fact]
    public async Task ATargetThatIsNotProtected_NeedsNoGrant()
    {
        var authority = WriteAuthorityStandIn.Permission(_ => true).ForTarget(TargetProtection.NotAPrincipal("the test writes no principal"));

        Assert.Null(await authority.AskAsync());
        Assert.Throws<ArgumentException>(() => TargetProtection.NotAPrincipal(" "));
    }

    /// <summary>A permission whose operator holds every policy and is in the operator and servicer groups.</summary>
    private static WritePermission ServicerPermission()
    {
        var servicer = AttributeEditorHarness.Operator(AttributeEditorHarness.OperatorSid, AttributeEditorHarness.ServicerSid);
        return WriteAuthorityStandIn.Permission(_ => true, operatorNow: () => servicer);
    }

    private static TargetProtection Protected(AttributeEditorHarness h) =>
        TargetProtection.Protected(h.Servicers, "ADAttributeEditor", [Rule], qualifier: null, NotServiced);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACheckThatThrows_Refuses(bool throwsBeforeItsFirstAwait)
    {
        async Task<string?> Throwing()
        {
            if (!throwsBeforeItsFirstAwait)
                await Task.Yield();
            throw new InvalidOperationException("the section access store could not be read");
        }

        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, await AuthorizationRecheck.RefusalAsync(Throwing, _logger, "a test write"));
        Assert.True(Warned());
    }

    [Fact]
    public async Task ACheckThatDoesNotAnswerWithinItsBound_Refuses_AndTheWaitEnds()
    {
        var never = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var asking = AuthorizationRecheck.RefusalAsync(() => never.Task, _logger, "a test write", Short);
        var settled = await Task.WhenAny(asking, Task.Delay(Watchdog, TestContext.Current.CancellationToken));

        Assert.Same(asking, settled);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, await asking);
        Assert.True(Warned());

        // What the stalled check ends with afterwards is not read as an answer, and its fault is observed.
        never.SetException(new InvalidOperationException("answered too late"));
    }
}
