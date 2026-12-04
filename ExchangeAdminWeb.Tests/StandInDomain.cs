using System.Collections;
using System.Management.Automation;
using System.Security.Principal;
using ExchangeAdminWeb.Authorization;
using Microsoft.ActiveDirectory.Management;
using Microsoft.Extensions.Logging;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A forest of one or two domains, their domain controllers and the Windows locator in front of them, for the
/// membership read behind the session re-check. Each controller answers, answers with a failure, does not answer,
/// hangs, or is slow and answers when a test lets it, on its own; and the locator hands out the controller it
/// remembers for a domain until it is told to discover again - so a controller that is down but still remembered is asked first, as it is on a real host. No
/// runspace is opened and no directory is reached.
/// </summary>
/// <remarks>
/// <para>
/// The account's domain is <see cref="Dns"/>. With <see cref="AddToHostDomain"/> the host's own domain becomes a
/// second one, <see cref="HostDns"/>, so the controller asked for the route is of another domain than the one asked
/// for the account. Without it the one domain is both.
/// </para>
/// <para>
/// A command that names a controller's host as <c>-Server</c> is answered by that controller. One that names a
/// domain, or no server at all, is answered by the controller Windows picks - here the remembered one - which is how
/// the read was made before it located a controller first. Every session records its calls here, in order, with the
/// session they ran in.
/// </para>
/// <para>
/// A controller that is <see cref="Controller.Down"/> fails as the ActiveDirectory module does for a server it
/// cannot contact, with <c>ADServerDownException</c>; one with <see cref="Controller.AnswersWith"/> fails with a
/// plain error, which shows nothing about whether it can be reached.
/// </para>
/// </remarks>
internal sealed class StandInDomain
{
    public const string NetBios = "CONTOSO";
    public const string Dns = "contoso.test";
    public const string HostDns = "corp.test";
    public const string ConfigurationNc = "CN=Configuration,DC=contoso,DC=test";

    public const string Unreachable =
        "Unable to contact the server. This may be because this server does not exist, it is currently down, "
        + "or it does not have the Active Directory Web Services running.";

    public const string NoneFound = "Unable to find a default server with Active Directory Web Services running.";

    private readonly object _sync = new();
    private readonly List<Controller> _controllers = [];
    private readonly List<Call> _calls = [];
    private readonly List<Session> _sessions = [];
    private readonly Dictionary<string, string?> _remembered = new(StringComparer.OrdinalIgnoreCase);
    private readonly ManualResetEventSlim _released = new();
    private int _hanging;

    public sealed record Call(int Session, string Command, IReadOnlyDictionary<string, object?> Parameters, CancellationToken Token)
    {
        public string? Server => Parameters.GetValueOrDefault("Server") as string;

        public string? DomainName => Parameters.GetValueOrDefault("DomainName") as string;

        public bool Forced => Parameters.GetValueOrDefault("ForceDiscover") is true;
    }

    public sealed record Account(string Dn, bool Enabled, string[] Groups);

    public sealed class Controller(string host, string domain)
    {
        public string Host { get; } = host;

        /// <summary>The DNS name of the domain this is a controller of.</summary>
        public string Domain { get; } = domain;

        /// <summary>When set, the controller cannot be contacted: every command asked of it fails as the module's "server down".</summary>
        public bool Down { get; set; }

        /// <summary>When set, the controller answers every command asked of it with this error: an answer, not an outage.</summary>
        public string? AnswersWith { get; set; }

        /// <summary>
        /// When set, the command named answers as it would and also reports this failure on its error stream - the
        /// outcome the PowerShell runner hands back for it, its rows beside the error and the error record's failure.
        /// </summary>
        public (string Command, Exception Failure, System.Management.Automation.ErrorCategory Category)? ReportsOnTheStream { get; set; }

        /// <summary>Whether a fresh discovery finds this controller. One that is down does not answer it.</summary>
        public bool AnswersLocator { get; set; } = true;

