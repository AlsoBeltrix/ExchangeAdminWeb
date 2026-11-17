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
/// exception types in the whole failure, and what an answered error's record carries - never from its words. A timeout
/// or a dropped request says nothing of a connection or a session and is a lost answer; a refusal that speaks of one is
/// a refusal still; and a failure that shows neither is unknown, never "refused".
/// </summary>
/// <remarks>
/// The failures that go through the base's own invoke are made by a real in-process runspace, so they are PowerShell's
/// own, in the shapes the Exchange Online module gives them in REST mode: an error Exchange answered with is a record
/// the module's proxy writes - a plain exception under an id of the response's server and request - and rethrows; a
/// request that got no answer is a bare error it writes and rethrows, with neither. No Exchange.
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
    // an error Exchange answered with, a bare error when no answer came - and the cmdlet's catch rethrows it.
    private const string Proxy = $$"""
        function Write-ErrorMessage {
            [CmdletBinding()] param($Record)
            if ($Record) { $PSCmdlet.WriteError($Record) } else { Write-Error -Message '{{NoAnswer}}' }
        }
        function Set-Thing {
            [CmdletBinding()] param($Record)
            try { Write-ErrorMessage -Record $Record } catch { throw $_ }
        }
        function New-Answer($Text) {
            [System.Management.Automation.ErrorRecord]::new([Exception]::new("|Microsoft.Exchange.Data.Storage.ConnectionFailedTransientException|$Text"),
                '{{ResponseIds}}', 'NotSpecified', $null)
        }

        """;

    private const string AnsweredRefusal = Proxy + $"Set-Thing -Record (New-Answer '{RefusalNamingAConnection}')";

    private static ErrorRecord Record(Exception exception, string id = "StandIn") => new(exception, id, ErrorCategory.NotSpecified, null);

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
    [InlineData(nameof(DriveNotFoundException))]
    [InlineData(nameof(PathTooLongException))]
    public void AFileThatCouldNotBeFoundOrLoaded_IsNoTransportFailure_ThoughItIsAnIOException(string type)
    {
        IOException file = type switch
        {
            nameof(FileNotFoundException) => new FileNotFoundException("Could not load file or assembly 'Microsoft.Exchange.Management.RestApiClient'."),
            nameof(FileLoadException) => new FileLoadException("Could not load file or assembly 'Microsoft.Identity.Client'."),
            nameof(DirectoryNotFoundException) => new DirectoryNotFoundException("Could not find a part of the path."),
            nameof(DriveNotFoundException) => new DriveNotFoundException("Could not find the drive."),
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

    private static Exception Answered(string shape) => shape switch
    {
        // What came back from the far end of a remoting session.
        "a remote exception" => new RemoteException(RefusalNamingAConnection),
        "a remoting error record" => new RuntimeException(RefusalNamingAConnection, null,
            new RemotingErrorRecord(Record(new InvalidOperationException(RefusalNamingAConnection)), new OriginInfo("onprem01", Guid.Empty))),
        // Exchange's own ids on the record: the Exchange Online module's, and remoting's with its failure category.
        "the response's ids" => new RuntimeException(RefusalNamingAConnection, null, Record(new Exception(RefusalNamingAConnection), ResponseIds)),
        "a failure category" => new RuntimeException(RefusalNamingAConnection, null, Record(new Exception(RefusalNamingAConnection),
            "[Server=EX01,RequestId=00000000-0000-0000-0000-000000000000,TimeStamp=10/22/2026 12:00:00 PM] [FailureCategory=Cmdlet-RecipientTaskException] 2B5E15D7,Microsoft.Exchange.Management.RecipientTasks.SetMailbox")),
        // The exception the module builds from an error response holds the server's own.
        "the server's exception" => WithTheServersException(new Exception(RefusalNamingAConnection)),
        // PowerShell's own refusal, before anything is sent.
        "a parameter not bound" => new ParameterBindingException("A parameter cannot be found that matches parameter name 'Session'."),
        "a command not found" => new CommandNotFoundException("The term 'Set-Thing' is not recognized as a name of a cmdlet: the session does not have it."),
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
    };

    private static Exception WithTheServersException(Exception built)
    {
        built.Data[ExchangeServiceBase.ServerExceptionDataKey] = "the server's own exception";
        return built;
    }

    [Theory]
    [InlineData("a remote exception")]
    [InlineData("a remoting error record")]
    [InlineData("the response's ids")]
    [InlineData("a failure category")]
    [InlineData("the server's exception")]
    [InlineData("a parameter not bound")]
    [InlineData("a command not found")]
    public void AnAnsweredError_IsARefusal_ByItsStructure_ThoughItsWordsNameAConnectionOrASession(string shape)
    {
        var answered = Answered(shape);
        Exception[] carried = [answered, new InvalidOperationException(answered.Message, answered)];

        Assert.All(carried, failure =>
        {
            Assert.True(ExoConnectionPool.IsConnectionError(failure)); // the premise: by its words it would be a dead session
            Assert.True(ExchangeServiceBase.IsAnsweredError(failure));
            Assert.False(ExchangeServiceBase.OutcomeUnknown(failure, new Tracker()));
        });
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

    [Fact]
    public void AFailureThatShowsNoAnswer_IsNotAnAnsweredError()
    {
        Assert.False(ExchangeServiceBase.IsAnsweredError(null));
        Assert.False(ExchangeServiceBase.IsAnsweredError(new InvalidOperationException(RefusalNamingAConnection)));
        Assert.False(ExchangeServiceBase.IsAnsweredError(new RuntimeException(NoAnswer, null, Record(new Exception(NoAnswer), "Microsoft.PowerShell.Commands.WriteErrorException,Write-ErrorMessage"))));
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
                $PSCmdlet.WriteError((New-Answer '{{RefusalNamingAConnection}}'))
                $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
                    [System.Management.Automation.Remoting.PSRemotingTransportException]::new('Processing data from remote server stand-in failed.'),
                    'JobFailure', 'OpenError', $null))
            }
            Send-Both
            """, tracker);

        Assert.Equal(Reading.AnswerLost, tracker.Reading);
        Assert.True(ExchangeServiceBase.OutcomeUnknown(failure, tracker));

        // In one exception: an answered error that wraps a timeout.
        var both = new InvalidOperationException(RefusalNamingAConnection, new RemoteException(RefusalNamingAConnection, new TimeoutException("The operation has timed out.")));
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
                $PSCmdlet.WriteError((New-Answer '{{RefusalNamingAConnection}}'))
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
}
