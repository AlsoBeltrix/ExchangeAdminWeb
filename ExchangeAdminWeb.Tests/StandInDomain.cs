using System.Collections;
using System.Security.Principal;
using ExchangeAdminWeb.Authorization;
using Microsoft.Extensions.Logging;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// One domain with several domain controllers and the Windows locator in front of them, for the membership read
/// behind the session re-check. Each controller answers, fails or hangs on its own, and the locator hands out the
/// controller in its cache until it is told to discover again - so a controller that is down but still cached is
/// asked first, as it is on a real host. No runspace is opened and no directory is reached.
/// </summary>
/// <remarks>
/// A command that names a controller's host as <c>-Server</c> is answered by that controller. One that names the
/// domain, or no server at all, is answered by the controller Windows picks - here the cached one - which is how the
/// read was made before it located a controller first. Every session records its calls here, in order, with the
/// session they ran in.
/// </remarks>
internal sealed class StandInDomain
{
    public const string NetBios = "CONTOSO";
    public const string Dns = "contoso.test";
    public const string ConfigurationNc = "CN=Configuration,DC=contoso,DC=test";

    public const string Unreachable =
        "Unable to contact the server. This may be because this server does not exist, it is currently down, "
        + "or it does not have the Active Directory Web Services running.";

    public const string NoneFound = "Unable to find a default server with Active Directory Web Services running.";

    private readonly object _sync = new();
    private readonly List<Controller> _controllers = [];
    private readonly List<Call> _calls = [];
    private readonly List<Session> _sessions = [];

    public sealed record Call(int Session, string Command, IReadOnlyDictionary<string, object?> Parameters, CancellationToken Token)
    {
        public string? Server => Parameters.GetValueOrDefault("Server") as string;

        public bool Forced => Parameters.GetValueOrDefault("ForceDiscover") is true;
    }

    public sealed record Account(string Dn, bool Enabled, string[] Groups);

    public sealed class Controller(string host)
    {
        public string Host { get; } = host;

        /// <summary>When set, every directory command asked of this controller fails with it.</summary>
        public string? Failure { get; set; }

        /// <summary>Whether a fresh discovery finds this controller. One that is down does not answer it.</summary>
        public bool AnswersLocator { get; set; } = true;

        /// <summary>When set, a command asked of this controller does not return until its session is stopped.</summary>
        public bool Hangs { get; set; }

        /// <summary>The accounts as this controller holds them: two controllers can disagree.</summary>
        public Dictionary<string, Account> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The controller an ordinary discovery hands out: the locator's cache. A forced discovery replaces it.</summary>
    public string? Cached { get; set; }

    /// <summary>When set, a discovery fails with it: the locator itself can name no controller.</summary>
    public string? LocatorFailure { get; set; }

    /// <summary>How many more discoveries <see cref="LocatorFailure"/> fails; null: every one.</summary>
    public int? FailingDiscoveries { get; set; }

    /// <summary>Run after a command has been answered and before its answer is returned, with the command's name.</summary>
    public Action<string>? AfterCommand { get; set; }

    /// <summary>What a command that was hanging ends with once its session is stopped; null: the cancellation itself.</summary>
    public Exception? StoppedCommandThrows { get; set; }

    /// <summary>Set when a command starts to hang.</summary>
    public ManualResetEventSlim Hung { get; } = new();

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

    public Controller Add(string host)
    {
        var controller = new Controller(host);
        _controllers.Add(controller);
        Cached ??= host;
        return controller;
    }

    /// <summary>The account as every controller holds it.</summary>
    public StandInDomain WithAccount(string sid, string dn, bool enabled, params string[] groups)
    {
        foreach (var controller in _controllers)
            controller.Accounts[sid] = new Account(dn, enabled, groups);
        return this;
    }

    /// <summary>Down for maintenance: it answers no command and no fresh discovery. The locator's cache is left as it is.</summary>
    public static void TakeDown(Controller controller)
    {
        controller.Failure = Unreachable;
        controller.AnswersLocator = false;
    }

    public static void BringUp(Controller controller)
    {
        controller.Failure = null;
        controller.AnswersLocator = true;
        controller.Hangs = false;
    }

