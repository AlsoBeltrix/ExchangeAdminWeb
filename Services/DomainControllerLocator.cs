using System.Management.Automation;
using ExchangeAdminWeb.Authorization;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// What the locator answered: the controller's host name and the domain it is a controller of, or neither and why.
/// </summary>
/// <param name="Host">The controller's host name; null when none was named.</param>
/// <param name="Domain">The DNS name of the controller's domain as the locator gave it; null when it gave none.</param>
/// <param name="Error">Why no controller was named, in the command's own words.</param>
/// <param name="Cause">The exception the discovery ended with, when it ended with one, for a caller that reads its structure.</param>
internal sealed record LocatedController(string? Host, string? Domain, string? Error, Exception? Cause);

/// <summary>
/// Asks the Windows domain controller locator for one controller of a domain, through the directory command seam.
/// </summary>
/// <remarks>
/// <para>
/// The one place the discovery command is put together: <c>Get-ADDomainController -Discover -Service ADWS</c>, for
/// the domain given or - with none - the host's own. Nothing is named, defaulted or configured (Architectural
/// Invariant 7): the domain is whatever the caller read at run time, and the controller is whichever one the locator
/// names. <c>ADWS</c>, because that is the service the directory cmdlets speak to.
/// </para>
/// <para>
/// Fail closed, and never a substitute: no controller located is no host and the reason. The domain's name is not
/// handed back in a controller's place; a caller that goes on to ask the domain's name does so itself and says so.
/// </para>
/// <para>
/// <b>Discovering again is not free.</b> <c>-ForceDiscover</c> discards the controller Windows remembers for the
/// domain and finds another - for every program on the server, not for the caller alone, because the memory is the
/// operating system's. It is for a caller that has positive evidence its controller did not answer, and
/// <see cref="ForcedRediscoveryLimit"/> is how such a caller keeps to one in a while.
/// </para>
/// <para>
/// Three services put the same discovery together on a PowerShell session of their own and are to call this in its
/// place: <c>ConferenceRoomService.LocateDomainController</c>,
/// <c>ADAttributeEditorService.DiscoverWritableDomainController</c> and
/// <c>DhcpAuthorizationService.DiscoverDomainController</c>. The first two ask for a writable controller, which is
/// what <c>writable</c> is here for; <see cref="DiscoveryParameters"/> is the command they share with
/// <see cref="Locate"/>, and the host name they read is the one <see cref="HostNameOf"/> reads.
/// </para>
/// </remarks>
internal static class DomainControllerLocator
{
    internal const string Command = "Get-ADDomainController";

    /// <summary>
    /// The discovery's parameters. <paramref name="rediscover"/> adds <c>-ForceDiscover</c>: the locator discards the
    /// controller it has cached for the domain and looks again, so a controller that is down - which does not answer
    /// a fresh discovery - is not named a second time. It is for a caller whose controller has just failed to
    /// answer, never for a first call, which takes the cached answer.
    /// </summary>
    internal static Dictionary<string, object?> DiscoveryParameters(string? domain, bool writable, bool rediscover)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["Discover"] = true,
            ["Service"] = "ADWS",
            ["ErrorAction"] = "Stop",
        };

        if (writable)
            parameters["Writable"] = true;

        if (rediscover)
            parameters["ForceDiscover"] = true;

        if (domain is not null)
            parameters["DomainName"] = domain;

        return parameters;
    }

    /// <summary>
    /// The host name a discovery answered with, or null. The module hands it back as one string or as a collection
    /// holding it: the first one named.
    /// </summary>
    internal static string? HostNameOf(DirectoryObject? controller) =>
        SectionAccessDirectoryReading.FirstText(controller?.Value("HostName"))?.Trim();

    /// <summary>
    /// The DNS name of the domain a discovery's controller belongs to, or null where the answer does not say. Read as
    /// the host name is.
    /// </summary>
    internal static string? DomainOf(DirectoryObject? controller) =>
        SectionAccessDirectoryReading.FirstText(controller?.Value("Domain"))?.Trim();

    /// <summary>
    /// One writable domain controller of <paramref name="domain"/>, as the locator names it now, asked on the caller's
    /// own session (<see cref="DiscoveryParameters"/>): its host name, or null with the reason. Never named or
    /// configured. It never throws, and leaves the session's commands and error stream clear.
    /// </summary>
    internal static (string? Controller, string? NotLocated) LocateWritable(PowerShell ps, string domain)
    {
        try
        {
            ps.AddCommand(Command);
            foreach (var (name, value) in DiscoveryParameters(domain, writable: true, rediscover: false))
                ps.AddParameter(name, value);
            var found = ps.Invoke();
            if (ps.HadErrors || found.Count == 0)
                return (null, ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "the locator named no domain controller");

            var host = HostNameOf(new DirectoryObject(
                new Dictionary<string, object?> { ["HostName"] = found[0]?.Properties["HostName"]?.Value }));
            return host is null ? (null, "the locator named no domain controller") : (host, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }
    }

    /// <summary>
    /// One domain controller of <paramref name="domain"/> (the host's own domain when null) as the locator names it
    /// now. Throws only for the caller's own cancellation.
    /// </summary>
    internal static LocatedController Locate(
        ISectionAccessDirectoryCommands commands, string? domain, bool rediscover, CancellationToken cancellationToken,
        bool writable = false)
    {
        DirectoryCommandOutcome found;
        try
        {
            found = commands.InvokeCancellable(Command, DiscoveryParameters(domain, writable, rediscover), cancellationToken);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex)
        {
            return new LocatedController(null, null, ex.Message, ex);
        }

        if (found.Error is not null)
            return new LocatedController(null, null, found.Error, null);

        var controller = found.Rows.FirstOrDefault(row => row is not null);
        var host = HostNameOf(controller);
        return host is null
            ? new LocatedController(null, null, "the locator named no domain controller", null)
            : new LocatedController(host, DomainOf(controller), null, null);
    }
}

