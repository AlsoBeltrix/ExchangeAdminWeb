using System.Management.Automation;
using ExchangeAdminWeb.Authorization;

namespace ExchangeAdminWeb.Services;

/// <summary>What a failed directory command says about the server it was sent to.</summary>
internal enum DirectoryFailureKind
{
    /// <summary>
    /// The server answered, or nothing shows that it did not: no such object, an attribute it would not give, a value
    /// that cannot be read, any failure this reading does not recognise.
    /// </summary>
    Answered,

    /// <summary>There is positive evidence that the server could not be reached or did not answer.</summary>
    DidNotAnswer,

    /// <summary>The session itself: its runspace could not be opened, or it does not have the command.</summary>
    SessionUnavailable,
}

/// <summary>
/// Reads a failed directory command by its structure - the types of the exceptions it carries and the category of
/// its error records - never by words in its message.
/// </summary>
/// <remarks>
/// <para>
/// <b>Did not answer</b> is read only from these, and each is evidence that the request did not reach a server that
/// answered it:
/// </para>
/// <list type="bullet">
/// <item><c>Microsoft.ActiveDirectory.Management.ADServerDownException</c>, the ActiveDirectory module's own type for
/// "Unable to contact the server". Matched by its full name, through base types, because the module's assembly ships
/// with RSAT and is referenced nowhere (the reason <see cref="Comms10kReplaceWriter.IsRetryable"/> gives).</item>
/// <item><see cref="TimeoutException"/>: the request ran out of the time the client gave it.</item>
/// <item><c>System.ServiceModel.CommunicationException</c> and the types derived from it, by name - the failures of
/// the connection to the directory web service - but not <c>System.ServiceModel.FaultException</c>, which derives
/// from it and is the server's own answer.</item>
/// <item>An error record of category <see cref="ErrorCategory.ConnectionError"/>.</item>
/// </list>
/// <para>
/// <b>Session unavailable</b> is <see cref="DirectorySessionException"/> or
/// <see cref="CommandNotFoundException"/>: the runspace did not open, or the module that has the command is not in
/// it.
/// </para>
/// <para>
/// Everything else is <see cref="DirectoryFailureKind.Answered"/>. An unrecognised failure is not evidence that a
/// server is down, so nothing is asked of another server for it.
/// </para>
/// </remarks>
internal static class DirectoryFailure
{
    private const string ServerDown = "Microsoft.ActiveDirectory.Management.ADServerDownException";
    private const string Communication = "System.ServiceModel.CommunicationException";
    private const string Fault = "System.ServiceModel.FaultException";

    /// <summary>What <paramref name="error"/> says about the server its command was sent to.</summary>
    internal static DirectoryFailureKind Read(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var carried = ExceptionsCarriedBy(error).ToList();

        if (carried.Any(e => e is DirectorySessionException or CommandNotFoundException))
            return DirectoryFailureKind.SessionUnavailable;

        return carried.Any(ShowsNoAnswer) ? DirectoryFailureKind.DidNotAnswer : DirectoryFailureKind.Answered;
    }

    /// <summary>
    /// The kind of failure in a few words taken from its structure alone - the type of the exception the command
    /// raised and the category of its error record - for a log line that must not quote the command's own message,
    /// which can name the account that was read.
    /// </summary>
    internal static string Shape(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var carried = ExceptionsCarriedBy(error).ToList();
        var raised = carried.FirstOrDefault(e => !IsWrapper(e));
        var category = carried
            .Select(e => (e as IContainsErrorRecord)?.ErrorRecord?.CategoryInfo.Category)
            .FirstOrDefault(c => c is not null and not ErrorCategory.NotSpecified);

        var type = raised?.GetType().Name ?? "an answer the read does not accept";
        return category is null ? type : $"{type}, {category}";
    }

    /// <summary>
    /// Every exception an error carries, each once and outermost first: itself, the exception of each error record
    /// PowerShell attached, and its inner exceptions. Under <c>-ErrorAction Stop</c> the cmdlet's own exception sits
    /// in the thrown exception's error record, not in its inner exception; a terminating error carries it in both.
    /// </summary>
    internal static IEnumerable<Exception> ExceptionsCarriedBy(Exception error)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<Exception>();
        pending.Enqueue(error);
        while (pending.Count > 0)
        {
            var e = pending.Dequeue();
            if (!seen.Add(e))
                continue;

            yield return e;

            if (e is IContainsErrorRecord { ErrorRecord.Exception: { } recorded })
                pending.Enqueue(recorded);
            if (e.InnerException is { } inner)
                pending.Enqueue(inner);
        }
    }

    // What carries a command's failure rather than being it: PowerShell's own envelopes for a stopped or failed
    // command - and the placeholder it puts in the error record of an exception that has none of its own - and this
    // app's envelopes for a directory read.
    private static bool IsWrapper(Exception e) =>
        e is DirectoryUnavailableException or DirectorySessionException or ActionPreferenceStopException or CmdletInvocationException
            or ParentContainsErrorRecordException
        || e.GetType() == typeof(RuntimeException);

    private static bool ShowsNoAnswer(Exception e) =>
        e is TimeoutException
        || IsNamed(e, ServerDown)
        || (IsNamed(e, Communication) && !IsNamed(e, Fault))
        || (e as IContainsErrorRecord)?.ErrorRecord?.CategoryInfo.Category == ErrorCategory.ConnectionError;

    // The exception's type, or any type it derives from, by full name.
    private static bool IsNamed(Exception e, string fullName)
    {
        for (var type = e.GetType(); type is not null; type = type.BaseType)
        {
            if (string.Equals(type.FullName, fullName, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