    /// <summary>A new command session, as the production factory opens a runspace.</summary>
    public ISectionAccessDirectoryCommands OpenSession()
    {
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

        public bool StopRequested => _stop.IsSet;

        public bool Disposed => _disposed;

        public DirectoryCommandOutcome Invoke(string command, IReadOnlyDictionary<string, object?> parameters)
            => throw new InvalidOperationException($"'{command}' went through the overload that cannot be stopped.");

        public DirectoryCommandOutcome Invoke(string command, IReadOnlyDictionary<string, object?> parameters,
            CancellationToken cancellationToken) => domain.Answer(this, command, parameters, cancellationToken);

        public void RequestStop() => _stop.Set();

        public string? TranslateSidToNTAccount(string sid) => null;

        public void Dispose() => _disposed = true;

        internal void HangUntilStopped(CancellationToken cancellationToken)
        {
            domain.Hung.Set();
            _stop.Wait(TimeSpan.FromSeconds(15), CancellationToken.None);
            throw domain.StoppedCommandThrows ?? new OperationCanceledException(cancellationToken);
        }
    }

    private DirectoryCommandOutcome Answer(
        Session session, string command, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
    {
        lock (_sync)
            _calls.Add(new Call(session.Id, command, new Dictionary<string, object?>(parameters), cancellationToken));

        var answer = command == "Get-ADDomainController"
            ? Discover(parameters)
            : AskController(session, command, parameters, cancellationToken);
        AfterCommand?.Invoke(command);
        return answer;
    }

    // The locator. Ordinary: whatever it has cached, looked up afresh only when it has nothing. Forced: the cache is
    // discarded and the first controller that answers a fresh discovery is named and cached.
    private DirectoryCommandOutcome Discover(IReadOnlyDictionary<string, object?> parameters)
    {
        if (parameters.GetValueOrDefault("Discover") is not true || parameters.GetValueOrDefault("Service") as string != "ADWS")
            throw new InvalidOperationException("The stand-in locator answers only -Discover -Service ADWS.");

        if (LocatorFailure is { } failure && (FailingDiscoveries is null || FailingDiscoveries-- > 0))
            throw new InvalidOperationException(failure);

        if (parameters.GetValueOrDefault("DomainName") is string asked && !string.Equals(asked, Dns, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The specified domain '{asked}' does not exist or could not be contacted.");

        if (parameters.GetValueOrDefault("ForceDiscover") is true || Cached is null)
            Cached = _controllers.FirstOrDefault(c => c.AnswersLocator)?.Host;

        // The module hands the host name back as a collection holding it.
        return Cached is null
            ? throw new InvalidOperationException(NoneFound)
            : DirectoryCommandOutcome.Success(Row(("HostName", new ArrayList { Cached }), ("Domain", Dns)));
    }

    private DirectoryCommandOutcome AskController(
        Session session, string command, IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
    {
        var controller = ControllerFor(parameters.GetValueOrDefault("Server") as string);
        if (controller.Hangs)
            session.HangUntilStopped(cancellationToken);

        if (controller.Failure is { } failure)
            throw new InvalidOperationException(failure);

        return command switch
        {
            "Get-ADRootDSE" => DirectoryCommandOutcome.Success(
                Row(("configurationNamingContext", ConfigurationNc), ("dnsHostName", controller.Host))),
            "Get-ADObject" => Partitions(parameters),
            "Get-ADUser" => User(controller, parameters),
            _ => throw new InvalidOperationException($"The stand-in has no '{command}'."),
        };
    }

    // A controller's host is that controller. The domain's name, or no server, is the one Windows picks: the cached one.
    private Controller ControllerFor(string? server)
    {
        if (server is not null && _controllers.FirstOrDefault(c => string.Equals(c.Host, server, StringComparison.OrdinalIgnoreCase)) is { } named)
            return named;

        if (server is not null && !string.Equals(server, Dns, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unable to contact the server '{server}'.");

        return _controllers.FirstOrDefault(c => string.Equals(c.Host, Cached, StringComparison.OrdinalIgnoreCase))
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
                : throw new InvalidOperationException($"Cannot find an object with identity: '{identity}'.");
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

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_sync)
            _lines.Add((logLevel, formatter(state, exception)));
    }
}