        /// <summary>When set, a command asked of this controller does not return until its session is stopped.</summary>
        public bool Hangs { get; set; }

        /// <summary>
        /// With <see cref="Hangs"/>: the command does not return even when its session is stopped - only when the
        /// stand-in is released (<see cref="StandInDomain.Release"/>).
        /// </summary>
        public bool NeverReturns { get; set; }

        /// <summary>
        /// When set, the controller is slow, not silent: a command asked of it waits - whatever its session is told -
        /// until <see cref="LetGo"/>, and is then answered as the controller answers anything else.
        /// </summary>
        public bool Slow { get; set; }

        /// <summary>Lets every command a slow controller is holding, and every later one, be answered.</summary>
        public void LetGo() => Gate.Set();

        internal ManualResetEventSlim Gate { get; } = new();

        /// <summary>The accounts as this controller holds them: two controllers can disagree.</summary>
        public Dictionary<string, Account> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The controller the locator remembers for the account's domain. A forced discovery replaces it.</summary>
    public string? Cached
    {
        get => Remembered(Dns);
        set => Remember(Dns, value);
    }

    /// <summary>The controller the locator remembers for the host's own domain, where that is a second domain.</summary>
    public string? HostCached
    {
        get => Remembered(HostDns);
        set => Remember(HostDns, value);
    }

    /// <summary>When set, a discovery fails with it: the locator itself can name no controller.</summary>
    public string? LocatorFailure { get; set; }

    /// <summary>How many more discoveries <see cref="LocatorFailure"/> fails; null: every one.</summary>
    public int? FailingDiscoveries { get; set; }

    /// <summary>How many more discoveries do not return until their session is stopped: the locator itself hangs.</summary>
    public int HangingDiscoveries { get; set; }

    /// <summary>Whether a discovery's answer says which domain its controller is of. The module's does.</summary>
    public bool LocatorNamesItsDomain { get; set; } = true;

    /// <summary>
    /// A scripted locator: given a discovery, the host it names and remembers; null for the locator's own answer.
    /// </summary>
    public Func<Call, string?>? Discovers { get; set; }

    /// <summary>When set, no session can be made: <see cref="OpenSession"/> throws it.</summary>
    public Exception? SessionFailure { get; set; }

    /// <summary>When set, the session has no directory command: each one fails as a command that is not found.</summary>
    public bool ModuleMissing { get; set; }

    /// <summary>Run when a command arrives, before anything is answered, with the call as it was made.</summary>
    public Action<Call>? OnCommand { get; set; }

    /// <summary>Run after a command has been answered and before its answer is returned, with the command's name.</summary>
    public Action<string>? AfterCommand { get; set; }

    /// <summary>What a command that was hanging ends with once it returns; null: the cancellation itself.</summary>
    public Exception? StoppedCommandThrows { get; set; }

    /// <summary>Set when a command starts to hang.</summary>
    public ManualResetEventSlim Hung { get; } = new();

    /// <summary>How many commands have started to hang so far.</summary>
    public int Hanging => Volatile.Read(ref _hanging);

    public IReadOnlyList<Call> Calls
    {
        get
        {
            lock (_sync)
                return _calls.ToArray();
        }
    }

    public IReadOnlyList<Session> Sessions
    {
        get
        {
            lock (_sync)
                return _sessions.ToArray();
        }
    }

    /// <summary>The <c>-Server</c> of every account read (<c>Get-ADUser</c>) so far, in order.</summary>
    public IReadOnlyList<string?> AccountReadServers => Calls.Where(c => c.Command == "Get-ADUser").Select(c => c.Server).ToList();

    /// <summary>Every discovery so far, in order.</summary>
    public IReadOnlyList<Call> Discoveries => Calls.Where(c => c.Command == "Get-ADDomainController").ToList();

