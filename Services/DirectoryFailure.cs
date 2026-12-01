using System.Management.Automation;
using System.Net.Sockets;
using ExchangeAdminWeb.Authorization;

namespace ExchangeAdminWeb.Services;

/// <summary>What a failed directory command says about the server it was sent to.</summary>
internal enum DirectoryFailureKind
{
    /// <summary>
    /// The server answered, and its answer is the failure: no such object, or what a command returned being refused
    /// by the read itself - an attribute the server would not give, a value that cannot be read.
    /// </summary>
    Answered,

    /// <summary>
    /// Nothing this reading recognises, either way. It is not evidence that a server is down, so a caller treats it as
    /// the server's answer - and can say that it did so.
    /// </summary>
    Unrecognised,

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
/// <b>Answered</b> is read from a mark that only a server's answer carries, and such a mark decides whatever else
/// the failure carries: a failure that says "no such object" and also carries a timeout is the server's answer. A
/// lost connection around an answer does not make the answer one that another server may be asked to replace. The
/// marks are <c>Microsoft.ActiveDirectory.Management.ADIdentityNotFoundException</c> and
/// <c>System.ServiceModel.FaultException</c> - the fault a server sends back - by their full names, and an error
/// record of category <see cref="ErrorCategory.ObjectNotFound"/> or <see cref="ErrorCategory.PermissionDenied"/>. A
/// failure made of nothing but this app's own <see cref="DirectoryUnavailableException"/> is an answer too: the read
/// raises it over what a command returned.
/// </para>
/// <para>
/// <b>Did not answer</b> is read only from these, where no mark of an answer is carried, and each is evidence that
/// the request did not reach a server that answered it:
/// </para>
/// <list type="bullet">
/// <item><c>Microsoft.ActiveDirectory.Management.ADServerDownException</c>, the ActiveDirectory module's own type for
/// "Unable to contact the server". Matched by its full name, through base types, because the module's assembly ships
/// with RSAT and is referenced nowhere (the reason <see cref="Comms10kReplaceWriter.IsRetryable"/> gives).</item>
/// <item><see cref="TimeoutException"/>: the request ran out of the time the client gave it.</item>
/// <item><c>System.ServiceModel.EndpointNotFoundException</c>, by name: "a remote endpoint could not be found or
/// reached".</item>
/// <item>A <see cref="SocketException"/> whose error names the remote host as not reached or as dropping the
/// connection: refused, reset, timed out, host down, host or network unreachable, host not found.</item>
/// <item>An error record of category <see cref="ErrorCategory.ConnectionError"/>.</item>
/// </list>
/// <para>
/// Not the rest of <c>System.ServiceModel.CommunicationException</c>'s family: it is "a communication error in either
/// the service or client application", and holds failures raised over a reply that was received - a
/// <c>ProtocolException</c> among them - as well as ones with no reply. Such a failure, with nothing above in it, is
/// unrecognised.
/// </para>
/// <para>
/// <b>Session unavailable</b> is <see cref="DirectorySessionException"/> or
/// <see cref="CommandNotFoundException"/>: the runspace did not open, or the module that has the command is not in
/// it.
/// </para>
/// <para>
/// Everything else is <see cref="DirectoryFailureKind.Unrecognised"/>. An unrecognised failure is not evidence that
/// a server is down, so nothing is asked of another server for it.
/// </para>
/// </remarks>
internal static class DirectoryFailure
{
    private const string IdentityNotFound = "Microsoft.ActiveDirectory.Management.ADIdentityNotFoundException";
    private const string ServerDown = "Microsoft.ActiveDirectory.Management.ADServerDownException";
    private const string EndpointNotFound = "System.ServiceModel.EndpointNotFoundException";
    private const string Fault = "System.ServiceModel.FaultException";

    // The socket errors that say the remote host was not reached or dropped the connection before answering. One of
    // this host's own (no buffer space, an aborted operation) says nothing about the server.
    private static readonly HashSet<SocketError> NoReply =
    [
        SocketError.ConnectionRefused,
        SocketError.ConnectionReset,
        SocketError.TimedOut,
        SocketError.HostDown,
        SocketError.HostUnreachable,
        SocketError.NetworkUnreachable,
        SocketError.HostNotFound,
    ];

