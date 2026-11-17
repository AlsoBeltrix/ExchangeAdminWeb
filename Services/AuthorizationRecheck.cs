namespace ExchangeAdminWeb.Services;

/// <summary>
/// The authorization re-check a service asks immediately before it sends a write. The caller that holds the operator
/// hands the service a delegate that answers null while the operator may still make the change, otherwise the refusal
/// the operator is shown; the service asks it through <see cref="RefusalAsync"/> as the last thing before the send.
/// </summary>
public static class AuthorizationRecheck
{
    /// <summary>That the re-check itself could not be made: no delegate was handed over, it threw, or it did not answer in time.</summary>
    public const string Unreadable = "Authorization could not be re-checked.";

    /// <summary>The refusal a write that had sent nothing gives when the re-check could not be made.</summary>
    public const string UnreadableNothingWritten = Unreadable + " Nothing was written.";

    /// <summary>
    /// How long a re-check may take. It decides from the operator's token and a cached read of the section-access
    /// store, so a healthy one answers in milliseconds; a service asks it holding what the write needs - a throttle
    /// slot, an open session, a pooled connection - and must not hold those behind a check that has stalled. Thirty
    /// seconds is far beyond any healthy answer and short beside the two minutes others may already be waiting for
    /// the slot. A check that has not answered by then refuses.
    /// </summary>
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Null when the operator may still make the change, otherwise the refusal. Fail closed: a missing delegate
    /// refuses, one that throws refuses and one that does not answer within the bound refuses - none is ever read as
    /// "still authorized".
    /// </summary>
    /// <param name="reauthorize">The caller's re-check: null while the operator is authorized, otherwise the refusal.</param>
    /// <param name="logger">Where a re-check that could not be made is logged.</param>
    /// <param name="write">What is about to be written, as the log line names it: "a Send As write".</param>
    /// <param name="bound">How long to wait for the answer; <see cref="Bound"/> when not given.</param>
    public static async Task<string?> RefusalAsync(Func<Task<string?>>? reauthorize, ILogger logger, string write, TimeSpan? bound = null)
    {
        if (reauthorize is null)
        {
            logger.LogWarning("No authorization re-check was handed over before {Write} - refusing", write);
            return UnreadableNothingWritten;
        }

        var (made, refusal) = await AskAsync(reauthorize, logger, write, bound ?? Bound);
        return made ? refusal : UnreadableNothingWritten;
    }

    /// <summary>
    /// A page's own ask, which needs the operator it read as well as the answer: the operator as
    /// <paramref name="permittedOperator"/> read them when they hold the permission; otherwise the refusal -
    /// <paramref name="denied"/> when they do not hold it, <see cref="UnreadableNothingWritten"/> when the check
    /// threw or did not answer within the bound. Fail closed, as <see cref="RefusalAsync"/> is.
    /// </summary>
    /// <param name="permittedOperator">Reads the operator afresh: the operator while they hold the permission, null when they do not.</param>
    /// <param name="denied">The page's words for an operator who does not hold the permission.</param>
    public static async Task<OperatorRecheck> OperatorAsync(
        Func<Task<System.Security.Claims.ClaimsPrincipal?>> permittedOperator, string denied, ILogger logger, string write, TimeSpan? bound = null)
    {
        var (made, permitted) = await AskAsync(permittedOperator, logger, write, bound ?? Bound);
        if (!made)
            return new OperatorRecheck(null, UnreadableNothingWritten);
        return permitted is null ? new OperatorRecheck(null, denied) : new OperatorRecheck(permitted, null);
    }

    /// <summary>The answer, or that it could not be had: the ask threw, or the bound ran out.</summary>
    private static async Task<(bool Made, T? Answer)> AskAsync<T>(Func<Task<T>> ask, ILogger logger, string write, TimeSpan bound)
    {
        Task<T>? asking = null;
        try
        {
            asking = ask();
            return (true, await asking.WaitAsync(bound));
        }
        catch (TimeoutException) when (asking is { IsCompleted: false })
        {
            // The check runs on behind the refusal; what it ends with is nobody's to act on, and must not go unobserved.
            _ = asking.ContinueWith(late => _ = late.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            logger.LogWarning("The authorization re-check before {Write} did not answer within {Seconds} seconds - refusing", write, bound.TotalSeconds);
            return (false, default);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The authorization re-check before {Write} could not be made - refusing", write);
            return (false, default);
        }
    }
}

/// <summary>
/// What a page's ask answered: the operator, read afresh, when they hold the permission; otherwise the refusal to show.
/// </summary>
public readonly record struct OperatorRecheck(System.Security.Claims.ClaimsPrincipal? Operator, string? Refusal)
{
    /// <summary>The operator holds the permission.</summary>
    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(Operator))]
    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(false, nameof(Refusal))]
    public bool Granted => Operator is not null;

    /// <summary>The refusal is that the check could not be made, not that the operator lacks the permission.</summary>
    public bool CouldNotBeMade => Refusal == AuthorizationRecheck.UnreadableNothingWritten;
}