    /// <summary>A controller of the account's domain - and, in a forest of one domain, of the host's own.</summary>
    public Controller Add(string host) => Add(host, Dns);

    /// <summary>A controller of the host's own domain, which makes that a second domain.</summary>
    public Controller AddToHostDomain(string host) => Add(host, HostDns);

    /// <summary>The account as every controller of its domain holds it.</summary>
    public StandInDomain WithAccount(string sid, string dn, bool enabled, params string[] groups)
    {
        foreach (var controller in _controllers.Where(c => c.Domain == Dns))
            controller.Accounts[sid] = new Account(dn, enabled, groups);
        return this;
    }

    /// <summary>Down for maintenance: it answers no command and no fresh discovery. What the locator remembers is left as it is.</summary>
    public static void TakeDown(Controller controller)
    {
        controller.Down = true;
        controller.AnswersLocator = false;
    }

    public static void BringUp(Controller controller)
    {
        controller.Down = false;
        controller.AnswersWith = null;
        controller.AnswersLocator = true;
        controller.Hangs = false;
        controller.NeverReturns = false;
        controller.Slow = false;
    }

    /// <summary>Lets every command that never returns return.</summary>
    public void Release() => _released.Set();

    /// <summary>A new command session, as the production factory opens a runspace.</summary>
    public ISectionAccessDirectoryCommands OpenSession()
    {
        if (SessionFailure is { } failure)
            throw failure;

        lock (_sync)
        {
            var session = new Session(this, _sessions.Count + 1);
            _sessions.Add(session);
            return session;
        }
    }

    public sealed class Session(StandInDomain domain, int id) : ICancellableDirectoryCommands
    {
        private readonly ManualResetEventSlim _stop = new();
        private volatile bool _disposed;

        public int Id { get; } = id;

        /// <summary>The thread that opened the session: the worker of the attempt it belongs to.</summary>
        public Thread OpenedOn { get; } = Thread.CurrentThread;

        public bool StopRequested => _stop.IsSet;

        public bool Disposed => _disposed;

        public DirectoryCommandOutcome Invoke(string command, IReadOnlyDictionary<string, object?> parameters)
            => throw new InvalidOperationException($"'{command}' went through the overload that cannot be stopped.");

        public DirectoryCommandOutcome Invoke(string command, IReadOnlyDictionary<string, object?> parameters,
            CancellationToken cancellationToken) => domain.Answer(this, command, parameters, cancellationToken);

        public void RequestStop() => _stop.Set();

        public string? TranslateSidToNTAccount(string sid) => null;

        public void Dispose() => _disposed = true;

        internal void Hang(bool neverReturns, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref domain._hanging);
            domain.Hung.Set();

            // Never real sleeping for its own sake: the wait ends when the session is stopped or the stand-in released,
            // and the caps only keep a broken test from hanging the run.
            if (neverReturns)
                domain._released.Wait(TimeSpan.FromSeconds(60), CancellationToken.None);
            else
                _stop.Wait(TimeSpan.FromSeconds(15), CancellationToken.None);

            throw domain.StoppedCommandThrows ?? new OperationCanceledException(cancellationToken);
        }
    }

    private Controller Add(string host, string domain)
    {
        var controller = new Controller(host, domain);
        _controllers.Add(controller);
        if (Remembered(domain) is null)
            Remember(domain, host);
        return controller;
    }

    private string? Remembered(string domain)
    {
        lock (_sync)
            return _remembered.GetValueOrDefault(domain);
    }

    private void Remember(string domain, string? host)
    {
        lock (_sync)
            _remembered[domain] = host;
    }

    // The host's own domain: the second domain where the forest has one, the account's otherwise.
    private string OwnDomain => _controllers.Any(c => c.Domain == HostDns) ? HostDns : Dns;