/// <summary>
/// Keeps forced rediscovery to once per domain within a window, and makes that one discovery serve every caller that
/// needs it, for every caller that shares the instance.
/// </summary>
/// <remarks>
/// <para>
/// A forced rediscovery replaces the controller Windows remembers for a domain for every program on the server. A
/// controller that did not answer is not usable again seconds later, and the discovery that replaced it has
/// refreshed what Windows remembers, so a caller inside the window loses nothing by asking the locator without
/// forcing: it is handed the controller the last forced discovery found.
/// </para>
/// <para>
/// That holds only once the forced discovery has ended. A caller that comes while one is under way waits for it -
/// asking without forcing before then would be handed the controller that is being replaced - and is handed what it
/// named. A forced discovery that names no controller, or whose command was stopped by its caller giving it up, has
/// refreshed nothing: it does not start the window, and a caller that waited for it makes the forced discovery
/// itself. A discovery its caller gave up is under way until its command has returned, because a command asked to
/// stop may still complete and replace what Windows remembers; one that does and names a controller starts the
/// window and is handed over like any other. A caller waits for it only inside its own time, and never past the
/// window from when it began: one under way for longer is not waited for and hands the caller no controller
/// (<see cref="Rediscovery.Stalled"/>), until its command returns. So a command that never returns costs each caller
/// its second controller, never more. A forced discovery of a domain is never begun while another is under way, nor
/// within the window of one that named a controller.
/// </para>
/// <para>
/// A domain is counted under its name, or under the empty name where its caller does not know it. A forced discovery
/// that names a controller is counted under the domain its answer says the controller is of, as well as under the name
/// it was asked by; one asked under the empty name whose answer names its domain teaches the limit the host's own
/// domain's name, and from then on a caller under the empty name is counted as that domain's. A discovery under way is
/// handed only to a caller of the same name, so no caller is given a controller of another domain. Only while the
/// host's own domain is not known by name is the window counted more widely: a domain not known by name could be any,
/// so one that named a controller under the empty name, its domain unsaid, refuses a forced discovery of every domain
/// inside its window, and one under any name refuses one under the empty name.
/// </para>
/// </remarks>
internal sealed class ForcedRediscoveryLimit(TimeSpan window)
{
    private readonly object _sync = new();
    // When, as timestamps of the caller's clock: elapsed time, never the wall clock, so a step of the system clock
    // neither ages a discovery under way nor ends or reopens a window.
    private readonly Dictionary<string, long> _lastForced = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (TaskCompletionSource<LocatedController?> Discovery, long Began)> _underWay = new(StringComparer.OrdinalIgnoreCase);

    // The host's own domain's name, once a forced discovery asked for it under the empty name has said it; null until.
    private string? _hostDomain;

    /// <summary>How long after a forced rediscovery of a domain has named a controller the next is refused.</summary>
    internal TimeSpan Window { get; } = window;