    /// <summary>What <paramref name="error"/> says about the server its command was sent to.</summary>
    internal static DirectoryFailureKind Read(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var carried = ExceptionsCarriedBy(error).ToList();

        if (carried.Any(e => e is DirectorySessionException or CommandNotFoundException))
            return DirectoryFailureKind.SessionUnavailable;

        // An answer first: whatever else a failure carries, a server that said "no such object" answered. The session
        // is ruled out above, because PowerShell files a command it does not have under the not-found category too.
        if (carried.Any(ShowsAnAnswer))
            return DirectoryFailureKind.Answered;

        if (ShowsNoAnswerInEveryBranch(error, new HashSet<Exception>(ReferenceEqualityComparer.Instance)))
            return DirectoryFailureKind.DidNotAnswer;

        return carried.All(e => e is DirectoryUnavailableException)
            ? DirectoryFailureKind.Answered
            : DirectoryFailureKind.Unrecognised;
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
    /// PowerShell attached, and its inner exceptions - every child of an <see cref="AggregateException"/>, not the
    /// first alone, so that an answer in any of them is seen before anything is decided. Under <c>-ErrorAction Stop</c>
    /// the cmdlet's own exception sits in the thrown exception's error record, not in its inner exception; a
    /// terminating error carries it in both.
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
            if (e is AggregateException aggregate)
            {
                foreach (var child in aggregate.InnerExceptions)
                    pending.Enqueue(child);
            }
            else if (e.InnerException is { } inner)
            {
                pending.Enqueue(inner);
            }
        }
    }

    // What carries a command's failure rather than being it: PowerShell's own envelopes for a stopped or failed
    // command - and the placeholder it puts in the error record of an exception that has none of its own - and this
    // app's envelopes for a directory read.
    private static bool IsWrapper(Exception e) =>
        e is DirectoryUnavailableException or DirectorySessionException or ActionPreferenceStopException or CmdletInvocationException
            or ParentContainsErrorRecordException
        || e.GetType() == typeof(RuntimeException);

    private static bool ShowsAnAnswer(Exception e) =>
        IsNamed(e, IdentityNotFound)
        || IsNamed(e, Fault)
        || CategoryOf(e) is ErrorCategory.ObjectNotFound or ErrorCategory.PermissionDenied;

    private static bool ShowsNoAnswer(Exception e) =>
        e is TimeoutException
        || IsNamed(e, ServerDown)
        || IsNamed(e, EndpointNotFound)
        || e is SocketException { SocketErrorCode: var code } && NoReply.Contains(code)
        || CategoryOf(e) == ErrorCategory.ConnectionError;

    // Whether a failure, judged by itself, shows that its server did not answer. What one failure is carried in - its
    // error record's exception, its inner one - is one branch, which shows it where any of them does; each child of an
    // aggregate is a branch of its own, and the aggregate shows it only where every child does, so a branch that is
    // unrecognised on its own leaves the whole unrecognised. path guards against a cycle.
    private static bool ShowsNoAnswerInEveryBranch(Exception e, HashSet<Exception> path)
    {
        if (!path.Add(e))
            return false;

        try
        {
            if (ShowsNoAnswer(e))
                return true;

            if (e is IContainsErrorRecord { ErrorRecord.Exception: { } recorded } && ShowsNoAnswerInEveryBranch(recorded, path))
                return true;

            if (e is AggregateException aggregate)
                return aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(child => ShowsNoAnswerInEveryBranch(child, path));

            return e.InnerException is { } inner && ShowsNoAnswerInEveryBranch(inner, path);
        }
        finally
        {
            path.Remove(e);
        }
    }

    private static ErrorCategory? CategoryOf(Exception e) => (e as IContainsErrorRecord)?.ErrorRecord?.CategoryInfo.Category;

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