    private DirectoryCommandOutcome Answer(
        Session session, string command, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
    {
        var call = new Call(session.Id, command, new Dictionary<string, object?>(parameters), cancellationToken);
        lock (_sync)
            _calls.Add(call);

        OnCommand?.Invoke(call);

        if (ModuleMissing)
        {
            throw new CommandNotFoundException(
                $"The term '{command}' is not recognized as a name of a cmdlet, function, script file, or executable program.");
        }

        if (command == "Get-ADDomainController" && HangingDiscoveries > 0)
        {
            HangingDiscoveries--;
            session.Hang(neverReturns: false, cancellationToken);
        }

        var answer = command == "Get-ADDomainController"
            ? Discover(call)
            : AskController(session, command, parameters, cancellationToken);
        AfterCommand?.Invoke(command);
        return answer;
    }

    // The locator. Ordinary: whatever it remembers for the domain, looked up afresh only when it remembers nothing.
    // Forced: what it remembers is discarded and the first controller of the domain that answers a fresh discovery is
    // named and remembered.
    private DirectoryCommandOutcome Discover(Call call)
    {
        var parameters = call.Parameters;
        if (parameters.GetValueOrDefault("Discover") is not true || parameters.GetValueOrDefault("Service") as string != "ADWS")
            throw new InvalidOperationException("The stand-in locator answers only -Discover -Service ADWS.");

        if (LocatorFailure is { } failure && (FailingDiscoveries is null || FailingDiscoveries-- > 0))
            throw new InvalidOperationException(failure);

        var domain = call.DomainName ?? OwnDomain;
        if (!_controllers.Any(c => string.Equals(c.Domain, domain, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"The specified domain '{domain}' does not exist or could not be contacted.");

        if (Discovers?.Invoke(call) is { } scripted)
        {
            Remember(domain, scripted);
        }
        else if (call.Forced || Remembered(domain) is null)
        {
            Remember(domain, _controllers
                .FirstOrDefault(c => string.Equals(c.Domain, domain, StringComparison.OrdinalIgnoreCase) && c.AnswersLocator)?.Host);
        }

        if (Remembered(domain) is not { } named)
            throw new InvalidOperationException(NoneFound);

        // The module hands the host name, and the domain, back as a collection holding it.
        return LocatorNamesItsDomain
            ? DirectoryCommandOutcome.Success(Row(("HostName", new ArrayList { named }), ("Domain", new ArrayList { domain })))
            : DirectoryCommandOutcome.Success(Row(("HostName", new ArrayList { named })));
    }

    private DirectoryCommandOutcome AskController(
        Session session, string command, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
    {
        var controller = ControllerFor(parameters.GetValueOrDefault("Server") as string);
        if (controller.Slow)
        {
            // Held until the test lets it go; the cap only keeps a broken test from hanging the run.
            Interlocked.Increment(ref _hanging);
            Hung.Set();
            controller.Gate.Wait(TimeSpan.FromSeconds(60), CancellationToken.None);
        }

        if (controller.Hangs)
            session.Hang(controller.NeverReturns, cancellationToken);

        if (controller.Down)
            throw new ADServerDownException(Unreachable);

        if (controller.AnswersWith is { } failure)
            throw new InvalidOperationException(failure);

        var answer = command switch
        {
            "Get-ADRootDSE" => DirectoryCommandOutcome.Success(
                Row(("configurationNamingContext", ConfigurationNc), ("dnsHostName", controller.Host))),
            "Get-ADObject" => Partitions(parameters),
            "Get-ADUser" => User(controller, parameters),
            _ => throw new InvalidOperationException($"The stand-in has no '{command}'."),
        };

        if (controller.ReportsOnTheStream is { } reported && reported.Command == command)
        {
            var record = new System.Management.Automation.ErrorRecord(reported.Failure, "StandInStreamError", reported.Category, null);
            return new DirectoryCommandOutcome(answer.Rows, reported.Failure.Message) { Cause = ExchangeAdminWeb.Services.PowerShellDirectoryCommands.CauseOf(record) };
        }

        return answer;
    }

    // A controller's host is that controller. A domain's name is the controller Windows picks for it, and no server
    // the one it picks for the host's own domain: the remembered one.
    private Controller ControllerFor(string? server)
    {
        if (server is not null && _controllers.FirstOrDefault(c => string.Equals(c.Host, server, StringComparison.OrdinalIgnoreCase)) is { } named)
            return named;

        var domain = server ?? OwnDomain;
        if (!_controllers.Any(c => string.Equals(c.Domain, domain, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Unable to contact the server '{server}'.");

        return _controllers.FirstOrDefault(c => string.Equals(c.Host, Remembered(domain), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(NoneFound);
    }

    private static DirectoryCommandOutcome Partitions(IReadOnlyDictionary<string, object?> parameters)
    {
        var filter = parameters.GetValueOrDefault("LDAPFilter") as string ?? string.Empty;
        return filter.Contains($"(netBIOSName={NetBios})", StringComparison.OrdinalIgnoreCase)
            ? DirectoryCommandOutcome.Success(Row(("netBIOSName", NetBios), ("dnsRoot", new[] { Dns })))
            : DirectoryCommandOutcome.Success();
    }

    private static DirectoryCommandOutcome User(Controller controller, IReadOnlyDictionary<string, object?> parameters)
    {
        if (parameters.TryGetValue("Identity", out var identity))
        {
            return identity is string sid && controller.Accounts.TryGetValue(sid, out var found)
                ? DirectoryCommandOutcome.Success(
                    Row(("DistinguishedName", found.Dn), ("SID", new SecurityIdentifier(sid)), ("Enabled", found.Enabled)))
                : throw NotFound($"Cannot find an object with identity: '{identity}' under: 'DC=contoso,DC=test'.", identity);
        }

        var searchBase = parameters.GetValueOrDefault("SearchBase") as string;
        var filter = parameters.GetValueOrDefault("LDAPFilter") as string;
        var rows = controller.Accounts
            .Where(account => string.Equals(account.Value.Dn, searchBase, StringComparison.OrdinalIgnoreCase)
                && string.Equals(filter, $"(objectSid={account.Key})", StringComparison.OrdinalIgnoreCase))
            .Select(account => Row(
                ("DistinguishedName", account.Value.Dn),
                ("Enabled", account.Value.Enabled),
                ("SID", new SecurityIdentifier(account.Key)),
                ("tokenGroups", new ArrayList(account.Value.Groups.Select(group => new SecurityIdentifier(group)).ToArray()))))
            .ToArray();
        return DirectoryCommandOutcome.Success(rows);
    }

    // The controller's answer that there is no such object: an error record of the not-found category, thrown, as a
    // command run with -ErrorAction Stop throws it. Its text names the identity that was asked for.
    private static RuntimeException NotFound(string message, object? identity) =>
        new(message, null, new ErrorRecord(new InvalidOperationException(message), "ADIdentityNotFound", ErrorCategory.ObjectNotFound, identity));

    private static DirectoryObject Row(params (string Name, object? Value)[] properties) =>
        new(properties.ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase));
}

/// <summary>Keeps every line a logger was given, with its level, for a test to read.</summary>
internal sealed class RecordingLog : ILogger
{
    private readonly object _sync = new();
    private readonly List<(LogLevel Level, string Message)> _lines = [];

    public IReadOnlyList<(LogLevel Level, string Message)> Lines
    {
        get
        {
            lock (_sync)
                return _lines.ToArray();
        }
    }

    public IReadOnlyList<string> At(LogLevel level) => Lines.Where(line => line.Level == level).Select(line => line.Message).ToList();

    /// <summary>Run on the thread that logs, once a line has been kept, with the line.</summary>
    public Action<LogLevel, string>? OnLine { get; set; }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var line = formatter(state, exception);
        lock (_sync)
            _lines.Add((logLevel, line));

        OnLine?.Invoke(logLevel, line);
    }
}
