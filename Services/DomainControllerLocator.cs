using ExchangeAdminWeb.Authorization;

namespace ExchangeAdminWeb.Services;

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
/// Two services put the same discovery together on a PowerShell session of their own and are to call this in its
/// place: <c>ConferenceRoomService.LocateDomainController</c> and
/// <c>ADAttributeEditorService.DiscoverWritableDomainController</c>. Both ask for a writable controller, which is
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
    /// a fresh discovery - is not named a second time. It is for a caller whose controller has just failed, never for
    /// a first call, which may take the cached answer.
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
    /// One domain controller of <paramref name="domain"/> (the host's own domain when null) as the locator names it
    /// now: its host name, or null and why. Throws only for the caller's own cancellation.
    /// </summary>
    internal static (string? Host, string? Error) Locate(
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
            return (null, ex.Message);
        }

        if (found.Error is not null)
            return (null, found.Error);

        var host = HostNameOf(found.Rows.FirstOrDefault(row => row is not null));
        return host is null ? (null, "the locator named no domain controller") : (host, null);
    }
}
