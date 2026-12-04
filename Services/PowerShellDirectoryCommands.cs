using System.Management.Automation;
using System.Management.Automation.Runspaces;
using ExchangeAdminWeb.Authorization;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// Runs the section-access directory commands against live Active Directory through PowerShell.
/// </summary>
/// <remarks>
/// The half of <see cref="SectionAccessGroupDirectory"/> that genuinely needs a domain-joined host
/// with RSAT, separated so the orchestration around it does not. Nothing here decides anything: it
/// opens a runspace, invokes what it is told, and reports what came back. Every judgement about
/// what a result MEANS lives on the other side of
/// <see cref="ISectionAccessDirectoryCommands"/> - which is what makes that judgement testable.
///
/// Its own runspace, not a shared one: a startup-time migration must not queue behind a 30-second
/// lock held by interactive autocomplete keystrokes.
///
/// Runs under the app pool's ambient identity - a read-only group lookup does not need the
/// protected-principal directory-read secret (.agents/decisions.md 2026-07-31).
/// </remarks>
public sealed class PowerShellDirectoryCommands : ICancellableDirectoryCommands
{
    private readonly Lazy<Runspace> _runspace;
    private readonly object _lifecycle = new();
    private PowerShell? _activeCommand;
    private Task? _stopTask;
    private bool _stopRequested;

    public PowerShellDirectoryCommands() => _runspace = new Lazy<Runspace>(CreateRunspace);

    internal PowerShellDirectoryCommands(Func<Runspace> runspaceFactory) =>
        _runspace = new Lazy<Runspace>(runspaceFactory);

    /// <inheritdoc />
    public DirectoryCommandOutcome Invoke(string command, IReadOnlyDictionary<string, object?> parameters)
        => InvokeCore(command, parameters, CancellationToken.None, cancellable: false);

    public DirectoryCommandOutcome Invoke(string command, IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken) => InvokeCore(command, parameters, cancellationToken, cancellable: true);

    private DirectoryCommandOutcome InvokeCore(string command, IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken, bool cancellable)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var ps = PowerShell.Create();
        ps.Runspace = OpenedRunspace();

        var cmd = ps.AddCommand(command);
        foreach (var (name, value) in parameters)
            cmd.AddParameter(name, value);

        IEnumerable<PSObject> results;
        if (!cancellable)
        {
            results = ps.Invoke();
        }
        else
        {
            try
            {
                IAsyncResult invocation;
                lock (_lifecycle)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_stopRequested)
                        throw new OperationCanceledException(cancellationToken);
                    // BeginInvoke and stop admission share this short lock. A stop that wins
                    // cannot be followed by a newly started command.
                    invocation = ps.BeginInvoke();
                    _activeCommand = ps;
                }
                results = ps.EndInvoke(invocation);
                cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                Task? stop;
                lock (_lifecycle)
                {
                    _activeCommand = null;
                    stop = _stopTask;
                }
                // Worker cleanup only. The canceled response never awaits this or Dispose.
                try { stop?.GetAwaiter().GetResult(); }
                catch (Exception) { /* Stop failure is observed; invocation owns its result. */ }
            }
        }

        // Read the error stream BEFORE clearing anything: rows and an error are independent, and
        // the caller needs both to tell a partial failure from an empty answer.
        var record = ps.HadErrors ? ps.Streams.Error.FirstOrDefault() : null;
        var error = ps.HadErrors
            ? record?.Exception?.Message ?? "the directory reported an error"
            : null;

        ps.Streams.Error.Clear();
        ps.Commands.Clear();

        // Null rows are preserved, not filtered: a pipeline can yield a null element
        // (docs/MessageTraceNullRow-Plan.md) and the caller owns that guard.
        var rows = results.Select(ToDirectoryObject).ToList();

        return new DirectoryCommandOutcome(rows, error) { Cause = CauseOf(record) };
    }

    /// <summary>
    /// The failure an error record reports, carrying the record itself - its exception and its category - so the shape of
    /// a failure reported on the error stream reads as the same failure thrown would. Null for no record.
    /// </summary>
    internal static Exception? CauseOf(ErrorRecord? record) =>
        record is null
            ? null
            : new RuntimeException(record.Exception?.Message ?? "the directory reported an error", record.Exception, record);

    public void RequestStop()
    {
        lock (_lifecycle)
        {
            _stopRequested = true;
            if (_activeCommand is not { } command || _stopTask is not null)
                return;

            // Even stop initiation stays off the response cancellation path. Retain the
            // PowerShell until this task and the invocation complete, then dispose on worker.
            _stopTask = Task.Run(() => command.StopAsync(null, null));
        }
    }

    /// <inheritdoc />
    public string? TranslateSidToNTAccount(string sid)
    {
        try
        {
            return new System.Security.Principal.SecurityIdentifier(sid)
                .Translate(typeof(System.Security.Principal.NTAccount))
                .Value;
        }
        catch
        {
            // Fail-soft by contract: this decorates a display string. The caller logs.
            return null;
        }
    }

    public void Dispose()
    {
        if (_runspace.IsValueCreated)
            _runspace.Value.Dispose();
    }

    private static DirectoryObject? ToDirectoryObject(PSObject? source)
    {
        if (source is null)
            return null;

        var properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in source.Properties)
        {
            // A property whose getter throws (an unreadable attribute) must not fail the whole
            // row: the caller decides what a missing attribute means, and for most of them the
            // answer is a fallback rather than an error.
            try
            {
                properties[property.Name] = property.Value;
            }
            catch
            {
                properties[property.Name] = null;
            }
        }

        return new DirectoryObject(properties);
    }

    // The session's runspace, opened on first use. A runspace that cannot be opened is the session failing, not a
    // directory server: said as that, with the cause's own words, so a caller can tell the two apart.
    private Runspace OpenedRunspace()
    {
        try
        {
            return _runspace.Value;
        }
        catch (Exception ex)
        {
            throw new DirectorySessionException(ex);
        }
    }

    /// <summary>The environment variable the ActiveDirectory module reads, as it is imported, for whether to mount its drive.</summary>
    internal const string DefaultDriveSwitch = "ADPS_LoadDefaultDrive";

    /// <summary>
    /// The state every directory session opens with: the ActiveDirectory module, and no provider drive.
    /// </summary>
    /// <remarks>
    /// As it is imported the module mounts a drive on a domain controller of the host's own domain - the one the
    /// locator remembers, which is the very controller a read is getting away from when that controller is down, so
    /// each new session would first wait on it. Nothing in this app uses the drive: every command names its server
    /// or leaves the choice to the locator. The switch is an environment variable, so it is the process's and holds
    /// for every session the app opens from here on, whichever service opens it.
    /// </remarks>
    internal static InitialSessionState SessionState()
    {
        Environment.SetEnvironmentVariable(DefaultDriveSwitch, "0");

        var iss = InitialSessionState.CreateDefault();
        iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        iss.ImportPSModule("ActiveDirectory");
        return iss;
    }

    private static Runspace CreateRunspace()
    {
        var runspace = RunspaceFactory.CreateRunspace(SessionState());
        try
        {
            runspace.Open();
            return runspace;
        }
        catch
        {
            runspace.Dispose();
            throw;
        }
    }
}
