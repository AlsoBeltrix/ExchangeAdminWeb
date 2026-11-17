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
            "a connection that failed" => new InvalidOperationException("outer", new System.ServiceModel.CommunicationException("The socket was aborted.")),
            _ => Stopped(new InvalidOperationException("The connection was closed."), ErrorCategory.ConnectionError),
        };

        Assert.Equal(DirectoryFailureKind.DidNotAnswer, DirectoryFailure.Read(error));
    }

    // ------------------------------------------------------------------ the server answered, or nothing shows it did not

    [Theory]
    [InlineData("no such object")]
    [InlineData("access denied")]
    [InlineData("a fault the server sent back")]
    [InlineData("the module's general exception")]
    [InlineData("a plain error")]
    [InlineData("a resource said to be unavailable, and nothing else")]
    [InlineData("this app's own refusal of an answer")]
    [InlineData("the words of an outage, in an error that is not one by its type")]
    public void AnAnswer_OrAFailureThatShowsNothing_IsNotEvidenceThatTheServerIsDown(string shape)
    {
        Exception error = shape switch
        {
            "no such object" => Stopped(new InvalidOperationException("Cannot find an object with identity: 'S-1-5-21-1-2-3-1105'."), ErrorCategory.ObjectNotFound),
            "access denied" => Stopped(new UnauthorizedAccessException("Insufficient access rights to perform the operation."), ErrorCategory.PermissionDenied),
            "a fault the server sent back" => new System.ServiceModel.FaultException("The server returned a fault."),
            "the module's general exception" => new ADException("A referral was returned from the server."),
            "a plain error" => new InvalidOperationException("A local error has occurred."),
            "a resource said to be unavailable, and nothing else" =>
                Stopped(new InvalidOperationException("The resource is unavailable."), ErrorCategory.ResourceUnavailable),
            "this app's own refusal of an answer" => new DirectoryUnavailableException("The account lookup returned 0 objects; exactly one was expected."),
            _ => new InvalidOperationException(
                "Unable to contact the server. This may be because this server does not exist, it is currently down, or it does not have the Active Directory Web Services running."),
        };

        Assert.Equal(DirectoryFailureKind.Answered, DirectoryFailure.Read(error));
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

    [Fact]
    public void EveryDirectorySession_OpensWithTheModule_AndWithoutItsDrive()
    {
        // Cleared first: the variable is the process's, and another test may already have built a session's state.
        Environment.SetEnvironmentVariable(PowerShellDirectoryCommands.DefaultDriveSwitch, null);

        // Building the state opens nothing: the module is loaded only when a runspace is opened with it.
        InitialSessionState state = PowerShellDirectoryCommands.SessionState();

        Assert.Equal("0", Environment.GetEnvironmentVariable(PowerShellDirectoryCommands.DefaultDriveSwitch));
        Assert.Equal("ADPS_LoadDefaultDrive", PowerShellDirectoryCommands.DefaultDriveSwitch);
        Assert.Contains(state.Modules, module => module.Name == "ActiveDirectory");
    }

    // A command stopped on its error, as -ErrorAction Stop surfaces it: the command's own exception sits in the
    // thrown exception's error record, with its category, and not in its inner exception.
    private static RuntimeException Stopped(Exception raised, ErrorCategory category) =>
        new("The running command stopped because the preference variable \"ErrorActionPreference\" is set to Stop.", null,
            new ErrorRecord(raised, "Stopped", category, null));
}