    /// <summary>
    /// The locator's answer for a caller whose controller of <paramref name="domain"/> did not answer, and how it
    /// was had. <paramref name="locate"/> is the caller's own discovery, told whether to force it. Throws only what
    /// <paramref name="locate"/> throws, and the caller's own cancellation.
    /// </summary>
    internal (LocatedController Answer, Rediscovery How) Rediscover(
        string domain, TimeProvider clock, Func<bool, LocatedController> locate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(locate);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TaskCompletionSource<LocatedController?>? mine = null;
            Task<LocatedController?>? theirs = null;
            var waitFor = TimeSpan.Zero;
            string key;
            lock (_sync)
            {
                // The host's own domain is counted under its name once a discovery has named it.
                key = domain.Length == 0 && _hostDomain is { } learned ? learned : domain;
                var now = clock.GetTimestamp();
                if (_underWay.TryGetValue(key, out var running))
                {
                    theirs = running.Discovery.Task;
                    waitFor = Window - clock.GetElapsedTime(running.Began, now);
                }
                else if (!RefreshedInsideTheWindow(key, now, clock))
                {
                    mine = new TaskCompletionSource<LocatedController?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _underWay[key] = (mine, now);
                }
            }

            if (theirs is not null)
            {
                // Waited for inside the caller's own time, and no longer than the window from when it began. One that
                // named a controller hands it over; one that did not has refreshed nothing, and the caller goes round
                // again - to make the discovery itself, unless another caller has begun one meanwhile. One that has
                // been under way for the whole window is not waited for, and none other is begun while it is.
                if (!theirs.IsCompleted && !Waited(theirs, waitFor, clock, cancellationToken))
                    return (new LocatedController(null, null, "a forced discovery of the domain has been under way for the whole window", null), Rediscovery.Stalled);

                // A caller that asked by name is handed only a controller of that domain: one under the host's learned
                // name may have turned out to be of another, and then this caller has no second controller from it.
                if (theirs.Result is { } shared)
                {
                    return domain.Length > 0 && !string.IsNullOrWhiteSpace(shared.Domain)
                        && !string.Equals(shared.Domain, domain, StringComparison.OrdinalIgnoreCase)
                        ? (new LocatedController(null, null, $"the discovery under way named a domain controller of {shared.Domain}", null), Rediscovery.Shared)
                        : (shared, Rediscovery.Shared);
                }

                continue;
            }

            if (mine is null)
                return (locate(false), Rediscovery.Unforced);

            // Ended when the command returns, however its caller has fared meanwhile: a command asked to stop may still
            // have replaced what Windows remembers.
            var discovery = mine;
            LocatedController? named = null;
            try
            {
                var answer = locate(true);
                if (answer.Host is not null)
                    named = answer;

                return (answer, Rediscovery.Forced);
            }
            finally
            {
                End(key, discovery, named, clock);
            }
        }
    }

    // Whether a forced discovery that named a controller less than the window ago may have been of this domain: one
    // counted under its name, or one counted under the empty name - a domain not known by name, which could be any -
    // or, for this caller's domain not known by name, any at all. Sharing a discovery's controller is decided apart
    // from this, by the name alone.
    private bool RefreshedInsideTheWindow(string domain, long now, TimeProvider clock)
    {
        foreach (var (key, last) in _lastForced)
        {
            if (clock.GetElapsedTime(last, now) < Window
                && (key.Length == 0 || domain.Length == 0 || string.Equals(key, domain, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    // Whether another caller's discovery ended within waitFor on the clock; throws for the caller's cancel.
    private static bool Waited(Task<LocatedController?> theirs, TimeSpan waitFor, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (waitFor <= TimeSpan.Zero)
            return false;

        try
        {
            theirs.WaitAsync(waitFor, clock, cancellationToken).GetAwaiter().GetResult();
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    // The forced discovery of one caller is over: its command has returned. Only one that named a controller starts
    // the window - under the domain its answer says it was for, where it says, and under the name it was asked by.
    // One asked for the host's own domain that says which domain that is teaches the limit the host's domain's name.
    private void End(string domain, TaskCompletionSource<LocatedController?> discovery, LocatedController? named, TimeProvider clock)
    {
        lock (_sync)
        {
            if (_underWay.TryGetValue(domain, out var current) && ReferenceEquals(current.Discovery, discovery))
                _underWay.Remove(domain);

            if (named is not null)
            {
                var now = clock.GetTimestamp();
                var answered = string.IsNullOrWhiteSpace(named.Domain) ? null : named.Domain;
                if (answered is not null)
                    _lastForced[answered] = now;

                if (domain.Length > 0 || answered is null)
                    _lastForced[domain] = now;
                else
                    _hostDomain = answered;
            }
        }

        discovery.TrySetResult(named);
    }
}

/// <summary>How <see cref="ForcedRediscoveryLimit.Rediscover"/> had the locator's answer.</summary>
internal enum Rediscovery
{
    /// <summary>This caller told the locator to discard what it remembers and discover again.</summary>
    Forced,

    /// <summary>Another caller's forced discovery was under way; this caller waited for it and is handed what it named.</summary>
    Shared,

    /// <summary>One named a controller less than the window ago, so the locator was asked without forcing.</summary>
    Unforced,

    /// <summary>
    /// Another caller's forced discovery has been under way for the whole window without its command returning: it is
    /// not waited for, none other is begun while it is, and the caller is handed no controller.
    /// </summary>
    Stalled,
}
