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

    // ---- either a policy or an alternative (RequiringEither) -------------------------------------------------

    private const string EitherPolicy = "AdminSettings";
    private const string NeitherHeld = "You are not authorized to configure this module.";
    private const string NeitherRecorded = "Authorization denied - neither the policy nor the module admin grant";

    // A permission that needs EitherPolicy or the alternative, over an authorization service that answers each policy by
    // the state stateOf gives it: held, denied, unreadable (failed on a store that could not be read) or throws.
    private static WritePermission Either(
        Func<string, string> stateOf, Func<WriteAsk, Task<WriteRefusal?>> otherwise,
        ExchangeAdminWeb.Authorization.CircuitRevocation? revocation = null) =>
        Answering(stateOf, revocation).RequiringEither(EitherPolicy, otherwise, NeitherHeld, NeitherRecorded);

    // A permission that requires nothing yet, over an authorization service that answers each policy by the state stateOf
    // gives it.
    private static WritePermission Answering(
        Func<string, string> stateOf, ExchangeAdminWeb.Authorization.CircuitRevocation? revocation = null)
    {
        var authState = Substitute.For<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(
            new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(WriteAuthorityStandIn.Operator())));
        var authorization = Substitute.For<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call => stateOf(call.ArgAt<string>(2)) switch
            {
                "held" => Task.FromResult(Microsoft.AspNetCore.Authorization.AuthorizationResult.Success()),
                "denied" => Task.FromResult(Microsoft.AspNetCore.Authorization.AuthorizationResult.Failed()),
                "unreadable" => Task.FromResult(Microsoft.AspNetCore.Authorization.AuthorizationResult.Failed(
                    Microsoft.AspNetCore.Authorization.AuthorizationFailure.Failed(
                        [new ExchangeAdminWeb.Authorization.AuthorizationStoreUnreadable(
                            Substitute.For<Microsoft.AspNetCore.Authorization.IAuthorizationHandler>(), "The policy's groups could not be read.")]))),
                "throws" => Task.FromException<Microsoft.AspNetCore.Authorization.AuthorizationResult>(
                    new InvalidOperationException("the authorization store could not be read")),
                var other => throw new ArgumentOutOfRangeException(nameof(stateOf), other, null),
            });
        return new WritePermission(authState, authorization, revocation ?? new ExchangeAdminWeb.Authorization.CircuitRevocation(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "an either-or write");
    }

    // The alternative's answer: confirmed (it grants), refused, unverified (it could not be decided), or it throws.
    private static Func<WriteAsk, Task<WriteRefusal?>> Alternative(string answer, List<string?> asked) => async ask =>
    {
        asked.Add(ask.Operator.Identity?.Name);
        await Task.Yield();
        return answer switch
        {
            "confirmed" => null,
            "refused" => new WriteRefusal("Not a module admin.", WriteRefusal.AuthorizationStep),
            "unverified" => new WriteRefusal(AuthorizationRecheck.UnreadableNothingWritten, WriteRefusal.AuthorizationStep),
            "throws" => throw new InvalidOperationException("the directory could not be asked"),
            _ => throw new ArgumentOutOfRangeException(nameof(answer), answer, null),
        };
    };

    // Every combination of the policy's answer and the alternative's, at the page's own ask and at the write's: held by
    // either - granted; the policy denied and the alternative refused - the denial, in the permission's words; a part that
    // could not be read without the other granting - the ask could not be made, never a denial, never a grant. The
    // alternative is asked only of an operator who does not hold the policy.
    [Theory]
    [InlineData("held", "confirmed", "granted")]
    [InlineData("held", "refused", "granted")]
    [InlineData("held", "unverified", "granted")]
    [InlineData("held", "throws", "granted")]
    [InlineData("denied", "confirmed", "granted")]
    [InlineData("denied", "refused", "denied")]
    [InlineData("denied", "unverified", "not made")]
    [InlineData("denied", "throws", "not made")]
    [InlineData("unreadable", "confirmed", "granted")]
    [InlineData("unreadable", "refused", "not made")]
    [InlineData("unreadable", "unverified", "not made")]
    [InlineData("unreadable", "throws", "not made")]
    [InlineData("throws", "confirmed", "granted")]
    [InlineData("throws", "refused", "not made")]
    public async Task RequiringEither_IsHeldByEither_DeniedOnlyWhenBothRefuse_AndOtherwiseCouldNotBeMade(
        string policy, string alternative, string expected)
    {
        var asked = new List<string?>();
        var permission = Either(_ => policy, Alternative(alternative, asked));

        var first = await permission.AskOperatorAsync();
        var atTheWrite = await permission.ForTarget(TargetProtection.NotAPrincipal("a test store")).AskAsync();

        Assert.Equal(policy == "held" ? Array.Empty<string?>() : ["CONTOSO\\operator", "CONTOSO\\operator"], asked);
        switch (expected)
        {
            case "granted":
                Assert.True(first.Granted);
                Assert.Null(atTheWrite);
                break;
            case "denied":
                Assert.False(first.Granted);
                Assert.Equal(NeitherHeld, first.Refusal.Message);
                Assert.Equal(NeitherRecorded, first.Refusal.Recorded);
                Assert.False(first.Refusal.CouldNotBeMade);
                Assert.NotNull(atTheWrite);
                Assert.Equal(NeitherHeld, atTheWrite.Message);
                Assert.Equal(WriteRefusal.AuthorizationStep, atTheWrite.RefusedAt);
                Assert.False(atTheWrite.CouldNotBeMade);
                Assert.True(atTheWrite.AtRecheck);
                break;
            default:
                Assert.False(first.Granted);
                Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, first.Refusal.Message);
                Assert.True(first.Refusal.CouldNotBeMade);
                Assert.NotNull(atTheWrite);
                Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, atTheWrite.Message);
                Assert.True(atTheWrite.CouldNotBeMade);
                Assert.True(atTheWrite.AtRecheck);
                break;
        }
    }

    // Only the policy named is the either-or: another policy the permission requires must still hold, whatever the
    // alternative answers.
    [Fact]
    public async Task RequiringEither_LeavesEveryOtherPolicyRequired()
    {
        var asked = new List<string?>();
        var authority = Either(_ => "denied", Alternative("confirmed", asked))
            .Requiring("Another", "The other permission is not held.")
            .ForTarget(TargetProtection.NotAPrincipal("a test store"));

        var refusal = await authority.AskAsync();

        Assert.NotNull(refusal);
        Assert.Equal("The other permission is not held.", refusal.Message);
        Assert.Single(asked);
    }

    // The alternative holds only its own requirement: the same policy also required plainly, in either order, must still
    // hold, whatever the alternative answers.
    [Theory]
    [InlineData("plain first")]
    [InlineData("either first")]
    public async Task RequiringEither_DoesNotHoldAPlainRequirementOfTheSamePolicy(string order)
    {
        const string plainDenied = "The Admin Settings permission is not held.";
        var asked = new List<string?>();
        var permission = order == "plain first"
            ? Answering(_ => "denied").Requiring(EitherPolicy, plainDenied)
                .RequiringEither(EitherPolicy, Alternative("confirmed", asked), NeitherHeld, NeitherRecorded)
            : Either(_ => "denied", Alternative("confirmed", asked)).Requiring(EitherPolicy, plainDenied);

        var refusal = await permission.ForTarget(TargetProtection.NotAPrincipal("a test store")).AskAsync();

        Assert.NotNull(refusal);
        Assert.Equal(plainDenied, refusal.Message);
        Assert.False(refusal.CouldNotBeMade);
    }

    // A requirement a module adds is answered by the policies themselves: one that asks the either-or's policy sees it
    // denied, though the alternative has granted the either-or.
    [Fact]
    public async Task RequiringEither_LeavesWhatAModuleAddsAskingThePolicyItself()
    {
        var asked = new List<string?>();
        bool? seen = null;
        var authority = Either(_ => "denied", Alternative("confirmed", asked))
            .Also(async ask =>
            {
                seen = await ask.Holds(EitherPolicy);
                return null;
            })
            .ForTarget(TargetProtection.NotAPrincipal("a test store"));

        Assert.Null(await authority.AskAsync());
        Assert.False(seen);
    }

    // A circuit marked revoked refuses before either is asked, in the permission's words: the alternative does not grant
    // what the mark has withdrawn.
    [Fact]
    public async Task RequiringEither_OnACircuitMarkedRevoked_Refuses_AndAsksNeither()
    {
        var revocation = new ExchangeAdminWeb.Authorization.CircuitRevocation();
        revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged);
        var asked = new List<string?>();
        var permission = Either(_ => "denied", Alternative("confirmed", asked), revocation);

        var first = await permission.AskOperatorAsync();

        Assert.False(first.Granted);
        Assert.Equal(NeitherHeld, first.Refusal.Message);
        Assert.False(first.Refusal.CouldNotBeMade);
        Assert.Empty(asked);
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

    // ---- a circuit marked revoked ----------------------------------------------------------------------------

    // The revalidation marks a circuit revoked before it replaces the principal the circuit holds. An ask made in
    // between finds an operator who is signed in and holds every policy; the mark refuses it, and no policy is asked.
    [Fact]
    public async Task AnAskOnACircuitMarkedRevoked_Refuses_ThoughThePrincipalItStillHoldsPassesEveryPolicy()
    {
        var revocation = new ExchangeAdminWeb.Authorization.CircuitRevocation();
        var asked = new List<string>();
        var permission = WriteAuthorityStandIn.Permission(
            policy =>
            {
                asked.Add(policy);
                return true;
            },
            revocation: revocation);
        var authority = permission.ForTarget(TargetProtection.NotProtected);
        Assert.Null(await authority.AskAsync());
        asked.Clear();

        revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged);
        var ofTheOperator = await permission.AskOperatorAsync();
        var ofTheWrite = await authority.AskAsync();

        Assert.False(ofTheOperator.Granted);
        Assert.Equal(WriteAuthorityStandIn.Denied, ofTheOperator.Refusal.Message);
        Assert.NotNull(ofTheWrite);
        Assert.Equal(WriteAuthorityStandIn.Denied, ofTheWrite.Message);
        Assert.Equal(WriteRefusal.AuthorizationStep, ofTheWrite.RefusedAt);
        Assert.False(ofTheWrite.CouldNotBeMade);
        Assert.Empty(asked);
    }

    // A revocation that lands while the ask is being decided: every policy was held when it was asked, and the answer
    // is still a refusal.
    [Fact]
    public async Task ARevocationThatLandsWhileTheAskIsDecided_Refuses()
    {
        var revocation = new ExchangeAdminWeb.Authorization.CircuitRevocation();
        var authority = WriteAuthorityStandIn.Permission(
            _ =>
            {
                revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.GrantRemoved);
                return true;
            },
            revocation: revocation).ForTarget(TargetProtection.NotProtected);

        var refusal = await authority.AskAsync();

        Assert.NotNull(refusal);
        Assert.Equal(WriteAuthorityStandIn.Denied, refusal.Message);
    }

    // ---- one operation, one account: every ask is held to the account of the first ----------------------------

    private const string OtherAccountSid = "S-1-5-21-1000-2000-3000-1002";

    /// <summary>The principal the circuit holds at each read; a reconnect hands it another.</summary>
    private sealed class Circuit
    {
        public System.Security.Claims.ClaimsPrincipal Principal { get; set; } = WriteAuthorityStandIn.Operator();
    }

    /// <summary>A signed-in account, a fresh object; the stand-in grants every policy to any signed-in principal.</summary>
    private static System.Security.Claims.ClaimsPrincipal SignedIn(string? accountSid, string name = "CONTOSO\\other")
    {
        var claims = new List<System.Security.Claims.Claim> { new(System.Security.Claims.ClaimTypes.Name, name) };
        if (accountSid is not null)
            claims.Add(new(System.Security.Claims.ClaimTypes.PrimarySid, accountSid));
        return new(new System.Security.Claims.ClaimsIdentity(claims, "Negotiate"));
    }

    private static WritePermission PermissionOn(Circuit circuit) =>
        WriteAuthorityStandIn.Permission(_ => true, operatorNow: () => circuit.Principal);

    private static void AssertTheAccountChangedRefusal(WriteRefusal? refusal)
    {
        Assert.NotNull(refusal);
        Assert.Equal(AuthorizationRecheck.AccountChanged, refusal.Message);
        Assert.Equal(AuthorizationRecheck.AccountChanged, refusal.Recorded);
        Assert.Equal(WriteRefusal.AccountChangedStep, refusal.RefusedAt);
        Assert.Equal(WriteRefusal.AccountChangedStep, refusal.Extra()["refusedAt"]);
        Assert.Equal(false, refusal.Extra()["mutationAttempted"]);
        Assert.False(refusal.CouldNotBeMade);
        Assert.False(refusal.OfTheTarget);
        Assert.True(refusal.AtRecheck);
    }

    // The circuit comes to hold another account, which holds every permission, between the first ask and the ask before
    // the send: the send is refused as the account changed, and nothing is sent.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherAccountOnTheCircuitAfterTheFirstAsk_IsRefusedAtTheSend_AndNothingIsSent(bool onThePool)
    {
        var circuit = new Circuit();
        var permission = PermissionOn(circuit);
        Assert.True((await permission.AskOperatorAsync()).Granted);

        circuit.Principal = SignedIn(OtherAccountSid);
        var sends = 0;
        var authority = permission.ForTarget(TargetProtection.NotProtected);
        var sent = onThePool
            ? await AuthorizationRecheck.SendOnPoolAsync(authority, _logger, "a test write", () => ++sends)
            : await AuthorizationRecheck.SendAsync(authority, _logger, "a test write", () => Task.FromResult(++sends));

        Assert.Equal(0, sends);
        AssertTheAccountChangedRefusal(sent.Refusal);
    }

    // A pooled write asks its last check again on every attempt: the retry's ask, made after the circuit came to hold
    // another account, refuses, and the refusal the pool hands back is the account's.
    [Fact]
    public async Task AnotherAccountOnTheCircuitBeforeThePoolsRetry_IsRefusedAtTheRetrysAsk()
    {
        var circuit = new Circuit();
        var recheck = new CommandRecheck(PermissionOn(circuit).ForTarget(TargetProtection.NotProtected), _logger, "a test write");
        Assert.Null(await recheck.AskAsync());
        Assert.Null(recheck.AtTheCommand());

        circuit.Principal = SignedIn(OtherAccountSid);

        Assert.Equal(AuthorizationRecheck.AccountChanged, await recheck.AskAsync());
        AssertTheAccountChangedRefusal(recheck.Refusal);
    }

    // Two writes of one operation: the first is sent under the first account; the second, asked after the circuit came
    // to hold another account, is refused, and only the first was sent.
    [Fact]
    public async Task AnotherAccountOnTheCircuitBetweenTwoWrites_RefusesTheSecond_AndOnlyTheFirstIsSent()
    {
        var circuit = new Circuit();
        var authority = PermissionOn(circuit).ForTarget(TargetProtection.NotProtected);
        var sends = 0;

        var first = await AuthorizationRecheck.SendAsync(authority, _logger, "a test write", () => Task.FromResult(++sends));
        circuit.Principal = SignedIn(OtherAccountSid);
        var second = await AuthorizationRecheck.SendAsync(authority, _logger, "a test write", () => Task.FromResult(++sends));

        Assert.Null(first.Refusal);
        Assert.Equal(1, sends);
        AssertTheAccountChangedRefusal(second.Refusal);
    }

    // The revalidation replaces the principal with a new object on each successful re-check: the same account, read
    // from a new object, is the operation's account, and the write goes.
    [Fact]
    public async Task TheSameAccountInANewPrincipal_IsTheOperationsAccount_AndTheWriteGoes()
    {
        var circuit = new Circuit();
        var permission = PermissionOn(circuit);
        Assert.True((await permission.AskOperatorAsync()).Granted);

        circuit.Principal = SignedIn(RecheckBeforeWriteHarness.OperatorSid, "CONTOSO\\operator");
        var sends = 0;
        var sent = await AuthorizationRecheck.SendAsync(permission.ForTarget(TargetProtection.NotProtected), _logger, "a test write",
            () => Task.FromResult(++sends));

        Assert.Null(sent.Refusal);
        Assert.Equal(1, sends);
    }

    // A signed-in principal with no usable account SID cannot be held to an account: its ask is one that could not be
    // made, at the first ask and at a later one. One not signed in keeps the policy's refusal.
    [Fact]
    public async Task APrincipalWithNoAccountSid_IsRefusedAsACheckThatCouldNotBeMade_AndAnAnonymousOneKeepsThePolicysRefusal()
    {
        var circuit = new Circuit { Principal = SignedIn(null) };
        var first = await PermissionOn(circuit).AskOperatorAsync();

        circuit.Principal = WriteAuthorityStandIn.Operator();
        var permission = PermissionOn(circuit);
        Assert.True((await permission.AskOperatorAsync()).Granted);
        circuit.Principal = SignedIn("not a SID");
        var later = await permission.ForTarget(TargetProtection.NotProtected).AskAsync();

        circuit.Principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());
        var anonymous = await PermissionOn(circuit).AskOperatorAsync();

        Assert.False(first.Granted);
        Assert.True(first.Refusal.CouldNotBeMade);
        Assert.NotNull(later);
        Assert.True(later.CouldNotBeMade);
        Assert.False(anonymous.Granted);
        Assert.Equal(WriteAuthorityStandIn.Denied, anonymous.Refusal.Message);
        Assert.False(anonymous.Refusal.CouldNotBeMade);
    }

    // Everything built from a permission shares its binding: what Requiring, Also and ForTarget make of it, and a
    // question asked of the operator, all refuse once the circuit holds another account.
    [Fact]
    public async Task WhatIsBuiltFromAPermission_SharesItsAccount()
    {
        var circuit = new Circuit();
        var permission = PermissionOn(circuit);
        Assert.True((await permission.AskOperatorAsync()).Granted);
        circuit.Principal = SignedIn(OtherAccountSid);

        AssertTheAccountChangedRefusal(await permission.Requiring("Another", "Not held.").ForTarget(TargetProtection.NotProtected).AskAsync());
        AssertTheAccountChangedRefusal(await permission.Also(_ => Task.FromResult<WriteRefusal?>(null)).ForTarget(TargetProtection.NotProtected).AskAsync());
        AssertTheAccountChangedRefusal((await permission.Requiring("Another", "Not held.").AskOperatorAsync()).Refusal);
        var (answer, refusal) = await permission.AskOfOperatorAsync(_ => Task.FromResult(42));
        Assert.Equal(0, answer);
        Assert.NotNull(refusal);
        Assert.Equal(WriteRefusal.AccountChangedStep, refusal.RefusedAt);
    }

    // A second permission asked within one operation, held to the account the operation's first ask read: asked while
    // the circuit still holds that account - in a new principal object, as a revalidation hands it - it holds, and its
    // first ask is its own first, not a re-check.
    [Fact]
    public async Task APermissionHeldToAnEarliersAccount_HoldsForThatAccount_AsItsOwnFirstAsk()
    {
        var circuit = new Circuit();
        var first = PermissionOn(circuit);
        Assert.True((await first.AskOperatorAsync()).Granted);
        Assert.Null(await first.ForTarget(TargetProtection.NotProtected).AskAsync());

        circuit.Principal = SignedIn(RecheckBeforeWriteHarness.OperatorSid, "CONTOSO\\operator");
        var second = PermissionOn(circuit).HeldToTheAccountOf(first);
        var asked = await second.AskOperatorAsync();
        var sends = 0;
        var sent = await AuthorizationRecheck.SendAsync(second.ForTarget(TargetProtection.NotProtected), _logger, "a test write",
            () => Task.FromResult(++sends));

        Assert.True(asked.Granted);
        Assert.Null(sent.Refusal);
        Assert.Equal(1, sends);
    }

    // The circuit comes to hold another account - one that holds every permission - after the operation's first ask and
    // before the second permission is asked: its very first ask, and the ask before its send, refuse as the account
    // changed, and nothing is sent.
    [Fact]
    public async Task APermissionHeldToAnEarliersAccount_AskedUnderAnotherAccount_IsRefusedAsTheAccountChanged()
    {
        var circuit = new Circuit();
        var first = PermissionOn(circuit);
        Assert.True((await first.AskOperatorAsync()).Granted);

        circuit.Principal = SignedIn(OtherAccountSid);
        var second = PermissionOn(circuit).HeldToTheAccountOf(first);
        var asked = await second.AskOperatorAsync();
        var sends = 0;
        var sent = await AuthorizationRecheck.SendAsync(second.ForTarget(TargetProtection.NotProtected), _logger, "a test write",
            () => Task.FromResult(++sends));

        Assert.False(asked.Granted);
        Assert.Equal(AuthorizationRecheck.AccountChanged, asked.Refusal.Message);
        Assert.Equal(WriteRefusal.AccountChangedStep, asked.Refusal.RefusedAt);
        Assert.False(asked.Refusal.AtRecheck);
        Assert.False(asked.Refusal.CouldNotBeMade);
        Assert.Equal(0, sends);
        Assert.NotNull(sent.Refusal);
        Assert.Equal(WriteRefusal.AccountChangedStep, sent.Refusal.RefusedAt);
    }

    // The earlier permission was never asked of a signed-in account, so there is no account to hold the second to: every
    // ask of it - a page's ask, a write's, a question of the operator - is a check that could not be made, never a grant.
    [Fact]
    public async Task APermissionHeldToAnEarlierThatReadNoAccount_CannotBeAsked()
    {
        var circuit = new Circuit();
        var first = PermissionOn(circuit);
        var second = PermissionOn(circuit).HeldToTheAccountOf(first);

        var asked = await second.AskOperatorAsync();
        var authority = await second.ForTarget(TargetProtection.NotProtected).AskAsync();
        var (answer, question) = await second.AskOfOperatorAsync(_ => Task.FromResult(42));

        Assert.False(asked.Granted);
        Assert.True(asked.Refusal.CouldNotBeMade);
        Assert.NotNull(authority);
        Assert.True(authority.CouldNotBeMade);
        Assert.Equal(0, answer);
        Assert.NotNull(question);
        Assert.True(question.CouldNotBeMade);
    }

    // The held permission keeps its own count and its own claim of a write: the earlier permission's asks do not make the
    // held one's first ask a re-check, and its asks do not make the earlier's next one anything other than a re-check.
    [Fact]
    public async Task APermissionHeldToAnEarliersAccount_SharesNeitherItsCountNorItsWriteClaim()
    {
        var circuit = new Circuit();
        var first = PermissionOn(circuit);
        Assert.True((await first.AskOperatorAsync()).Granted);
        var sentFirst = await AuthorizationRecheck.SendAsync(first.ForTarget(TargetProtection.NotProtected), _logger, "a test write",
            () => Task.FromResult(1));
        Assert.Null(sentFirst.Refusal);

        circuit.Principal = SignedIn(OtherAccountSid);
        var refusedFirstAsk = (await PermissionOn(circuit).HeldToTheAccountOf(first).AskOperatorAsync()).Refusal;
        // A check that could not be made by the held permission, after a write of the EARLIER one was claimed: said in
        // the words for a check with nothing written, since no write of the held permission was claimed.
        circuit.Principal = SignedIn(null);
        var unreadable = (await PermissionOn(circuit).HeldToTheAccountOf(first).AskOperatorAsync()).Refusal;

        Assert.NotNull(refusedFirstAsk);
        Assert.False(refusedFirstAsk.AtRecheck);
        Assert.NotNull(unreadable);
        Assert.True(unreadable.CouldNotBeMade);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, unreadable.Message);
    }

    // The binding lives in the permission a click builds: a new permission, for the next click by the account the circuit
    // now holds, starts fresh and is not refused because of the last.
    [Fact]
    public async Task ANewPermissionForTheNextClick_IsNotBoundByTheLast()
    {
        var circuit = new Circuit();
        Assert.True((await PermissionOn(circuit).AskOperatorAsync()).Granted);
        circuit.Principal = SignedIn(OtherAccountSid);

        var sends = 0;
        var permission = PermissionOn(circuit);
        Assert.True((await permission.AskOperatorAsync()).Granted);
        var sent = await AuthorizationRecheck.SendAsync(permission.ForTarget(TargetProtection.NotProtected), _logger, "a test write",
            () => Task.FromResult(++sends));

        Assert.Null(sent.Refusal);
        Assert.Equal(1, sends);
    }

    // ---- the account an ask read, which a page records a refusal under ----------------------------------------

    // Refused after the operator was read: the answer names the account read, so the refusal row names the clicker.
    [Fact]
    public async Task AnAskRefusedAfterItReadTheOperator_NamesTheAccountItRead()
    {
        var circuit = new Circuit { Principal = SignedIn(OtherAccountSid, "CONTOSO\\clicker") };

        var refused = await WriteAuthorityStandIn.Permission(_ => false, operatorNow: () => circuit.Principal).AskOperatorAsync();

        Assert.False(refused.Granted);
        Assert.Null(refused.Operator);
        Assert.Equal(WriteAuthorityStandIn.Denied, refused.Refusal.Message);
        Assert.Equal("CONTOSO\\clicker", refused.AccountRead);
    }

    // No account read - the read threw, the circuit was marked revoked before it, the principal is not signed in: none is named.
    [Fact]
    public async Task AnAskThatReadNoSignedInAccount_NamesNone()
    {
        var authState = Substitute.For<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns<Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState>>(
            _ => throw new InvalidOperationException("the circuit's principal could not be read"));
        var unreadable = await new WritePermission(authState, Substitute.For<Microsoft.AspNetCore.Authorization.IAuthorizationService>(),
            new ExchangeAdminWeb.Authorization.CircuitRevocation(), _logger, "a test write")
            .Requiring(WriteAuthorityStandIn.Policy, WriteAuthorityStandIn.Denied).AskOperatorAsync();

        var revocation = new ExchangeAdminWeb.Authorization.CircuitRevocation();
        revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged);
        var revoked = await WriteAuthorityStandIn.Permission(_ => true, revocation: revocation).AskOperatorAsync();

        var anonymous = await WriteAuthorityStandIn.Permission(_ => true,
            operatorNow: () => new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity())).AskOperatorAsync();

        var noAccountSid = await WriteAuthorityStandIn.Permission(_ => true, operatorNow: () => SignedIn(null, "CONTOSO\\nosid")).AskOperatorAsync();

        Assert.True(unreadable.Refusal!.CouldNotBeMade);
        Assert.Null(unreadable.AccountRead);
        Assert.False(revoked.Granted);
        Assert.Null(revoked.AccountRead);
        Assert.False(anonymous.Granted);
        Assert.Null(anonymous.AccountRead);
        Assert.True(noAccountSid.Refusal!.CouldNotBeMade);
        Assert.Null(noAccountSid.AccountRead);
    }

    // The account was read and a policy then could not be decided: refused as a check that could not be made, and the
    // account read is named.
    [Fact]
    public async Task AnAskThatReadTheAccountAndThenCouldNotDecide_NamesTheAccountItRead()
    {
        var circuit = new Circuit { Principal = SignedIn(OtherAccountSid, "CONTOSO\\clicker") };

        var undecided = await WriteAuthorityStandIn.Permission(_ => throw new InvalidOperationException("the store could not be read"),
            operatorNow: () => circuit.Principal).AskOperatorAsync();

        Assert.True(undecided.Refusal!.CouldNotBeMade);
        Assert.Equal("CONTOSO\\clicker", undecided.AccountRead);
    }

    // The circuit came to hold another account after the first ask: the refusal names the account read now, not the first.
    [Fact]
    public async Task AnAskRefusedAsTheAccountChanged_NamesTheAccountReadNow()
    {
        var circuit = new Circuit();
        var permission = PermissionOn(circuit);
        Assert.Equal("CONTOSO\\operator", (await permission.AskOperatorAsync()).AccountRead);
        circuit.Principal = SignedIn(OtherAccountSid, "CONTOSO\\other");

        var second = await permission.AskOperatorAsync();

        AssertTheAccountChangedRefusal(second.Refusal);
        Assert.Equal("CONTOSO\\other", second.AccountRead);
    }

    // A granted ask is as it was - the operator read, no refusal - and names that operator's account.
    [Fact]
    public async Task AGrantedAsk_IsUnchanged_AndNamesTheOperatorsAccount()
    {
        var circuit = new Circuit();

        var granted = await PermissionOn(circuit).AskOperatorAsync();

        Assert.True(granted.Granted);
        Assert.Same(circuit.Principal, granted.Operator);
        Assert.Null(granted.Refusal);
        Assert.Equal("CONTOSO\\operator", granted.AccountRead);
    }

    // ---- the account a send's ask read ------------------------------------------------------------------------

    // A send refused after its ask read the operator - denied, or a policy that could not be decided - names that account,
    // and sends nothing.
    [Fact]
    public async Task ASendRefusedAfterItsAskReadTheOperator_NamesTheAccountItRead()
    {
        var circuit = new Circuit { Principal = SignedIn(OtherAccountSid, "CONTOSO\\clicker") };
        var sends = 0;

        var denied = await AuthorizationRecheck.SendAsync(
            WriteAuthorityStandIn.Permission(_ => false, operatorNow: () => circuit.Principal).ForTarget(TargetProtection.NotProtected),
            _logger, "a test write", () => Task.FromResult(++sends));
        var undecided = await AuthorizationRecheck.SendAsync(
            WriteAuthorityStandIn.Permission(_ => throw new InvalidOperationException("the store could not be read"),
                operatorNow: () => circuit.Principal).ForTarget(TargetProtection.NotProtected),
            _logger, "a test write", () => Task.FromResult(++sends));

        Assert.Equal(0, sends);
        Assert.Equal(WriteAuthorityStandIn.Denied, denied.Refusal!.Message);
        Assert.Equal("CONTOSO\\clicker", denied.AccountRead);
        Assert.True(undecided.Refusal!.CouldNotBeMade);
        Assert.Equal("CONTOSO\\clicker", undecided.AccountRead);
    }

    // A send whose ask read no signed-in account - none handed over, the circuit marked revoked before the read, a
    // principal not signed in, one with no account SID - names none, and sends nothing.
    [Fact]
    public async Task ASendWhoseAskReadNoSignedInAccount_NamesNone()
    {
        var sends = 0;
        Task<int> Send() => Task.FromResult(++sends);

        var revocation = new ExchangeAdminWeb.Authorization.CircuitRevocation();
        revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged);
        var none = await AuthorizationRecheck.SendAsync(null, _logger, "a test write", Send);
        var revoked = await AuthorizationRecheck.SendAsync(
            WriteAuthorityStandIn.Permission(_ => true, revocation: revocation).ForTarget(TargetProtection.NotProtected), _logger, "a test write", Send);
        var anonymous = await AuthorizationRecheck.SendAsync(
            WriteAuthorityStandIn.Permission(_ => true, operatorNow: () => new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity()))
                .ForTarget(TargetProtection.NotProtected), _logger, "a test write", Send);
        var noAccountSid = await AuthorizationRecheck.SendAsync(
            WriteAuthorityStandIn.Permission(_ => true, operatorNow: () => SignedIn(null, "CONTOSO\\nosid")).ForTarget(TargetProtection.NotProtected),
            _logger, "a test write", Send);

        Assert.Equal(0, sends);
        Assert.All(new[] { none, revoked, anonymous, noAccountSid }, sent =>
        {
            Assert.NotNull(sent.Refusal);
            Assert.Null(sent.AccountRead);
        });
    }

    // A write that was sent names the account its ask read, on either send; its refusal and result are as they were.
    [Fact]
    public async Task ASentWrite_NamesTheAccountItsAskRead()
    {
        var circuit = new Circuit();
        var permission = PermissionOn(circuit);

        var sent = await AuthorizationRecheck.SendAsync(permission.ForTarget(TargetProtection.NotProtected), _logger, "a test write",
            () => Task.FromResult(7));
        var issued = await AuthorizationRecheck.SendOnPoolAsync(permission.ForTarget(TargetProtection.NotProtected), _logger, "a test write",
            () => 8);

        Assert.Null(sent.Refusal);
        Assert.Equal(7, sent.Result);
        Assert.Equal("CONTOSO\\operator", sent.AccountRead);
        Assert.Null(issued.Refusal);
        Assert.Equal(8, issued.Result);
        Assert.Equal("CONTOSO\\operator", issued.AccountRead);
    }

    // ---- reading the account's name decides nothing --------------------------------------------------------------

    /// <summary>A signed-in identity whose account SID reads and whose name throws, as a Windows identity's name lookup can.</summary>
    private sealed class NameThrowingIdentity(string accountSid) : System.Security.Claims.ClaimsIdentity(
        [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.PrimarySid, accountSid)], "Negotiate")
    {
        public override string? Name => throw new InvalidOperationException("the account's name could not be looked up");
    }

    /// <summary>A signed-in identity whose account SID reads and whose name is only given once it is let go.</summary>
    private sealed class NameStallingIdentity(string accountSid, ManualResetEventSlim letGo) : System.Security.Claims.ClaimsIdentity(
        [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.PrimarySid, accountSid)], "Negotiate")
    {
        public override string? Name
        {
            get
            {
                letGo.Wait(Stall);
                return "CONTOSO\\stalled";
            }
        }
    }

    // A name that throws is no name: the page ask and both sends answer exactly as for an account whose name reads -
    // the same grant, the same refusal, the write sent or not - nothing escapes, and no account is named.
    [Fact]
    public async Task AnAccountWhoseNameThrows_IsAnsweredAsAnyOther_AndNamesNone()
    {
        System.Security.Claims.ClaimsPrincipal Throwing() => new(new NameThrowingIdentity(OtherAccountSid));
        System.Security.Claims.ClaimsPrincipal Reading() => SignedIn(OtherAccountSid, "CONTOSO\\clicker");
        WriteAuthority Authority(bool holds, Func<System.Security.Claims.ClaimsPrincipal> operatorNow) =>
            WriteAuthorityStandIn.Permission(_ => holds, operatorNow: operatorNow).ForTarget(TargetProtection.NotProtected);
        var sends = 0;

        var granted = await WriteAuthorityStandIn.Permission(_ => true, operatorNow: Throwing).AskOperatorAsync();
        var refused = await WriteAuthorityStandIn.Permission(_ => false, operatorNow: Throwing).AskOperatorAsync();
        var refusedAsBefore = await WriteAuthorityStandIn.Permission(_ => false, operatorNow: Reading).AskOperatorAsync();
        var sent = await AuthorizationRecheck.SendAsync(Authority(true, Throwing), _logger, "a test write", () => Task.FromResult(++sends));
        var sendRefused = await AuthorizationRecheck.SendAsync(Authority(false, Throwing), _logger, "a test write", () => Task.FromResult(++sends));
        var sendRefusedAsBefore = await AuthorizationRecheck.SendAsync(Authority(false, Reading), _logger, "a test write", () => Task.FromResult(++sends));
        var issued = await AuthorizationRecheck.SendOnPoolAsync(Authority(true, Throwing), _logger, "a test write", () => ++sends);
        var issueRefused = await AuthorizationRecheck.SendOnPoolAsync(Authority(false, Throwing), _logger, "a test write", () => ++sends);

        Assert.True(granted.Granted);
        Assert.Null(granted.AccountRead);
        Assert.Equal(refusedAsBefore.Refusal, refused.Refusal);
        Assert.Equal(WriteAuthorityStandIn.Denied, refused.Refusal!.Message);
        Assert.Null(refused.AccountRead);
        Assert.Null(sent.Refusal);
        Assert.Equal(1, sent.Result);
        Assert.Null(sent.AccountRead);
        Assert.Equal(sendRefusedAsBefore.Refusal, sendRefused.Refusal);
        Assert.Null(sendRefused.AccountRead);
        Assert.Null(issued.Refusal);
        Assert.Equal(2, issued.Result);
        Assert.Null(issued.AccountRead);
        Assert.Equal(sendRefusedAsBefore.Refusal, issueRefused.Refusal);
        Assert.Null(issueRefused.AccountRead);
        Assert.Equal(2, sends);
    }

    // A name read that stalls is read inside the ask's bound. One that answers within it changes nothing: granted stays
    // granted and the write is sent. One that has not answered by the bound holds no caller past it: the ask is one that
    // could not be made, nothing is sent, and no account is named.
    [Fact]
    public async Task AnAccountWhoseNameStalls_HoldsNoCallerPastTheBound()
    {
        using var shortStall = new ManualResetEventSlim();
        var sends = 0;
        System.Security.Claims.ClaimsPrincipal BrieflyStalling() => new(new NameStallingIdentity(OtherAccountSid, shortStall));
        var letGoSoon = Task.Run(async () =>
        {
            await Task.Delay(Short, TestContext.Current.CancellationToken);
            shortStall.Set();
        }, TestContext.Current.CancellationToken);
        var granted = await WriteAuthorityStandIn.Permission(_ => true, operatorNow: BrieflyStalling).AskOperatorAsync();
        var sent = await AuthorizationRecheck.SendAsync(
            WriteAuthorityStandIn.Permission(_ => true, operatorNow: BrieflyStalling).ForTarget(TargetProtection.NotProtected),
            _logger, "a test write", () => Task.FromResult(++sends));
        var issued = await AuthorizationRecheck.SendOnPoolAsync(
            WriteAuthorityStandIn.Permission(_ => true, operatorNow: BrieflyStalling).ForTarget(TargetProtection.NotProtected),
            _logger, "a test write", () => ++sends);
        await letGoSoon;

        Assert.True(granted.Granted);
        Assert.Equal("CONTOSO\\stalled", granted.AccountRead);
        Assert.Null(sent.Refusal);
        Assert.Null(issued.Refusal);
        Assert.Equal(2, sends);

        using var letGo = new ManualResetEventSlim();
        System.Security.Claims.ClaimsPrincipal Stalling() => new(new NameStallingIdentity(OtherAccountSid, letGo));
        WriteAuthority Authority() =>
            WriteAuthorityStandIn.Permission(_ => true, operatorNow: Stalling).WithBound(Short).ForTarget(TargetProtection.NotProtected);
        async Task<(WriteRefusal? Refusal, string? AccountRead)> PageAsk()
        {
            var asked = await WriteAuthorityStandIn.Permission(_ => true, operatorNow: Stalling).WithBound(Short).AskOperatorAsync();
            return (asked.Refusal, asked.AccountRead);
        }
        async Task<(WriteRefusal? Refusal, string? AccountRead)> Send()
        {
            var answer = await AuthorizationRecheck.SendAsync(Authority(), _logger, "a test write", () => Task.FromResult(++sends));
            return (answer.Refusal, answer.AccountRead);
        }
        async Task<(WriteRefusal? Refusal, string? AccountRead)> Issue()
        {
            var answer = await AuthorizationRecheck.SendOnPoolAsync(Authority(), _logger, "a test write", () => ++sends);
            return (answer.Refusal, answer.AccountRead);
        }
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var asking = Task.WhenAll(PageAsk(), Send(), Issue());
            var settled = await Task.WhenAny(asking, Task.Delay(Watchdog, TestContext.Current.CancellationToken));

            Assert.Same(asking, settled);
            Assert.True(clock.Elapsed < Stall, $"the callers were held {clock.Elapsed} by a name read that stalled");
            Assert.All(await asking, answer =>
            {
                Assert.NotNull(answer.Refusal);
                Assert.True(answer.Refusal.CouldNotBeMade);
                Assert.Null(answer.AccountRead);
            });
            Assert.Equal(2, sends);
        }
        finally
        {
            letGo.Set();
        }
    }

    // An authentication read still pending at the bound that answers while the refusal is being logged supplies no name:
    // the caller takes only what was noted when it stopped waiting. A name noted before a policy then stalled is kept.
    [Fact]
    public async Task AReadThatAnswersAfterTheAskGaveUp_NamesNoAccount_ButANameReadBeforeAStallIsKept()
    {
        WritePermission LateRead(ManualResetEventSlim policyAsked)
        {
            var held = new TaskCompletionSource<Microsoft.AspNetCore.Components.Authorization.AuthenticationState>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var authState = Substitute.For<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
            authState.GetAuthenticationStateAsync().Returns(_ => held.Task);
            var authorization = Substitute.For<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
            authorization.AuthorizeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
                .Returns(_ =>
                {
                    policyAsked.Set();
                    return Task.FromResult(Microsoft.AspNetCore.Authorization.AuthorizationResult.Success());
                });
            // The refusal's log line lets the read answer, and waits until the abandoned ask has gone past the name.
            var logger = new WarningHook(() =>
            {
                held.TrySetResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(SignedIn(OtherAccountSid, "CONTOSO\\late")));
                policyAsked.Wait(Watchdog);
            });
            return new WritePermission(authState, authorization, new ExchangeAdminWeb.Authorization.CircuitRevocation(), logger, "a test write")
                .Requiring(WriteAuthorityStandIn.Policy, WriteAuthorityStandIn.Denied).WithBound(Short);
        }

        using var pageAskWentOn = new ManualResetEventSlim();
        var page = await LateRead(pageAskWentOn).AskOperatorAsync();
        using var sendAskWentOn = new ManualResetEventSlim();
        var sends = 0;
        var sent = await AuthorizationRecheck.SendAsync(LateRead(sendAskWentOn).ForTarget(TargetProtection.NotProtected), _logger, "a test write",
            () => Task.FromResult(++sends));

        Assert.True(pageAskWentOn.IsSet);
        Assert.True(sendAskWentOn.IsSet);
        Assert.True(page.Refusal!.CouldNotBeMade);
        Assert.Null(page.AccountRead);
        Assert.True(sent.Refusal!.CouldNotBeMade);
        Assert.Null(sent.AccountRead);
        Assert.Equal(0, sends);

        using var letGo = new ManualResetEventSlim();
        try
        {
            var stalled = await WriteAuthorityStandIn.Permission(_ => letGo.Wait(Stall), operatorNow: () => SignedIn(OtherAccountSid, "CONTOSO\\clicker"))
                .WithBound(Short).AskOperatorAsync();

            Assert.True(stalled.Refusal!.CouldNotBeMade);
            Assert.Equal("CONTOSO\\clicker", stalled.AccountRead);
        }
        finally
        {
            letGo.Set();
        }
    }

    // Two sends on one authority, overlapping, under two accounts: each names the account its own ask read.
    [Fact]
    public async Task OverlappingSendsOnOneAuthority_EachNameTheAccountOfItsOwnAsk()
    {
        using var firstMayAnswer = new ManualResetEventSlim();
        var firstAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var authority = WriteAuthorityStandIn.Permission(_ => true, operatorNow: () =>
            Interlocked.Increment(ref reads) == 1 ? SignedIn(OtherAccountSid, "CONTOSO\\first") : SignedIn(OtherAccountSid, "CONTOSO\\second"))
            .Also(ask =>
            {
                // The first ask is held after it has read its account, until the second has answered.
                if (ask.Operator.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value == "CONTOSO\\first")
                {
                    firstAsked.TrySetResult();
                    firstMayAnswer.Wait(Watchdog);
                }
                return Task.FromResult<WriteRefusal?>(null);
            })
            .ForTarget(TargetProtection.NotProtected);

        var first = AuthorizationRecheck.SendAsync(authority, _logger, "a test write", () => Task.FromResult(1));
        await firstAsked.Task.WaitAsync(Watchdog, TestContext.Current.CancellationToken);
        var second = await AuthorizationRecheck.SendOnPoolAsync(authority, _logger, "a test write", () => 2);
        firstMayAnswer.Set();
        var firstSent = await first;

        Assert.Null(firstSent.Refusal);
        Assert.Equal("CONTOSO\\first", firstSent.AccountRead);
        Assert.Null(second.Refusal);
        Assert.Equal("CONTOSO\\second", second.AccountRead);
    }

    /// <summary>A logger that runs <c>onWarning</c> at each warning it is handed.</summary>
    private sealed class WarningHook(Action onWarning) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                onWarning();
        }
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

    // An unreadable servicer entry says nothing about the grant: refused, as a check that could not be made - never as
    // the protected target's refusal, which would say the operator may not service it.
    [Fact]
    public async Task AServicerEntryThatCannotBeRead_Refuses_AsACheckThatCouldNotBeMade()
    {
        using var h = new AttributeEditorHarness();
        h.SetServicers(AttributeEditorHarness.ServicerSid);
        var authority = ServicerPermission().ForTarget(Protected(h));
        h.SectionStore.ReadsFail = true;

        var refusal = await authority.AskAsync();

        Assert.NotNull(refusal);
        Assert.Equal(WriteRefusal.AuthorizationStep, refusal.RefusedAt);
        Assert.True(refusal.CouldNotBeMade);
        Assert.False(refusal.OfTheTarget);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, refusal.Recorded);
        Assert.Null(authority.ServicedNote);
    }

    // The servicer lookup itself answers the three ways: granted, not granted, could not be read.
    [Fact]
    public void TheServicerLookup_TellsAnEntryThatCannotBeReadFromOneThatDoesNotGrant()
    {
        using var h = new AttributeEditorHarness();
        var servicer = AttributeEditorHarness.Operator(AttributeEditorHarness.OperatorSid, AttributeEditorHarness.ServicerSid);

        h.SetServicers(AttributeEditorHarness.ServicerSid);
        Assert.True(h.Servicers.Evaluate(servicer, "ADAttributeEditor").Allowed);

        h.SetServicers();
        var notGranted = h.Servicers.Evaluate(servicer, "ADAttributeEditor");
        Assert.False(notGranted.Allowed);
        Assert.False(notGranted.CouldNotBeRead);

        h.SetServicers(AttributeEditorHarness.ServicerSid);
        h.SectionStore.ReadsFail = true;
        var unreadable = h.Servicers.Evaluate(servicer, "ADAttributeEditor");
        Assert.False(unreadable.Allowed);
        Assert.True(unreadable.CouldNotBeRead);
    }

    [Fact]
    public async Task ATargetThatIsNotProtected_NeedsNoGrant()
    {
        var authority = WriteAuthorityStandIn.Permission(_ => true).ForTarget(TargetProtection.NotAPrincipal("the test writes no principal"));

        Assert.Null(await authority.AskAsync());
        Assert.Throws<ArgumentException>(() => TargetProtection.NotAPrincipal(" "));
    }

    // ---- what a write's target may be stated from ------------------------------------------------------------

    [Fact]
    public void AWriteWithNoTargetStated_IsRefusedAtConstruction()
    {
        Assert.Throws<ArgumentNullException>(() => WriteAuthorityStandIn.Permission(_ => true).ForTarget(null!));
    }

    // A decision that did not establish the user's protection is no evidence that the user is not protected.
    [Theory]
    [InlineData(ProtectedPrincipalServicing.CloudUserRefusal.Unavailable)]
    [InlineData(ProtectedPrincipalServicing.CloudUserRefusal.Ambiguous)]
    [InlineData(ProtectedPrincipalServicing.CloudUserRefusal.CheckFailed)]
    [InlineData(ProtectedPrincipalServicing.CloudUserRefusal.NotFound)]
    [InlineData(ProtectedPrincipalServicing.CloudUserRefusal.ServicerUnreadable)]
    public void ADecisionThatDidNotEstablishTheUsersProtection_CannotBeStatedAsATarget(ProtectedPrincipalServicing.CloudUserRefusal refusal)
    {
        using var h = new AttributeEditorHarness();
        var decision = new ProtectedPrincipalServicing.CloudUserDecision(refusal, null, [], false, null);

        Assert.Throws<InvalidOperationException>(() => decision.ForRecheck(h.Servicers, "ADAttributeEditor", "Protected."));
    }

    [Fact]
    public async Task ADecisionThatSucceededAndMatchedNothing_IsNotProtected_AndOneThatMatched_IsDecidedAgainAtEveryAsk()
    {
        using var h = new AttributeEditorHarness();
        var notProtected = new ProtectedPrincipalServicing.CloudUserDecision(ProtectedPrincipalServicing.CloudUserRefusal.None, null, [], false, null);
        var isProtected = new ProtectedPrincipalServicing.CloudUserDecision(ProtectedPrincipalServicing.CloudUserRefusal.None, null, [Rule], false, "note");

        Assert.Same(TargetProtection.NotProtected, notProtected.ForRecheck(h.Servicers, "ADAttributeEditor", "Protected."));
        h.SetServicers();
        var refusal = await ServicerPermission().ForTarget(isProtected.ForRecheck(h.Servicers, "ADAttributeEditor", "Protected.")).AskAsync();
        Assert.NotNull(refusal);
        Assert.Equal(WriteRefusal.ProtectedPrincipalStep, refusal.RefusedAt);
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

    // ---- a stall before the ask first yields ------------------------------------------------------------------

    // How long a blocked read is held when the test does not let it go: far beyond the bound it is to be refused at.
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(20);

    // A shipped ask never yields: it decides from the operator's token and from reads of the stores, and every one of
    // those answers synchronously. One that blocks there hands back no task until it is let go - so only an ask that
    // was started off its caller can be bounded at all.
    [Fact]
    public async Task ACheckThatBlocksBeforeItFirstYields_IsRefusedAtItsBound_AndItsLateAnswerIsNotRead()
    {
        using var letGo = new ManualResetEventSlim();
        Task<string?> Blocking()
        {
            letGo.Wait(Stall);
            return Task.FromResult<string?>(null);
        }

        var asking = AuthorizationRecheck.RefusalAsync(Blocking, _logger, "a test write", Short);
        var settled = await Task.WhenAny(asking, Task.Delay(Watchdog, TestContext.Current.CancellationToken));
        var refusal = settled == asking ? await asking : "the wait did not end";
        letGo.Set();

        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, refusal);
        Assert.True(Warned());
    }

    // The same of an authority, where what blocks is the read of the servicer entry. It is refused at the bound as a
    // check that could not be made. Let go afterwards, the abandoned ask ends "serviced" - and nothing takes that for
    // an answer: the authority carries no note of a grant.
    [Fact]
    public async Task AnAuthorityWhoseAskBlocksOnAStoreRead_IsRefusedAtItsBound_AndWhatTheAbandonedAskEndsWithChangesNothing()
    {
        using var h = new AttributeEditorHarness();
        h.SetServicers(AttributeEditorHarness.ServicerSid);
        using var letGo = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.SectionStore.BeforeRead = () =>
        {
            blocked.TrySetResult();
            letGo.Wait(Stall);
        };
        var authority = ServicerPermission().WithBound(Short).ForTarget(Protected(h));

        var asking = authority.AskAsync();
        var settled = await Task.WhenAny(asking, Task.Delay(Watchdog, TestContext.Current.CancellationToken));
        var refusal = settled == asking ? await asking : null;

        Assert.NotNull(refusal);
        Assert.True(refusal.CouldNotBeMade);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, refusal.Message);
        Assert.Null(authority.ServicedNote);

        // The abandoned ask is held at the read. Let go, it reads the entry, finds the operator may service the
        // target, and ends.
        await blocked.Task.WaitAsync(Watchdog, TestContext.Current.CancellationToken);
        letGo.Set();
        await Task.Delay(Short * 2, TestContext.Current.CancellationToken);
        Assert.Null(authority.ServicedNote);

        // An ask made afterwards is its own: it reads the entry as it stands and carries the note.
        Assert.Null(await authority.AskAsync());
        Assert.NotNull(authority.ServicedNote);
    }
}
