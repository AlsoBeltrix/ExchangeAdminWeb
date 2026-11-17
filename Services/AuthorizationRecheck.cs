namespace ExchangeAdminWeb.Services;

/// <summary>
/// The authorization re-check a service asks immediately before it sends a write. The caller that holds the operator
/// hands the service a delegate that answers null while the operator may still make the change, otherwise the refusal
/// the operator is shown; the service asks it through <see cref="RefusalAsync"/> as the last thing before the send.
/// </summary>
public static class AuthorizationRecheck
{
    /// <summary>That the re-check itself could not be made: no delegate was handed over, or it threw.</summary>
    public const string Unreadable = "Authorization could not be re-checked.";

    /// <summary>The refusal a write that had sent nothing gives when the re-check could not be made.</summary>
    public const string UnreadableNothingWritten = Unreadable + " Nothing was written.";

    /// <summary>
    /// Null when the operator may still make the change, otherwise the refusal. Fail closed: a missing delegate
    /// refuses and one that throws refuses - neither is ever read as "still authorized".
    /// </summary>
    /// <param name="reauthorize">The caller's re-check: null while the operator is authorized, otherwise the refusal.</param>
    /// <param name="logger">Where a re-check that could not be made is logged.</param>
    /// <param name="write">What is about to be written, as the log line names it: "a Send As write".</param>
    public static async Task<string?> RefusalAsync(Func<Task<string?>>? reauthorize, ILogger logger, string write)
    {
        if (reauthorize is null)
        {
            logger.LogWarning("No authorization re-check was handed over before {Write} - refusing", write);
            return UnreadableNothingWritten;
        }

        try
        {
            return await reauthorize();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The authorization re-check before {Write} could not be made - refusing", write);
            return UnreadableNothingWritten;
        }
    }
}
