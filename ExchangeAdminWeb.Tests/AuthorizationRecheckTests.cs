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
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, await AuthorizationRecheck.RefusalAsync(null, _logger, "a test write"));
        Assert.True(Warned());
    }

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
