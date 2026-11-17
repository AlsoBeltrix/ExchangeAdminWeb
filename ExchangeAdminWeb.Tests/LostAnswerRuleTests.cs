using System.Management.Automation;
using System.Management.Automation.Remoting;
using System.Management.Automation.Runspaces;
using System.Net.Sockets;
using ExchangeAdminWeb.Services;
using Reading = ExchangeAdminWeb.Services.ExchangeServiceBase.FailureReading;
using Tracker = ExchangeAdminWeb.Services.ExchangeServiceBase.ConnectionErrorTracker;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The shared rule that tells a write whose answer was lost from one Exchange refused
/// (<see cref="ExchangeServiceBase.OutcomeUnknown"/>): read from the failure's structure - the
/// exception types in the whole failure, and what a refusal's error record names - never from its words. A timeout
/// or a dropped request says nothing of a connection or a session and is a lost answer; a refusal that speaks of one is
/// a refusal still; and a failure that shows neither is unknown, never "refused". A refusal takes positive evidence: an
/// error from the far end that names what the cmdlet refused. The ids of a response are on every error response and
/// prove none.
/// </summary>
/// <remarks>
/// The failures that go through the base's own invoke are made by a real in-process runspace, so they are PowerShell's
/// own, in the shapes the Exchange Online module gives them in REST mode: an error the service answered with is a record
/// the module's proxy writes - a plain exception under an id of the response's server and request, with the category
/// and the exception type the response named, when it named any - and rethrows; a request that got no answer is a bare
/// error it writes and rethrows, with none of them. No Exchange.
/// </remarks>
public class LostAnswerRuleTests
{
    private sealed class Base : ExchangeServiceBase
    {
        private Base() : base(null!, null!, null!, "") { }

        /// <summary>The base's own invoke of what <paramref name="script"/> does, on <paramref name="tracker"/>: what it threw.</summary>
        public static Exception Failure(string script, Tracker tracker)
        {
            using var ps = PowerShell.Create();
            ps.AddScript(script);
            return Assert.ThrowsAny<Exception>(() => Invoke(ps, tracker));
        }

        public static IReadOnlyList<string> BestEffort(string script, Tracker tracker)
        {
            using var ps = PowerShell.Create();
            ps.AddScript(script);
            InvokeBestEffort(ps, tracker, out var errors);
            return errors;
        }

        public static void Optional(string script, Tracker tracker)
        {
            using var ps = PowerShell.Create();
            ps.AddScript(script);
            InvokeOptional(ps, tracker);
        }

        /// <summary>
        /// The base's own invoke of a command added by name, as the services add theirs - so the invoke knows which
        /// command it was asked to run - once <paramref name="define"/> has set up the runspace: what it threw.
        /// </summary>
        public static Exception FailureOf(string? define, Action<PowerShell> command, Tracker tracker)
        {
            using var ps = PowerShell.Create();
            if (define is not null)
            {
                ps.AddScript(define);
                ps.Invoke();
                ps.Commands.Clear();
            }

            command(ps);
            return Assert.ThrowsAny<Exception>(() => Invoke(ps, tracker));
        }
    }

    // What the module says of a request that got no answer - a timeout, a dropped request. None of the words a dead
    // session is read by.
    private const string NoAnswer = "A server side error has occurred because of which the operation could not be completed. "
        + "Please try again after some time. If the problem still persists, please reach out to MS support.";

    // An HTTP client's own words for a timeout and for a request that failed in transit.
    private const string TimedOut = "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.";
    private const string Dropped = "An error occurred while sending the request.";

    // Exchange's refusal of a request it processed, in words a dead session is read by.
    private const string RefusalNamingAConnection = "The connection to the server could not be completed, and the session has ended.";

    private const string ResponseIds = "[Server=AB1PR01MB0001,RequestId=00000000-0000-0000-0000-000000000000,TimeStamp=Fri, 30 Oct 2026 12:00:00 GMT]";

    // As the Exchange Online module's proxy fails a cmdlet: a nested function writes the error - a record of its own for
    // an error the service answered with, a bare error when no answer came - and the cmdlet's catch rethrows it. The
    // record is a plain exception under the response's ids; its category and its reason are what the response named
    // (the cmdlet's category, the type of its exception), and "NotSpecified" and "Exception" when it named none - the
    // one production refusal on record named none.
    private const string Proxy = $$"""
        function Write-ErrorMessage {
            [CmdletBinding()] param($Record)
            if ($Record) { $PSCmdlet.WriteError($Record) } else { Write-Error -Message '{{NoAnswer}}' }
        }
        function Set-Thing {
            [CmdletBinding()] param($Record)
            try { Write-ErrorMessage -Record $Record } catch { throw $_ }
        }
        function New-Answer($Text, $Category = 'NotSpecified', $Reason = 'Exception') {
            $record = [System.Management.Automation.ErrorRecord]::new([Exception]::new("||$Text"), '{{ResponseIds}}', $Category, $null)
            $record.CategoryInfo.Reason = $Reason
            $record
        }

        """;

    // A refusal by the cmdlet, in words a dead session is read by: the response named the category it refused under.
    private const string AnsweredRefusal = Proxy + $"Set-Thing -Record (New-Answer '{RefusalNamingAConnection}' 'PermissionDenied')";

    private static ErrorRecord Record(Exception exception, string id = "StandIn", ErrorCategory category = ErrorCategory.NotSpecified, string? reason = null)
    {
        var record = new ErrorRecord(exception, id, category, null);
        if (reason is not null)
            record.CategoryInfo.Reason = reason;
        return record;
    }

    // ---- no answer came back: by the type, wherever it sits --------------------------------------

