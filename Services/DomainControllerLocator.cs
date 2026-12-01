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
/// Keeps forced rediscovery to once per domain within a window, for every caller that shares the instance.
/// </summary>
/// <remarks>
/// A forced rediscovery replaces the controller Windows remembers for a domain for every program on the server. A
/// controller that did not answer is not usable again seconds later, and the discovery that replaced it has just
/// refreshed what Windows remembers, so a caller inside the window loses nothing by asking the locator without
/// forcing: it is handed the controller the last forced discovery found.
/// </remarks>
internal sealed class ForcedRediscoveryLimit(TimeSpan window)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _lastForced = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long after one forced rediscovery of a domain the next is refused.</summary>
    internal TimeSpan Window { get; } = window;

    /// <summary>
    /// True when the caller may force a rediscovery of <paramref name="domain"/> now, which starts the window; false
    /// when one was forced less than the window ago, and the caller asks without forcing.
    /// </summary>
    internal bool TryTake(string domain, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(clock);

        var now = clock.GetUtcNow();
        lock (_sync)
        {
            if (_lastForced.TryGetValue(domain, out var last) && now - last < Window)
                return false;

            _lastForced[domain] = now;
            return true;
        }
    }
}
