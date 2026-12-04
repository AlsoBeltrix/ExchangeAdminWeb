using System.Management.Automation;
using System.Management.Automation.Runspaces;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Services;
using Microsoft.ActiveDirectory.Management;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A failed directory command is read by its structure: whether its server did not answer, answered, or was never
/// reached because the session itself could not be used. No runspace is opened and no directory is reached.
/// </summary>
public class DirectoryFailureTests
{
    // ------------------------------------------------------------------ the server did not answer

    [Theory]
    [InlineData("the module's server-down exception")]
    [InlineData("the same, inside the exception a failed command throws")]
    [InlineData("the same, in the error record of a command stopped on its error")]
    [InlineData("the same, under this app's own envelope")]
    [InlineData("a request that timed out")]
    [InlineData("an endpoint that could not be reached")]
    [InlineData("a connection that failed")]
    [InlineData("a connection that was refused")]
    [InlineData("an error record of the connection category")]
    public void PositiveEvidenceThatTheServerWasNotReached_IsDidNotAnswer(string shape)
    {
        Exception error = shape switch
        {
            "the module's server-down exception" => new ADServerDownException(),
            "the same, inside the exception a failed command throws" =>
                new CmdletInvocationException("The command failed.", new ADServerDownException()),
            "the same, in the error record of a command stopped on its error" =>
                Stopped(new ADServerDownException(), ErrorCategory.ResourceUnavailable),
            "the same, under this app's own envelope" =>
                new DirectoryUnavailableException("The account lookup failed.", new CmdletInvocationException("x", new ADServerDownException())),
            "a request that timed out" => new InvalidOperationException("outer", new TimeoutException("The request timed out.")),
            "an endpoint that could not be reached" => new System.ServiceModel.EndpointNotFoundException("No endpoint was listening."),
            "a connection that failed" => new InvalidOperationException("outer", new System.ServiceModel.CommunicationException(
                "The socket connection was aborted.", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset))),
            "a connection that was refused" => new System.ServiceModel.CommunicationException(
                "Could not connect.", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)),
            _ => Stopped(new InvalidOperationException("The connection was closed."), ErrorCategory.ConnectionError),
        };

        Assert.Equal(DirectoryFailureKind.DidNotAnswer, DirectoryFailure.Read(error));
    }

    // ------------------------------------------------------------------ the server answered

    [Theory]
    [InlineData("no such object, by its category")]
    [InlineData("no such object, by the module's own type")]
    [InlineData("access denied")]
    [InlineData("a fault the server sent back")]
    [InlineData("this app's own refusal of what a command returned")]
    public void AnAnswerThatIsAFailure_IsAnAnswer(string shape)
    {
        Assert.Equal(DirectoryFailureKind.Answered, DirectoryFailure.Read(Answer(shape)));
    }

    // ------------------------------------------------------------------ a failure that carries both marks

    [Theory]
    [InlineData("no such object, by its category", "a request that timed out")]
    [InlineData("no such object, by its category", "the module's server-down exception")]
    [InlineData("no such object, by its category", "a connection that failed")]
    [InlineData("no such object, by its category", "an error record of the connection category")]
    [InlineData("no such object, by the module's own type", "a request that timed out")]
    [InlineData("no such object, by the module's own type", "the module's server-down exception")]
    [InlineData("access denied", "a connection that failed")]
    [InlineData("a fault the server sent back", "a request that timed out")]
    public void AFailureThatCarriesAnAnswer_IsAnAnswer_WhateverElseItCarries_AndWhicheverIsOutermost(string answer, string noAnswer)
    {
        // Alone, each half is read as what it is: the mix is not decided by one of them being unreadable.
        Assert.Equal(DirectoryFailureKind.Answered, DirectoryFailure.Read(Answer(answer)));
        Assert.Equal(DirectoryFailureKind.DidNotAnswer, DirectoryFailure.Read(NoAnswer(noAnswer)));

        // The answer inside the failure that shows no answer, and the other way round.
        var answerInside = new CmdletInvocationException("The command failed.", NoAnswer(noAnswer, inner: Answer(answer)));
        var answerOutside = new CmdletInvocationException("The command failed.", Answer(answer, inner: NoAnswer(noAnswer)));

        Assert.Equal(DirectoryFailureKind.Answered, DirectoryFailure.Read(answerInside));
        Assert.Equal(DirectoryFailureKind.Answered, DirectoryFailure.Read(answerOutside));
    }

    [Theory]
    [InlineData("no such object, by the module's own type", true)]
    [InlineData("no such object, by the module's own type", false)]
    [InlineData("no such object, by its category", true)]
    [InlineData("no such object, by its category", false)]
    [InlineData("access denied", true)]
    [InlineData("access denied", false)]
    public void AnAnswerInAnyChildOfAnAggregate_IsAnAnswer_WhateverItsSiblingSays_AndInEitherOrder(string answer, bool answerFirst)
    {
        var reset = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset);
        Exception[] children = answerFirst ? [Answer(answer), reset] : [reset, Answer(answer)];

        var error = new CmdletInvocationException("The command failed.", new AggregateException(children));

        // The reset alone is evidence that the server did not answer; beside an answer it is not.
        Assert.Equal(DirectoryFailureKind.DidNotAnswer,
            DirectoryFailure.Read(new CmdletInvocationException("The command failed.", new AggregateException(reset))));
        Assert.Equal(DirectoryFailureKind.Answered, DirectoryFailure.Read(error));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReceivedReplyInOneChildOfAnAggregate_BesideALostConnection_IsUnrecognised_InEitherOrder(bool replyFirst)
    {
        var reply = Stopped(
            new System.ServiceModel.ProtocolException("The content type of the response message does not match the binding."),
            ErrorCategory.NotSpecified);
        var reset = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset);
        Exception[] children = replyFirst ? [reply, reset] : [reset, reply];

        var error = new CmdletInvocationException("The command failed.", new AggregateException(children));

        // Each branch is judged by itself: the reset alone did not answer, the reply alone is unrecognised, and the
        // whole is no evidence that the server did not answer.
        Assert.Equal(DirectoryFailureKind.Unrecognised, DirectoryFailure.Read(reply));
        Assert.Equal(DirectoryFailureKind.Unrecognised, DirectoryFailure.Read(error));

        // A plain chain of wrappers round one transport failure is one branch, and did not answer.
        Assert.Equal(DirectoryFailureKind.DidNotAnswer, DirectoryFailure.Read(
            new DirectoryUnavailableException("The account lookup failed.", new CmdletInvocationException("x", new AggregateException(reset)))));
    }

    // ------------------------------------------------------------------ nothing this reading recognises

    [Theory]
    [InlineData("the module's general exception")]
    [InlineData("a plain error")]
    [InlineData("a resource said to be unavailable, and nothing else")]
    [InlineData("an error that reached the read as words alone")]
    [InlineData("the words of an outage, in an error that is not one by its type")]
    [InlineData("a protocol error raised over a reply that was received")]
    [InlineData("a communication failure of no named kind")]
    [InlineData("a server too busy to take the request")]
    [InlineData("a socket error of this host's own")]
    public void AFailureThatShowsNothingEitherWay_IsUnrecognised_AndIsNotEvidenceThatTheServerIsDown(string shape)
    {
        Exception error = shape switch
        {
            "a protocol error raised over a reply that was received" => Stopped(
                new System.ServiceModel.ProtocolException("The content type of the response message does not match the binding."),
                ErrorCategory.NotSpecified),
            "a communication failure of no named kind" => new InvalidOperationException(
                "outer", new System.ServiceModel.CommunicationException("The maximum message size quota for incoming messages has been exceeded.")),
            "a server too busy to take the request" => new System.ServiceModel.ServerTooBusyException("The server is too busy."),
            "a socket error of this host's own" => new System.ServiceModel.CommunicationException(
                "outer", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.NoBufferSpaceAvailable)),
            "the module's general exception" => new ADException("A referral was returned from the server."),
            "a plain error" => new InvalidOperationException("A local error has occurred."),
            "a resource said to be unavailable, and nothing else" =>
                Stopped(new InvalidOperationException("The resource is unavailable."), ErrorCategory.ResourceUnavailable),
            "an error that reached the read as words alone" =>
                new DirectoryUnavailableException("The account lookup failed: boom", new InvalidOperationException("boom")),
            _ => new InvalidOperationException(
                "Unable to contact the server. This may be because this server does not exist, it is currently down, or it does not have the Active Directory Web Services running."),
        };

        Assert.Equal(DirectoryFailureKind.Unrecognised, DirectoryFailure.Read(error));
    }

    // ------------------------------------------------------------------ the session

    [Theory]
    [InlineData("a session that could not be opened")]
    [InlineData("a command the session does not have")]
    [InlineData("the same, in the error record of a command stopped on its error")]
    public void ASessionThatCannotBeUsed_IsNeitherAnAnswerNorAServerThatIsDown(string shape)
    {
        Exception error = shape switch
        {
            "a session that could not be opened" => new DirectorySessionException(new InvalidOperationException("The runspace could not be opened.")),
            "a command the session does not have" => new CommandNotFoundException("The term 'Get-ADUser' is not recognized."),
            _ => Stopped(new CommandNotFoundException("The term 'Get-ADUser' is not recognized."), ErrorCategory.ObjectNotFound),
        };

        Assert.Equal(DirectoryFailureKind.SessionUnavailable, DirectoryFailure.Read(error));
    }

    [Fact]
    public void ASessionThatCouldNotBeOpened_SaysWhatItsCauseSaid()
    {
        var cause = new InvalidOperationException("The runspace could not be opened.");

        var error = new DirectorySessionException(cause);

        Assert.Equal(cause.Message, error.Message);
        Assert.Same(cause, error.InnerException);
    }

    // ------------------------------------------------------------------ the kind, for a log line

    [Theory]
    [InlineData("server down, thrown by a failed command", "ADServerDownException")]
    [InlineData("server down, stopped on its error", "ADServerDownException, ResourceUnavailable")]
    [InlineData("no such object", "InvalidOperationException, ObjectNotFound")]
    [InlineData("this app's own refusal of an answer", "an answer the read does not accept")]
    [InlineData("a plain error", "InvalidOperationException")]
    public void TheKindOfAFailure_IsItsTypeAndCategory_AndNeverItsWords(string shape, string expected)
    {
        const string words = "Cannot find an object with identity: 'S-1-5-21-1-2-3-1105' under: 'DC=contoso,DC=test'.";
        Exception error = shape switch
        {
            "server down, thrown by a failed command" => new CmdletInvocationException(words, new ADServerDownException(words)),
            "server down, stopped on its error" => Stopped(new ADServerDownException(words), ErrorCategory.ResourceUnavailable),
            "no such object" => Stopped(new InvalidOperationException(words), ErrorCategory.ObjectNotFound),
            "this app's own refusal of an answer" => new DirectoryUnavailableException(words),
            _ => new InvalidOperationException(words),
        };

        var kind = DirectoryFailure.Shape(error);

        Assert.Equal(expected, kind);
        Assert.DoesNotContain("S-1-5-21", kind, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the session's own part

    [Fact]
    public void ARunspaceThatCannotBeOpened_IsThrownAsTheSessionFailing_WithTheCausesWords()
    {
        var cause = new InvalidOperationException("The ActiveDirectory module could not be loaded.");
        using var session = new PowerShellDirectoryCommands(() => throw cause);

        var error = Assert.Throws<DirectorySessionException>(
            () => session.Invoke("Get-ADRootDSE", new Dictionary<string, object?>(), TestContext.Current.CancellationToken));

        Assert.Equal(cause.Message, error.Message);
        Assert.Same(cause, error.InnerException);
        Assert.Equal(DirectoryFailureKind.SessionUnavailable, DirectoryFailure.Read(error));
    }

    // A failure the command reports on its error stream, beside a row, reaches the caller with its record, so the same
    // reading tells a server that did not answer from one that answered. A local stand-in function; no directory.
    [Theory]
    [InlineData("timeout", "DidNotAnswer")]
    [InlineData("denied", "Answered")]
    public void AFailureReportedOnTheErrorStream_IsHandedBackWithItsRecord_AndReadsAsItsKind(string failure, string expected)
    {
        var kind = Enum.Parse<DirectoryFailureKind>(expected);
        Runspace StandIn()
        {
            var state = InitialSessionState.CreateDefault();
            state.Variables.Add(new SessionStateVariableEntry("PSModuleAutoloadingPreference", "None", "nothing is loaded by a command's name"));
            state.Commands.Add(new SessionStateFunctionEntry("Get-ADRootDSE", $$"""
                [CmdletBinding()] param()
                $failure = if ('{{failure}}' -eq 'timeout') {
                    [System.Management.Automation.ErrorRecord]::new([System.TimeoutException]::new('The operation has timed out.'), 'Timeout', 'OperationTimeout', $null)
                } else {
                    [System.Management.Automation.ErrorRecord]::new([System.UnauthorizedAccessException]::new('Insufficient access rights.'), 'Denied', 'PermissionDenied', $null)
                }
                $PSCmdlet.WriteError($failure)
                [pscustomobject]@{ configurationNamingContext = 'CN=Configuration,DC=example,DC=test' }
                """));
            var runspace = RunspaceFactory.CreateRunspace(state);
            runspace.Open();
            return runspace;
        }

        using var session = new PowerShellDirectoryCommands(StandIn);

        var outcome = session.Invoke("Get-ADRootDSE", new Dictionary<string, object?>(), TestContext.Current.CancellationToken);

        Assert.Single(outcome.Rows);
        Assert.NotNull(outcome.Error);
        Assert.NotNull(outcome.Cause);
        Assert.Equal(kind, DirectoryFailure.Read(new DirectoryUnavailableException("The read failed.", outcome.Cause!)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1")]
    [InlineData("")]
    public void EveryDirectorySession_OpensWithTheModule_AndWithoutItsDrive_WhateverTheProcessStartedWith(string? startedWith)
    {
        // The variable is the process's: it may be unset, or set by whatever started the process to load the drive.
        // It is read here by the name the module documents, so a name the module does not read fails this.
        Environment.SetEnvironmentVariable("ADPS_LoadDefaultDrive", startedWith);

        // Building the state opens nothing: the module is loaded only when a runspace is opened with it.
        InitialSessionState state = PowerShellDirectoryCommands.SessionState();

        Assert.Equal("0", Environment.GetEnvironmentVariable("ADPS_LoadDefaultDrive"));
        Assert.Contains(state.Modules, module => module.Name == "ActiveDirectory");
    }

    // A failure that is a server's answer, alone or carrying another failure inside it.
    private static Exception Answer(string shape, Exception? inner = null) => shape switch
    {
        "no such object, by its category" =>
            Stopped(new InvalidOperationException("Cannot find an object with identity: 'S-1-5-21-1-2-3-1105'."), ErrorCategory.ObjectNotFound, inner),
        "no such object, by the module's own type" =>
            new ADIdentityNotFoundException("Cannot find an object with identity: 'S-1-5-21-1-2-3-1105'.", inner),
        "access denied" =>
            Stopped(new UnauthorizedAccessException("Insufficient access rights to perform the operation."), ErrorCategory.PermissionDenied, inner),
        "a fault the server sent back" =>
            Stopped(new System.ServiceModel.FaultException("The server returned a fault."), ErrorCategory.NotSpecified, inner),
        _ => new DirectoryUnavailableException("The account lookup returned 0 objects; exactly one was expected."),
    };

    // A failure that shows the server was not reached, alone or carrying another failure inside it.
    private static Exception NoAnswer(string shape, Exception? inner = null) => shape switch
    {
        "a request that timed out" => new TimeoutException("The request timed out.", inner),
        "the module's server-down exception" => Stopped(new ADServerDownException(), ErrorCategory.ResourceUnavailable, inner),
        "a connection that failed" => Stopped(
            new System.ServiceModel.CommunicationException(
                "The socket connection was aborted.", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset)),
            ErrorCategory.NotSpecified, inner),
        _ => Stopped(new InvalidOperationException("The connection was closed."), ErrorCategory.ConnectionError, inner),
    };

    // A command stopped on its error, as -ErrorAction Stop surfaces it: the command's own exception sits in the
    // thrown exception's error record, with its category, and not in its inner exception.
    private static RuntimeException Stopped(Exception raised, ErrorCategory category, Exception? inner = null) =>
        new("The running command stopped because the preference variable \"ErrorActionPreference\" is set to Stop.", inner,
            new ErrorRecord(raised, "Stopped", category, null));
}