    private static Exception Transport(string type) => type switch
    {
        nameof(HttpRequestException) => new HttpRequestException(Dropped),
        nameof(TaskCanceledException) => new TaskCanceledException(TimedOut),
        nameof(OperationCanceledException) => new OperationCanceledException("The operation was canceled."),
        nameof(TimeoutException) => new TimeoutException("The operation has timed out."),
        nameof(IOException) => new IOException("Unable to read data from the transport."),
        nameof(SocketException) => new SocketException(10054),
        nameof(System.Net.WebException) => new System.Net.WebException("The request was aborted."),
        nameof(PSRemotingTransportException) => new PSRemotingTransportException("Processing data from remote server stand-in failed."),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    [Theory]
    [InlineData(nameof(HttpRequestException))]
    [InlineData(nameof(TaskCanceledException))]
    [InlineData(nameof(OperationCanceledException))]
    [InlineData(nameof(TimeoutException))]
    [InlineData(nameof(IOException))]
    [InlineData(nameof(SocketException))]
    [InlineData(nameof(System.Net.WebException))]
    [InlineData(nameof(PSRemotingTransportException))]
    public void ATransportFailure_IsALostAnswer_ByItsType_WhereverItSitsInTheFailure(string type)
    {
        var transport = Transport(type);
        Exception[] carried =
        [
            transport,
            new InvalidOperationException("the step failed", transport),
            new AggregateException(new InvalidOperationException("another part"), new InvalidOperationException("the step failed", transport)),
            new RuntimeException("the command stopped", null, Record(transport)),
        ];

        // The token is a caller's that nobody cancelled: no cancellation here is its own.
        Assert.All(carried, failure =>
        {
            Assert.True(ExchangeServiceBase.IsAnswerLost(failure, TestContext.Current.CancellationToken));
            Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, new Tracker()));
        });
    }

    // A module that fails to load throws file-system exceptions, which are IOExceptions too: no request was in flight,
    // so none is a lost answer by its type. (It decides nothing either, and so reads unknown - never a refusal.)
    [Theory]
    [InlineData(nameof(FileNotFoundException))]
    [InlineData(nameof(FileLoadException))]
    [InlineData(nameof(DirectoryNotFoundException))]
    [InlineData(nameof(System.IO.DriveNotFoundException))]
    [InlineData(nameof(PathTooLongException))]
    public void AFileThatCouldNotBeFoundOrLoaded_IsNoTransportFailure_ThoughItIsAnIOException(string type)
    {
        IOException file = type switch
        {
            nameof(FileNotFoundException) => new FileNotFoundException("Could not load file or assembly 'Microsoft.Exchange.Management.RestApiClient'."),
            nameof(FileLoadException) => new FileLoadException("Could not load file or assembly 'Microsoft.Identity.Client'."),
            nameof(DirectoryNotFoundException) => new DirectoryNotFoundException("Could not find a part of the path."),
            nameof(System.IO.DriveNotFoundException) => new System.IO.DriveNotFoundException("Could not find the drive."),
            _ => new PathTooLongException("The specified path is too long."),
        };

        Assert.False(ExchangeServiceBase.IsAnswerLost(file, TestContext.Current.CancellationToken));
        Assert.False(ExchangeServiceBase.IsAnswerLost(new InvalidOperationException("the module could not be loaded", file), TestContext.Current.CancellationToken));
        // A stream that broke is still one.
        Assert.True(ExchangeServiceBase.IsAnswerLost(new EndOfStreamException("Unable to read beyond the end of the stream."), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void WordsAlone_AreNoTransportFailure()
    {
        Assert.False(ExchangeServiceBase.IsAnswerLost(new InvalidOperationException("The remote session was unexpectedly closed: the connection was aborted."), TestContext.Current.CancellationToken));
        Assert.False(ExchangeServiceBase.IsAnswerLost(null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ATimeout_ThroughTheBasesInvoke_IsUnknown_AndIsNoRetry()
    {
        foreach (var thrown in new[]
        {
            $"throw [System.Threading.Tasks.TaskCanceledException]::new('{TimedOut}')",
            $"throw [System.Net.Http.HttpRequestException]::new('{Dropped}')",
        })
        {
            var tracker = new Tracker();
            var failure = Base.Failure(thrown, tracker);

            Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
            Assert.Equal(Reading.AnswerLost, tracker.Reading);
            Assert.False(tracker.HasRetriablePrecheckError);
        }
    }

    // The shape that matters most: the module swallows the timeout and says only that the operation could not be
    // completed. Nothing in it is a transport failure's type or a dead session's word; nothing in it is an answer either.
    [Theory]
    [InlineData(" -ErrorAction Stop")]
    [InlineData("")]
    public void ARequestThatGotNoAnswer_AsTheModuleReportsIt_IsUnknown_NeverARefusal(string errorAction)
    {
        var tracker = new Tracker();
        var failure = Base.Failure(Proxy + "Set-Thing" + errorAction, tracker);

        Assert.Contains(NoAnswer, failure.Message, StringComparison.Ordinal);
        Assert.False(ExoConnectionPool.IsConnectionError(failure)); // the premise: its words name no connection or session
        Assert.Equal(Reading.Undecided, tracker.Reading);
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
        Assert.False(tracker.HasRetriablePrecheckError);
    }

    // ---- Exchange answered: a refusal, whatever its words ------------------------------------------

    // The id of an error that came back over a remoting session from an Exchange cmdlet, as the repo records it.
    private const string RemotingIds = "[Server=EX01,RequestId=00000000-0000-0000-0000-000000000000,TimeStamp=10/22/2026 12:00:00 PM]";

    // An error from the far end that names what the cmdlet refused: positive evidence of a refusal, each in words a dead
    // session is read by.
    private static Exception Refusal(string named) => named switch
    {
        // The category the cmdlet filed its refusal under, on the record the Exchange Online module built from the response.
        "an argument that is not valid" => Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, ErrorCategory.InvalidArgument)),
        "a permission denied" => Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, ErrorCategory.PermissionDenied)),
        "an object not found, by category" => Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, ErrorCategory.ObjectNotFound)),
        "a resource that exists" => Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, ErrorCategory.ResourceExists)),
        // The type of the exception the cmdlet raised: the reason the response named, and remoting's failure category.
        "a not-found, by the reason the response named" =>
            Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, reason: "ManagementObjectNotFoundException")),
        "no permission entry, by the reason the response named" =>
            Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, reason: "UserNotFoundInPermissionEntryException")),
        "a parameter the far end could not bind, by the reason" =>
            Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, reason: "ParameterBindingValidationException")),
        "a not-found, by remoting's failure category" => Thrown(Record(new Exception(RefusalNamingAConnection),
            RemotingIds + " [FailureCategory=Cmdlet-ManagementObjectNotFoundException] 2B5E15D7,Microsoft.Exchange.Management.RecipientTasks.SetMailbox")),
        // The server's own exception, which the module files on the exception it builds: its class.
        "the server's exception, a not-found" =>
            WithTheServersException(new Exception(RefusalNamingAConnection), "Microsoft.Exchange.Configuration.Tasks.ManagementObjectNotFoundException"),
        _ => throw new ArgumentOutOfRangeException(nameof(named), named, null),
    };

    // As PowerShell throws an error record: a RuntimeException that carries it.
    private static RuntimeException Thrown(ErrorRecord record) => new(record.Exception.Message, null, record);

    private static Exception WithTheServersException(Exception built, string? className)
    {
        var server = new PSObject();
        server.Properties.Add(new PSNoteProperty("Message", built.Message));
        if (className is not null)
            server.Properties.Add(new PSNoteProperty("ClassName", className));
        built.Data[ExchangeServiceBase.ServerExceptionDataKey] = server;
        return built;
    }

    [Theory]
    [InlineData("an argument that is not valid")]
    [InlineData("a permission denied")]
    [InlineData("an object not found, by category")]
    [InlineData("a resource that exists")]
    [InlineData("a not-found, by the reason the response named")]
    [InlineData("no permission entry, by the reason the response named")]
    [InlineData("a parameter the far end could not bind, by the reason")]
    [InlineData("a not-found, by remoting's failure category")]
    [InlineData("the server's exception, a not-found")]
    public void AnErrorFromTheFarEndThatNamesARefusal_IsARefusal_ThoughItsWordsNameAConnectionOrASession(string named)
    {
        var refusal = Refusal(named);
        Exception[] carried = [refusal, new InvalidOperationException(refusal.Message, refusal)];

        Assert.All(carried, failure =>
        {
            Assert.True(ExoConnectionPool.IsConnectionError(failure)); // the premise: by its words it would be a dead session
            Assert.True(ExchangeServiceBase.IsAnsweredError(failure));
            Assert.False(ExchangeServiceBase.OutcomeUnknown(failure, new Tracker()));
        });
    }

    // The ids of a response are on every error response - a failure at the service's edge after the write was
    // committed, a timeout between its front and back ends, a throttling answer. With no refusal named they prove
    // nothing; and a category or a type on an error made on this side proves nothing either.
    private static Exception NoRefusalNamed(string what) => what switch
    {
        "the response's ids and nothing else" => Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds)),
        "an id that only opens with a bracket" => Thrown(Record(new Exception(RefusalNamingAConnection), "[] the connection was closed", ErrorCategory.InvalidArgument)),
        "a category of the service, not of a refusal" => Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, ErrorCategory.ResourceUnavailable)),
        "a timeout's category" => Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, ErrorCategory.OperationTimeout)),
        "an operation that is not valid now" => Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, ErrorCategory.InvalidOperation)),
        "a write error's category" => Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, ErrorCategory.WriteError)),
        "a transient type, by the reason the response named" =>
            Thrown(Record(new Exception(RefusalNamingAConnection), ResponseIds, reason: "ConnectionFailedTransientException")),
        "a transient type, by remoting's failure category" => Thrown(Record(new Exception(RefusalNamingAConnection),
            RemotingIds + " [FailureCategory=Cmdlet-ADTransientException] 2B5E15D7,Microsoft.Exchange.Management.RecipientTasks.SetMailbox")),
        "a type nobody listed, by remoting's failure category" => Thrown(Record(new Exception(RefusalNamingAConnection),
            RemotingIds + " [FailureCategory=Cmdlet-RecipientTaskException] 2B5E15D7,Microsoft.Exchange.Management.RecipientTasks.SetMailbox")),
        "the server's exception, a transient one" =>
            WithTheServersException(new Exception(RefusalNamingAConnection), "Microsoft.Exchange.Data.Storage.ConnectionFailedTransientException"),
        "the server's exception, with no class" => WithTheServersException(new Exception(RefusalNamingAConnection), null),
        "a refusal's category on an error made on this side" => Thrown(Record(new Exception(RefusalNamingAConnection), "StandIn", ErrorCategory.InvalidArgument)),
        "a not-found type on an error made on this side" => Thrown(Record(new Exception(RefusalNamingAConnection), "StandIn", reason: "ManagementObjectNotFoundException")),
        // PowerShell's own, with nothing to say they are of the command that was invoked.
        "a parameter not bound, of a command nobody names" => new ParameterBindingException("A parameter cannot be found that matches parameter name 'Session'."),
        "a command not found, of a command nobody names" => new CommandNotFoundException("The term 'Write-SessionLog' is not recognized as a name of a cmdlet."),
        _ => throw new ArgumentOutOfRangeException(nameof(what), what, null),
    };

    [Theory]
    [InlineData("the response's ids and nothing else")]
    [InlineData("an id that only opens with a bracket")]
    [InlineData("a category of the service, not of a refusal")]
    [InlineData("a timeout's category")]
    [InlineData("an operation that is not valid now")]
    [InlineData("a write error's category")]
    [InlineData("a transient type, by the reason the response named")]
    [InlineData("a transient type, by remoting's failure category")]
    [InlineData("a type nobody listed, by remoting's failure category")]
    [InlineData("the server's exception, a transient one")]
    [InlineData("the server's exception, with no class")]
    [InlineData("a refusal's category on an error made on this side")]
    [InlineData("a not-found type on an error made on this side")]
    [InlineData("a parameter not bound, of a command nobody names")]
    [InlineData("a command not found, of a command nobody names")]
    public void AnErrorThatNamesNoRefusalByTheCmdlet_IsNotAnswered_AndItsOutcomeIsUnknown(string what)
    {
        var failure = NoRefusalNamed(what);

        Assert.False(ExchangeServiceBase.IsAnsweredError(failure));
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, new Tracker()));
        Assert.True(ExchangeServiceBase.OutcomeUnknown(new InvalidOperationException(failure.Message, failure), new Tracker()));
    }

    // ---- over a remoting session: the same evidence, and no other ----------------------------------

    private static RemotingErrorRecord FromTheFarEnd(ErrorRecord remote) => new(remote, new OriginInfo("onprem01", Guid.Empty));

    // An error that came back from on-premises Exchange. That it came back is not a refusal: on-premises Exchange
    // reports a lost answer of its own that way - its directory call timed out, a transient directory error - and the
    // remoting client a failed job. It is a refusal when the remote record names one.
    private static Exception Remote(string what) => what switch
    {
        "a not-found, by its failure category" => Thrown(FromTheFarEnd(Record(new RemoteException(RefusalNamingAConnection),
            RemotingIds + " [FailureCategory=Cmdlet-ManagementObjectNotFoundException] 2B5E15D7,Microsoft.Exchange.Management.RecipientTasks.AddADPermission"))),
        "an argument refused, by its category" =>
            Thrown(FromTheFarEnd(Record(new RemoteException(RefusalNamingAConnection), "StandIn", ErrorCategory.InvalidArgument))),
        "a permission denied, on a record that is a remote exception's" =>
            Thrown(Record(new RemoteException(RefusalNamingAConnection), "StandIn", ErrorCategory.PermissionDenied)),
        "no permission entry, by its reason" =>
            Thrown(FromTheFarEnd(Record(new RemoteException(RefusalNamingAConnection), "StandIn", reason: "UserNotFoundInPermissionEntryException"))),
        "a remote exception and nothing else" => new RemoteException(RefusalNamingAConnection),
        "a remoting error record and nothing else" => Thrown(FromTheFarEnd(Record(new RemoteException(RefusalNamingAConnection)))),
        "a transient directory error" => Thrown(FromTheFarEnd(Record(
            new RemoteException("Active Directory operation failed on DC01. The connection to the server is not operational."),
            RemotingIds + " [FailureCategory=Cmdlet-ADTransientException] 1A2B3C4D,Microsoft.Exchange.Management.RecipientTasks.AddADPermission",
            ErrorCategory.ResourceUnavailable, "ADTransientException"))),
        "a timeout of its own" => Thrown(FromTheFarEnd(Record(
            new RemoteException("The session's call to the directory timed out before it answered."),
            RemotingIds + " [FailureCategory=Cmdlet-TimeoutException] 1A2B3C4D,Microsoft.Exchange.Management.RecipientTasks.AddADPermission",
            ErrorCategory.OperationTimeout, "TimeoutException"))),
        "a client job failure" =>
            Thrown(FromTheFarEnd(Record(new RuntimeException("The background job of the remote session failed."), "JobFailure", ErrorCategory.OpenError))),
        _ => throw new ArgumentOutOfRangeException(nameof(what), what, null),
    };

    [Theory]
    [InlineData("a not-found, by its failure category", false)]
    [InlineData("an argument refused, by its category", false)]
    [InlineData("a permission denied, on a record that is a remote exception's", false)]
    [InlineData("no permission entry, by its reason", false)]
    [InlineData("a remote exception and nothing else", true)]
    [InlineData("a remoting error record and nothing else", true)]
    [InlineData("a transient directory error", true)]
    [InlineData("a timeout of its own", true)]
    [InlineData("a client job failure", true)]
    public void AnErrorThatCameBackOverRemoting_IsARefusalOnlyWhenItNamesOne(string what, bool unknown)
    {
        var failure = Remote(what);

        Assert.False(ExchangeServiceBase.IsAnswerLost(failure, TestContext.Current.CancellationToken)); // the premise: none is a failed transport by its type
        Assert.Equal(!unknown, ExchangeServiceBase.IsAnsweredError(failure));
        Assert.Equal(unknown, ExchangeServiceBase.OutcomeUnknown(failure, new Tracker()));
    }

    // As remoting hands back an error of the far end to a write: a record on Invoke-Command's error stream, which does
    // not throw - the write's Invoke-Command sets no -ErrorAction.
    private const string RemoteSession = """
        function Invoke-Remote {
            [CmdletBinding()] param($Text, $Id = 'StandIn', $Category = 'NotSpecified', $Reason = 'RemoteException')
            $record = [System.Management.Automation.ErrorRecord]::new([System.Management.Automation.RemoteException]::new($Text), $Id, $Category, $null)
            $record.CategoryInfo.Reason = $Reason
            $PSCmdlet.WriteError([System.Management.Automation.Runspaces.RemotingErrorRecord]::new(
                $record, [System.Management.Automation.Remoting.OriginInfo]::new('onprem01', [guid]::Empty)))
        }

        """;

    [Theory]
    [InlineData("'Access to the session is denied.' 'StandIn' 'PermissionDenied'", false)]
    [InlineData("'The object could not be found.' '" + RemotingIds + " [FailureCategory=Cmdlet-ManagementObjectNotFoundException] 2B5E15D7,AddADPermission'", false)]
    [InlineData("'The remote command failed.'", true)]
    [InlineData("'Active Directory operation failed on DC01. The server is not operational.' '" + RemotingIds + " [FailureCategory=Cmdlet-ADTransientException] 1A2B3C4D,AddADPermission' 'ResourceUnavailable' 'ADTransientException'", true)]
    [InlineData("'The background job of the remote session failed.' 'JobFailure' 'OpenError' 'RuntimeException'", true)]
    public void AnErrorOfTheFarEnd_OnTheErrorStream_ThroughTheBasesInvoke_IsARefusalOnlyWhenItNamesOne(string remoteError, bool unknown)
    {
        var tracker = new Tracker();
        var failure = Base.Failure(RemoteSession + "Invoke-Remote " + remoteError, tracker);

        Assert.Equal(unknown ? Reading.Undecided : Reading.Answered, tracker.Reading);
        Assert.Equal(unknown, ExchangeServiceBase.OutcomeUnknown(failure, tracker));
    }

    [Theory]
    [InlineData(" -ErrorAction Stop")] // thrown: the record rides the exception
    [InlineData("")]                    // written: the record is on the error stream, which the invoke clears
    public void AnAnsweredRefusalNamingAConnection_ThroughTheBasesInvoke_IsARefusal(string errorAction)
    {
        var tracker = new Tracker();
        var failure = Base.Failure(AnsweredRefusal + errorAction, tracker);

        Assert.Contains(RefusalNamingAConnection, failure.Message, StringComparison.Ordinal);
        Assert.Equal(Reading.Answered, tracker.Reading);
        Assert.False(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
    }

    // The service answered - the record carries its response's ids - and named no refusal by the cmdlet: a failure at
    // its edge that speaks of a connection, a throttling answer, a transient failure of the cmdlet's own. Before, the
    // ids alone made each a refusal; the first was unknown by its words before that. Each is unknown.
    [Theory]
    [InlineData("The connection to the server could not be completed.", "NotSpecified", "Exception", " -ErrorAction Stop")]
    [InlineData("The connection to the server could not be completed.", "NotSpecified", "Exception", "")]
    [InlineData("The server encountered an internal error and could not complete the request.", "NotSpecified", "Exception", " -ErrorAction Stop")]
    [InlineData("Too many requests. The request was throttled, try again in 30 seconds.", "ResourceUnavailable", "Exception", " -ErrorAction Stop")]
    [InlineData("Too many requests. The request was throttled, try again in 30 seconds.", "LimitsExceeded", "OverBudgetException", "")]
    [InlineData("Active Directory operation failed. The server is not operational.", "ResourceUnavailable", "ADTransientException", " -ErrorAction Stop")]
    [InlineData("The operation could not be completed.", "WriteError", "RecipientTaskException", "")]
    public void AnErrorTheServiceAnsweredWith_ThatNamesNoRefusal_ThroughTheBasesInvoke_IsUnknown(string text, string category, string reason, string errorAction)
    {
        var tracker = new Tracker();
        var failure = Base.Failure(Proxy + $"Set-Thing -Record (New-Answer '{text}' '{category}' '{reason}'){errorAction}", tracker);

        Assert.Contains(text, failure.Message, StringComparison.Ordinal);
        Assert.Equal(Reading.Undecided, tracker.Reading);
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
        Assert.False(tracker.HasRetriablePrecheckError);
    }

    [Fact]
    public void AFailureThatShowsNoAnswer_IsNotAnAnsweredError()
    {
        Assert.False(ExchangeServiceBase.IsAnsweredError(null));
        Assert.False(ExchangeServiceBase.IsAnsweredError(new InvalidOperationException(RefusalNamingAConnection)));
        Assert.False(ExchangeServiceBase.IsAnsweredError(new RuntimeException(NoAnswer, null, Record(new Exception(NoAnswer), "Microsoft.PowerShell.Commands.WriteErrorException,Write-ErrorMessage"))));
    }

    // PowerShell's own refusal counts when it is of the very command the invoke was asked to run: nothing was sent. The
    // same failure of a command a script ran further down - the module's proxies are script - can come after the
    // response, and decides nothing.
    [Fact]
    public void PowerShellNotStartingTheInvokedCommand_IsARefusal_AndTheSameFailureFurtherDown_IsNot()
    {
        var missing = new Tracker();
        var notFound = Base.FailureOf(null, ps => ps.AddCommand("Set-NoSuchSessionThing").AddParameter("Identity", "x"), missing);
        Assert.Equal(Reading.Answered, missing.Reading);
        Assert.False(ExchangeServiceBase.OutcomeUnknown(notFound, missing));

        var unbound = new Tracker();
        var notBound = Base.FailureOf(null, ps => ps.AddCommand("Get-Date").AddParameter("NoSuchSessionParameter", 1), unbound);
        Assert.Equal(Reading.Answered, unbound.Reading);
        Assert.False(ExchangeServiceBase.OutcomeUnknown(notBound, unbound));

        // A proxy that has sent its request, then fails to start a command of its own.
        const string proxy = """
            function Set-Thing { [CmdletBinding()] param($Fails) if ($Fails -eq 'missing') { Write-NoSuchSessionLog } else { Get-Date -NoSuchSessionParameter 1 } }
            """;
        foreach (var fails in new[] { "missing", "unbound" })
        {
            var nested = new Tracker();
            var further = Base.FailureOf(proxy, ps => ps.AddCommand("Set-Thing").AddParameter("Fails", fails), nested);
            Assert.Equal(Reading.Undecided, nested.Reading);
            Assert.True(ExchangeServiceBase.OutcomeUnknown(further, nested));
        }
    }

    // ---- both, or neither: unknown ------------------------------------------------------------------

    [Fact]
    public void AnAnswerAndAFailedTransportTogether_AreUnknown()
    {
        // On the stream: Exchange's refusal, then the session breaking.
        var tracker = new Tracker();
        var failure = Base.Failure(Proxy + $$"""
            function Send-Both {
                [CmdletBinding()] param()
                $PSCmdlet.WriteError((New-Answer '{{RefusalNamingAConnection}}' 'PermissionDenied'))
                $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
                    [System.Management.Automation.Remoting.PSRemotingTransportException]::new('Processing data from remote server stand-in failed.'),
                    'JobFailure', 'OpenError', $null))
            }
            Send-Both
            """, tracker);

        Assert.Equal(Reading.AnswerLost, tracker.Reading);
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));

        // In one exception: a refusal that wraps a timeout.
        var both = new InvalidOperationException(RefusalNamingAConnection, new RuntimeException(RefusalNamingAConnection,
            new TimeoutException("The operation has timed out."), Record(new Exception(RefusalNamingAConnection), ResponseIds, ErrorCategory.PermissionDenied)));
        Assert.True(ExchangeServiceBase.IsAnsweredError(both));
        Assert.True(ExchangeServiceBase.OutcomeUnknown(both, new Tracker()));
    }

    [Fact]
    public void AnAnswerBesideAnErrorThatDecidesNothing_IsUnknown()
    {
        var tracker = new Tracker();
        var failure = Base.Failure(Proxy + $$"""
            function Send-Both {
                [CmdletBinding()] param()
                Write-Error -Message 'Maximum retry count reached.'
                $PSCmdlet.WriteError((New-Answer '{{RefusalNamingAConnection}}' 'PermissionDenied'))
            }
            Send-Both
            """, tracker);

        Assert.Equal(Reading.Undecided, tracker.Reading);
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
    }

    [Fact]
    public void AFailureThatShowsNeither_IsUnknown_NeverARefusal()
    {
        var tracker = new Tracker();
        var failure = Base.Failure("throw 'the mailbox is on litigation hold'", tracker);

        Assert.Equal(Reading.Undecided, tracker.Reading);
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
        // And with no invoke's reading to go by: the exception alone decides nothing.
        Assert.True(ExchangeServiceBase.OutcomeUnknown(new InvalidOperationException("the mailbox is on litigation hold"), new Tracker()));

        // Text that was thrown is no error id, though PowerShell makes one of it: words that look like Exchange's ids are
        // words still.
        var thrownText = new Tracker();
        var looksAnswered = Base.Failure($"throw '{ResponseIds} the session was lost'", thrownText);
        Assert.Equal(Reading.Undecided, thrownText.Reading);
        Assert.True(ExchangeServiceBase.OutcomeUnknown(looksAnswered, thrownText));
    }

    // PowerShell flagged the call and left no error record: the write is not confirmed, as the base's own comment on
    // that message says - an unknown outcome, not a refusal.
    [Fact]
    public void ACallFlaggedWithNoErrorRecord_IsUnknown_NotARefusal()
    {
        var tracker = new Tracker();
        var failure = Base.Failure("Get-Item 'C:\\definitely-not-here-lost-answer' -ErrorAction SilentlyContinue; 'value'", tracker);

        Assert.Equal(ExchangeServiceBase.ErrorNotSurfaced, failure.Message);
        Assert.Equal(Reading.Undecided, tracker.Reading);
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
        Assert.False(tracker.HasConnectionError); // and still no dead session: the connection goes back to the pool

        var bestEffort = new Tracker();
        Assert.Equal([ExchangeServiceBase.ErrorNotSurfaced],
            Base.BestEffort("Get-Item 'C:\\definitely-not-here-lost-answer' -ErrorAction SilentlyContinue; 'value'", bestEffort));
        Assert.Equal(Reading.Undecided, bestEffort.Reading);
    }

    [Fact]
    public void ATrackerNothingFailedOn_HoldsNoReading()
    {
        var tracker = new Tracker();
        Assert.Equal(Reading.None, tracker.Reading);

        // An optional read that only suppressed an error of its own did not fail, and a command that answers leaves none.
        Base.Optional("Get-Item 'C:\\definitely-not-here-lost-answer' -ErrorAction SilentlyContinue; 'value'", tracker);
        Assert.Empty(Base.BestEffort("'value'", tracker));
        Assert.Equal(Reading.None, tracker.Reading);
    }

    // ---- never unknown: nothing was sent, or the caller's own cancel --------------------------------

    [Theory]
    [InlineData("You must call Connect-ExchangeOnline before calling any other cmdlet.")]
    [InlineData("Exception calling \"GetCurrentConnectionContext\" with \"1\" argument(s)")]
    public void ThePreFlightError_ProvesNoCmdletRan_AndIsNeverUnknown(string preFlight)
    {
        var tracker = new Tracker();
        var failure = Base.Failure($"throw '{preFlight}'", tracker);

        Assert.True(tracker.HasRetriablePrecheckError);
        Assert.False(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
        Assert.False(ExchangeServiceBase.OutcomeUnknown(new InvalidOperationException(preFlight), new Tracker()));
    }

    // The pre-flight error's words do not outrank a lost answer's structure: beside a failed transport they are a request
    // that was in flight. It is unknown, and it is not the one failure the pool runs again.
    [Theory]
    [InlineData("thrown")]  // one exception: a timeout whose text is the pre-flight error's
    [InlineData("written")] // two errors on the stream, which the invoke clears: the pre-flight text, then the transport failing
    public void ThePreFlightErrorsWords_BesideALostAnswersStructure_AreUnknown_AndNeverRetriable(string how)
    {
        const string preFlight = "You must call Connect-ExchangeOnline before calling any other cmdlet.";
        const string written = $$"""
            function Send-Both {
                [CmdletBinding()] param()
                Write-Error -Message '{{preFlight}}'
                $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
                    [System.Management.Automation.Remoting.PSRemotingTransportException]::new('Processing data from remote server stand-in failed.'),
                    'JobFailure', 'OpenError', $null))
            }
            Send-Both
            """;
        var tracker = new Tracker();
        var failure = Base.Failure(how == "thrown" ? $"throw [System.Threading.Tasks.TaskCanceledException]::new('{preFlight}')" : written, tracker);

        Assert.Contains("Connect-ExchangeOnline", failure.Message, StringComparison.Ordinal); // the premise: the words are there
        Assert.Equal(Reading.AnswerLost, tracker.Reading);
        Assert.False(tracker.HasRetriablePrecheckError);
        Assert.True(tracker.HasConnectionError); // still a suspect session: discarded, and not run again
        Assert.False(ExoConnectionPool.IsRetriablePrecheckError(failure));
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));

        // The words alone are still the pre-flight error; a failed transport anywhere under them is not.
        Assert.True(ExoConnectionPool.IsRetriablePrecheckError(new InvalidOperationException(preFlight)));
        Assert.False(ExoConnectionPool.IsRetriablePrecheckError(new InvalidOperationException(preFlight, new TimeoutException("The operation has timed out."))));
    }

    // A tracker carries the pre-flight error of every command of its operation: one an earlier command met does not make
    // a later command's lost answer a known outcome.
    [Fact]
    public void ALostAnswer_OnATrackerAnEarlierCommandFlaggedForThePreFlightError_IsStillUnknown()
    {
        var tracker = new Tracker { HasRetriablePrecheckError = true };

        Assert.True(ExchangeServiceBase.OutcomeUnknown(new HttpRequestException("An error occurred while sending the request."), tracker));
    }

    [Fact]
    public void TheCallersOwnCancellation_IsNeverALostAnswer_AnyOtherCancellationIs()
    {
        using var caller = new CancellationTokenSource();
        using var another = new CancellationTokenSource();
        caller.Cancel();
        another.Cancel();
        var own = new OperationCanceledException("The operation was canceled.", caller.Token);
        var wrapped = new InvalidOperationException("the read was cancelled", own);
        var someoneElses = new OperationCanceledException("The operation was canceled.", another.Token);
        var timeout = new TaskCanceledException(TimedOut);

        // The caller's token reaches the rule on its tracker.
        Assert.False(ExchangeServiceBase.IsAnswerLost(own, caller.Token));
        Assert.False(ExchangeServiceBase.IsAnswerLost(wrapped, caller.Token));
        Assert.False(ExchangeServiceBase.OutcomeUnknown(own, new Tracker(caller.Token)));
        Assert.False(ExchangeServiceBase.OutcomeUnknown(wrapped, new Tracker(caller.Token)));

        // Any other cancellation is a timeout nobody here asked for - under the same tracker too.
        Assert.True(ExchangeServiceBase.IsAnswerLost(someoneElses, caller.Token));
        Assert.True(ExchangeServiceBase.OutcomeUnknown(someoneElses, new Tracker(caller.Token)));
        Assert.True(ExchangeServiceBase.OutcomeUnknown(timeout, new Tracker(caller.Token)));

        // A tracker that carries no token - a write's - has no caller's cancel to tell apart: a cancellation out of its
        // invoke is somebody else's.
        Assert.True(ExchangeServiceBase.OutcomeUnknown(own, new Tracker()));

        // And a token that was never cancelled asked for nothing.
        using var live = new CancellationTokenSource();
        Assert.True(ExchangeServiceBase.OutcomeUnknown(new OperationCanceledException("The operation was canceled.", live.Token), new Tracker(live.Token)));
    }

    // ---- the pool: a lost answer is never sent again --------------------------------------------------

    private sealed class CountingPool
    {
        public int Borrows;
        public int Returns;
        public int Discards;

        public Task<PooledRunspace> Borrow()
        {
            Borrows++;
            return Task.FromResult(new PooledRunspace(RunspaceFactory.CreateRunspace(), PowerShell.Create()));
        }

        public void Return(PooledRunspace pooled) => Returns++;

        public void Discard(PooledRunspace pooled) => Discards++;
    }

    private static Exception Lost(string how) => how switch
    {
        "a timeout" => new TaskCanceledException(TimedOut),
        "a dropped request" => new HttpRequestException(Dropped),
        "no answer, as the module reports it" => new InvalidOperationException(NoAnswer),
        "a session that closed, by its words" => new InvalidOperationException("The remote session was unexpectedly closed: the connection was aborted."),
        "a remoting transport failure" => new RuntimeException("stopped", null, Record(new PSRemotingTransportException("Processing data from remote server stand-in failed."))),
        "a timeout in the pre-flight error's words" => new TaskCanceledException("You must call Connect-ExchangeOnline before calling any other cmdlet."),
        _ => throw new ArgumentOutOfRangeException(nameof(how), how, null),
    };

    // Whatever this rule reads as a lost answer, the pool runs the delegate once: its only retry is the pre-flight
    // error that proves no cmdlet ran - and not that error's words on a failure whose structure shows a lost answer.
    // Every delegate here opts in to a retry, as the single-write callers do.
    [Theory]
    [InlineData("a timeout")]
    [InlineData("a dropped request")]
    [InlineData("no answer, as the module reports it")]
    [InlineData("a session that closed, by its words")]
    [InlineData("a remoting transport failure")]
    [InlineData("a timeout in the pre-flight error's words")]
    public async Task ALostAnswer_IsNeverRunAgainByThePool_ThrownOrFlagged(string how)
    {
        var lost = Lost(how);
        Assert.True(ExchangeServiceBase.OutcomeUnknown(lost, new Tracker()));

        var thrown = new CountingPool();
        var attempts = 0;
        await Assert.ThrowsAnyAsync<Exception>(() => ExoConnectionPool.RunWithRetryCoreAsync<string>(
            thrown.Borrow, thrown.Return, thrown.Discard, _ => { attempts++; throw lost; },
            ExoConnectionPool.IsConnectionError, ExoConnectionPool.IsRetriablePrecheckError, allowRetry: true, PoolFailurePolicy.Return,
            TestContext.Current.CancellationToken));
        Assert.Equal(1, attempts);
        Assert.Equal(1, thrown.Borrows);
        Assert.Equal(1, thrown.Returns + thrown.Discards);

        // As RunAsync hands a failed write back: a result, with what the write's tracker flagged.
        foreach (var sessionFlagged in new[] { true, false })
        {
            var flagged = new CountingPool();
            attempts = 0;
            var result = await ExoConnectionPool.RunWithRetryCoreAsync(
                flagged.Borrow, flagged.Return, flagged.Discard,
                _ => { attempts++; return Task.FromResult(new PooledOutcome<string>("failed", sessionFlagged, RetriablePrecheck: false)); },
                ExoConnectionPool.IsConnectionError, ExoConnectionPool.IsRetriablePrecheckError, allowRetry: true, PoolFailurePolicy.Return,
                TestContext.Current.CancellationToken);
            Assert.Equal("failed", result);
            Assert.Equal(1, attempts);
            Assert.Equal(1, flagged.Borrows);
        }
    }

    // ---- a call that writes nothing is run again on the pre-flight error, whatever else its failure shows ------------

    private const string PreFlight = "You must call Connect-ExchangeOnline before calling any other cmdlet.";

    // The pre-flight error's words on a failure that also shows a failed transport: one exception, or two errors on the
    // stream - a token that could not be fetched, a local file that could not be read, before anything was sent.
    private static string PreFlightBesideAFailedTransport(string how) => how == "thrown"
        ? $"throw [System.Threading.Tasks.TaskCanceledException]::new('{PreFlight}')"
        : $$"""
            function Send-Both {
                [CmdletBinding()] param()
                Write-Error -Message '{{PreFlight}}'
                $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
                    [System.IO.IOException]::new('The process cannot access the file because it is being used by another process.'),
                    'SharingViolation', 'OpenError', $null))
            }
            Send-Both
            """;

    [Theory]
    [InlineData("thrown")]
    [InlineData("written")]
    public async Task ThePreFlightError_BesideAFailedTransport_IsRunAgainForARead_AndNeverForACallThatMayWrite(string how)
    {
        // A read's tracker is the one the base makes for RunPooledReadAsync: it carries the caller's token.
        var read = new Tracker(TestContext.Current.CancellationToken);
        var failure = Base.Failure(PreFlightBesideAFailedTransport(how), read);
        Assert.True(read.IsRead);
        Assert.True(read.HasConnectionError);
        Assert.True(read.HasRetriablePrecheckError);

        // What the base hands the pool for that read: the fault, retriable. The pool runs the read once more.
        var pool = new CountingPool();
        var attempts = 0;
        var result = await ExoConnectionPool.RunWithRetryCoreAsync(
            pool.Borrow, pool.Return, pool.Discard,
            _ => Task.FromResult(++attempts == 1
                ? PooledOutcome<string>.ConnectionFault(System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure), read.HasRetriablePrecheckError)
                : new PooledOutcome<string>("read", false, RetriablePrecheck: false)),
            ExoConnectionPool.IsConnectionError, ExoConnectionPool.IsRetriablePrecheckError, allowRetry: true, PoolFailurePolicy.Return,
            TestContext.Current.CancellationToken);
        Assert.Equal("read", result);
        Assert.Equal(2, attempts);
        Assert.Equal((2, 1, 1), (pool.Borrows, pool.Returns, pool.Discards));

        // Any other tracker - a write's, a query's that may write: the same failure is unknown, and not run again.
        var write = new Tracker();
        var sent = Base.Failure(PreFlightBesideAFailedTransport(how), write);
        Assert.False(write.IsRead);
        Assert.True(write.HasConnectionError);
        Assert.False(write.HasRetriablePrecheckError);
        Assert.False(ExoConnectionPool.IsRetriablePrecheckError(sent));
        Assert.True(ExchangeServiceBase.OutcomeUnknown(sent, write));
    }

    // ---- the app never re-sends a write whose outcome it calls unknown -------------------------------------------------

    /// <summary>A pooled call that opts in to the retry, as the single-write callers do: an earlier command, then the write.</summary>
    private sealed class Pooled(ExchangeWriteHarness h)
        : ExchangeServiceBase(h.Pool, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "")
    {
        public int Attempts { get; private set; }

        public bool WriteUnknown { get; private set; }

        /// <summary>The earlier command is best-effort, on the attempt's tracker; the write is on that tracker, or on one of its own.</summary>
        public Task<ExchangeAdminWeb.Models.PermissionResult> EarlierThenWrite(string earlier, string write, bool ownTracker) => RunAsync((ps, tracker) =>
        {
            Attempts++;
            ps.AddScript(earlier);
            InvokeBestEffort(ps, tracker, out _);

            var sent = ownTracker ? new Tracker() : tracker;
            ps.AddScript(write);
            try
            {
                Invoke(ps, sent);
            }
            catch (Exception ex)
            {
                WriteUnknown = OutcomeUnknown(ex, sent);
                tracker.HasConnectionError |= sent.HasConnectionError;
                tracker.HasRetriablePrecheckError |= sent.HasRetriablePrecheckError;
                throw;
            }
        }, allowRetry: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteThatFailsUndecided_AfterAnEarlierCommandOfItsAttemptMetThePreFlightError_IsUnknown_AndIsNotSentAgain(bool ownTracker)
    {
        using var h = new ExchangeWriteHarness();
        var service = new Pooled(h);

        var result = await service.EarlierThenWrite($"Write-Error -Message '{PreFlight}'", "throw 'The operation could not be completed.'", ownTracker);

        Assert.False(result.Success);
        Assert.True(service.WriteUnknown);
        Assert.Equal(1, service.Attempts);
    }

    [Fact]
    public async Task AnAttemptThatMetThePreFlightErrorAndNothingElse_IsStillRunAgain()
    {
        using var h = new ExchangeWriteHarness();
        var service = new Pooled(h);

        // Both commands meet the pre-flight error: nothing was sent, and the reconnect heals it - the second attempt
        // fails the same way here, and there is no third.
        var result = await service.EarlierThenWrite($"Write-Error -Message '{PreFlight}'", $"throw '{PreFlight}'", ownTracker: false);

        Assert.False(result.Success);
        Assert.False(service.WriteUnknown);
        Assert.Equal(2, service.Attempts);
    }

    // ---- the pre-flight error is read from the failure in hand, never from what an earlier command left on the tracker ----

    [Theory]
    [InlineData("no answer, as the module reports it")]
    [InlineData("an error that names no refusal")]
    public void AnUndecidedFailure_OnATrackerAnEarlierCommandFlaggedForThePreFlightError_IsStillUnknown(string how)
    {
        var tracker = new Tracker { HasRetriablePrecheckError = true, HasConnectionError = true };
        var failure = Base.Failure(how == "no answer, as the module reports it"
            ? Proxy + "Set-Thing"
            : Proxy + "Set-Thing -Record (New-Answer 'The server encountered an internal error.')", tracker);

        Assert.Equal(Reading.Undecided, tracker.Reading);
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
    }

    [Fact]
    public void ThePreFlightError_OfTheCommandInHand_IsKnown_WhereverItsInvokeFoundIt()
    {
        // The second of two errors on the stream: not the failure's message, which is the first.
        const string second = $$"""
            function Send-Both {
                [CmdletBinding()] param()
                Write-Error -Message 'The first error says something else.'
                Write-Error -Message '{{PreFlight}}'
            }
            Send-Both
            """;
        var tracker = new Tracker();
        var failure = Base.Failure(second, tracker);

        Assert.DoesNotContain("Connect-ExchangeOnline", failure.Message, StringComparison.Ordinal);
        Assert.True(tracker.HasRetriablePrecheckError);
        Assert.False(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
        // And with nothing on the tracker at all: the failure itself says so.
        Assert.False(ExchangeServiceBase.OutcomeUnknown(failure, new Tracker()));
    }

    // ---- an id that is only thrown text names nothing, on the stream as in an exception ------------------------------

    [Theory]
    [InlineData("")]
    [InlineData(" -ErrorAction Stop")]
    public void ARemoteThrow_WhoseTextHoldsANotFoundTypesName_IsNoRefusal_OnTheStreamOrThrown(string errorAction)
    {
        // What a remote script's `throw 'text'` comes back as: a remote record whose id is the thrown text itself.
        const string remoteThrow = """
            function Send-Remote {
                [CmdletBinding()] param()
                $text = 'Stopped by the script: ManagementObjectNotFoundException was not handled.'
                $thrown = [System.Management.Automation.ErrorRecord]::new([System.Management.Automation.RemoteException]::new($text), $text, 'NotSpecified', $null)
                $PSCmdlet.WriteError([System.Management.Automation.Runspaces.RemotingErrorRecord]::new(
                    $thrown, [System.Management.Automation.Remoting.OriginInfo]::new('stand-in', [guid]::Empty)))
            }
            Send-Remote
            """;
        var tracker = new Tracker();
        var failure = Base.Failure(remoteThrow + errorAction, tracker);

        Assert.Equal(Reading.Undecided, tracker.Reading);
        Assert.False(ExchangeServiceBase.IsAnsweredError(failure));
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));
    }

    // ---- a refusal for an object counts only when the object is the command's own ------------------------------------

    // A cmdlet that is given a mailbox and a user, and answers as the response named: the text, a category, a reason.
    private const string NamedWrite = Proxy + """
        function Add-Thing {
            [CmdletBinding()] param($Identity, $User, $Text, $Category = 'NotSpecified', $Reason = 'Exception')
            try { Write-ErrorMessage -Record (New-Answer $Text $Category $Reason) } catch { throw $_ }
        }
        """;

    [Theory]
    // About the command's own mailbox or user, or about nothing by name: the cmdlet refused the request.
    [InlineData("The operation couldn't be performed because object 'room1@contoso.test' couldn't be found on 'EX01'.", "ObjectNotFound", "Exception", false)]
    [InlineData("User \"jdoe@contoso.test\" isn't valid for this operation.", "InvalidArgument", "Exception", false)]
    [InlineData("The object couldn't be found.", "NotSpecified", "ManagementObjectNotFoundException", false)]
    [InlineData("Access to 'ROOM1@contoso.test' is denied.", "PermissionDenied", "Exception", false)]
    // About something the command never named - a later step's object, after the command's own change: nothing is decided.
    [InlineData("The operation couldn't be performed because object 'delegate-link' couldn't be found on 'EX01'.", "ObjectNotFound", "Exception", true)]
    [InlineData("The operation couldn't be performed because object 'delegate-link' couldn't be found on 'EX01'.", "NotSpecified", "ManagementObjectNotFoundException", true)]
    [InlineData("The value 'msExchDelegateListLink' isn't valid.", "InvalidArgument", "Exception", true)]
    [InlineData("The entry for 'someone.else@contoso.test' already exists.", "ResourceExists", "Exception", true)]
    // A parameter the far end could not bind never reached the cmdlet's work, whatever it names.
    [InlineData("Cannot bind parameter 'AccessRights'. Cannot convert value \"Reviewerr\".", "NotSpecified", "ParameterBindingException", false)]
    // Typographic quotes are quotes: the name inside them is read as the plain ones' is.
    // ({LS} {RS} {LD} {RD} stand for the left and right single and double typographic quotes: this file is pure ASCII.)
    [InlineData("The operation couldn{RS}t be performed because object {LS}room1@contoso.test{RS} couldn{RS}t be found.", "ObjectNotFound", "Exception", false)]
    [InlineData("The value {LD}msExchDelegateListLink{RD} isn{RS}t valid.", "InvalidArgument", "Exception", true)]
    // The object named otherwise than the command named it - a display name for the address it sent - decides nothing.
    [InlineData("The operation couldn't be performed because object 'Room One' couldn't be found on 'EX01'.", "ObjectNotFound", "Exception", true)]
    public void ARefusalForAnObject_IsARefusalOnlyWhenTheObjectIsOneTheCommandSent(string text, string category, string reason, bool unknown)
    {
        text = text.Replace("{LS}", ((char)0x2018).ToString(), StringComparison.Ordinal).Replace("{RS}", ((char)0x2019).ToString(), StringComparison.Ordinal)
            .Replace("{LD}", ((char)0x201C).ToString(), StringComparison.Ordinal).Replace("{RD}", ((char)0x201D).ToString(), StringComparison.Ordinal);
        var tracker = new Tracker();
        var failure = Base.FailureOf(NamedWrite, ps => ps.AddCommand("Add-Thing")
            .AddParameter("Identity", "room1@contoso.test")
            .AddParameter("User", "jdoe@contoso.test")
            .AddParameter("Text", text)
            .AddParameter("Category", category)
            .AddParameter("Reason", reason), tracker);

        Assert.Equal(unknown ? Reading.Undecided : Reading.Answered, tracker.Reading);
        Assert.Equal(unknown, ExchangeServiceBase.OutcomeUnknown(failure, tracker));
    }

    [Fact]
    public void AnOnPremisesRefusalForAnObject_IsHeldAgainstTheArgumentsOfItsInvokeCommand()
    {
        // The stand-in for Invoke-Command: it hands back a remote record naming whatever the runspace was told to name.
        const string remote = """
            function Invoke-Command {
                [CmdletBinding()] param($Session, $ScriptBlock, [object[]] $ArgumentList)
                $refused = [System.Management.Automation.ErrorRecord]::new(
                    [System.Management.Automation.RemoteException]::new("The operation couldn't be performed because object '$global:Named' couldn't be found on 'EX01'."),
                    'ManagementObjectNotFoundException', 'ObjectNotFound', $null)
                $PSCmdlet.WriteError([System.Management.Automation.Runspaces.RemotingErrorRecord]::new(
                    $refused, [System.Management.Automation.Remoting.OriginInfo]::new('stand-in', [guid]::Empty)))
            }
            """;
        static Tracker Run(string named)
        {
            var tracker = new Tracker();
            Base.FailureOf($"{remote}\n$global:Named = '{named}'", ps => ps.AddCommand("Invoke-Command")
                .AddParameter("ScriptBlock", ScriptBlock.Create("param($i, $u) Add-MailboxPermission -Identity $i -User $u"))
                .AddParameter("ArgumentList", new object[] { "room1@contoso.test", "jdoe@contoso.test" }), tracker);
            return tracker;
        }

        Assert.Equal(Reading.Answered, Run("jdoe@contoso.test").Reading);
        Assert.Equal(Reading.Undecided, Run("delegate-link").Reading);
    }

    [Fact]
    public void WhatACommandSent_IsReadInsideTheListsAndTablesOfItsArguments_AndNeverOutOfASecret()
    {
        // As above: a remote record naming whatever the runspace was told to name.
        const string remote = """
            function Invoke-Command {
                [CmdletBinding()] param($Session, $ScriptBlock, [object[]] $ArgumentList)
                $refused = [System.Management.Automation.ErrorRecord]::new(
                    [System.Management.Automation.RemoteException]::new("The operation couldn't be performed because object '$global:Named' couldn't be found on 'EX01'."),
                    'ManagementObjectNotFoundException', 'ObjectNotFound', $null)
                $PSCmdlet.WriteError([System.Management.Automation.Runspaces.RemotingErrorRecord]::new(
                    $refused, [System.Management.Automation.Remoting.OriginInfo]::new('stand-in', [guid]::Empty)))
            }
            """;
        static Tracker Run(string named)
        {
            var secret = new System.Security.SecureString();
            foreach (var letter in "hunter2")
                secret.AppendChar(letter);
            var tracker = new Tracker();
            Base.FailureOf($"{remote}\n$global:Named = '{named}'", ps => ps.AddCommand("Invoke-Command")
                .AddParameter("ScriptBlock", ScriptBlock.Create("param($a) $a"))
                .AddParameter("ArgumentList", new object[]
                {
                    new object[] { "room1@contoso.test", new[] { "nested.list@contoso.test" } },
                    new System.Collections.Hashtable { ["Trustee"] = "jdoe@contoso.test", ["More"] = new System.Collections.Hashtable { ["Deep"] = "deep.value@contoso.test" } },
                    new PSCredential("svc-account", secret),
                }), tracker);
            return tracker;
        }

        // In a list inside the list, as a table's value and its key, and in a table inside a table.
        Assert.Equal(Reading.Answered, Run("nested.list@contoso.test").Reading);
        Assert.Equal(Reading.Answered, Run("jdoe@contoso.test").Reading);
        Assert.Equal(Reading.Answered, Run("Trustee").Reading);
        Assert.Equal(Reading.Answered, Run("deep.value@contoso.test").Reading);
        // A credential is skipped whole: neither its account nor its type's name is a value the command sent.
        Assert.Equal(Reading.Undecided, Run("svc-account").Reading);
        Assert.Equal(Reading.Undecided, Run("System.Management.Automation.PSCredential").Reading);
        Assert.DoesNotContain(Run("svc-account").Sent, value => value.Contains("hunter2", StringComparison.Ordinal) || value.Contains("svc-account", StringComparison.Ordinal));
    }

    // ---- the language-mode refusal is read by its id, which is PowerShell's own ---------------------------------------

    [Fact]
    public void ANoLanguageRunspace_RefusesScriptText_UnderTheIdTheRuleReads_AndItsWordsAloneAreNotRead()
    {
        // Probed on this SDK, in process: a runspace in no-language mode, handed script text.
        var state = InitialSessionState.CreateDefault2();
        state.LanguageMode = PSLanguageMode.NoLanguage;
        using var runspace = RunspaceFactory.CreateRunspace(state);
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;
        ps.AddScript("Get-Date | Out-Null");

        var refused = Assert.ThrowsAny<Exception>(() => ps.Invoke());

        var record = Assert.IsAssignableFrom<IContainsErrorRecord>(refused).ErrorRecord;
        Assert.Equal(ExchangeServiceBase.LanguageModeRefusalId, record.FullyQualifiedErrorId);
        Assert.True(ExchangeServiceBase.IsAnsweredError(refused));
        Assert.False(ExchangeServiceBase.OutcomeUnknown(refused, new Tracker()));

        // The same words with no such id are an error like any other: nothing says the script was not run.
        var words = new RemoteException(refused.Message);
        Assert.False(ExchangeServiceBase.IsAnsweredError(words));
        Assert.True(ExchangeServiceBase.OutcomeUnknown(words, new Tracker()));
    }
}
