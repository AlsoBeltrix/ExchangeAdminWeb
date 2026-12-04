using Microsoft.JSInterop;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// The operator's own time zone, read from the browser, for a page on which a typed wall-clock time is turned into an
/// instant. A zone that cannot be read is never replaced by another one (the server's included): the page refuses the
/// typed time with the reason this gives, in plain words.
/// </summary>
/// <remarks>
/// Two failures, two messages. The browser not saying (the call fails, or answers blank) may pass with a reload. An id the
/// browser did give that this server cannot resolve will not: it is the server's time-zone data, so the operator is shown
/// the id and what an administrator must fix. The IANA id is resolved with <see cref="TimeZoneInfo.FindSystemTimeZoneById"/>,
/// which takes IANA ids through ICU. Out of Office reads its schedule's zone the same way, with the same words.
/// </remarks>
public static class BrowserTimeZone
{
    /// <summary>The zone the browser named, or null with the refusal to show in its place.</summary>
    public sealed record Reading(TimeZoneInfo? Zone, string? Refusal);

    /// <param name="js">The page's browser.</param>
    /// <param name="logger">The page's logger; each failure is logged once, naming <paramref name="purpose"/>.</param>
    /// <param name="purpose">What the zone is read for, as the log lines name it: "the Migration completion schedule".</param>
    /// <param name="stillWorks">What the page can still do without a zone, as a sentence with no full stop.</param>
    public static async Task<Reading> ReadAsync(IJSRuntime js, ILogger logger, string purpose, string stillWorks)
    {
        string? id;
        try
        {
            id = await js.InvokeAsync<string?>("getBrowserTimeZone");
        }
        catch (Exception ex)
        {
            AuthorizationRecheck.Report(() => logger.LogWarning(ex, "The browser did not report its time zone for {Purpose}", purpose));
            return new Reading(null, Unread(stillWorks));
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            AuthorizationRecheck.Report(() => logger.LogWarning("The browser reported an empty time zone for {Purpose}", purpose));
            return new Reading(null, Unread(stillWorks));
        }

        try
        {
            return new Reading(TimeZoneInfo.FindSystemTimeZoneById(id), null);
        }
        catch (Exception ex)
        {
            AuthorizationRecheck.Report(() => logger.LogWarning(ex, "This server cannot resolve the browser's time zone {ZoneId} for {Purpose}", id, purpose));
            return new Reading(null, $"Your browser reports its time zone as '{id}', but this server cannot resolve that name, so a schedule "
                + "cannot be set here, and reloading the page will not change that. An administrator must fix the server's time-zone "
                + "data: .NET resolves these names through ICU, which must be present on the server and not switched off "
                + $"(invariant-globalization or NLS mode), with this zone in its data. {stillWorks}.");
        }
    }

    private static string Unread(string stillWorks) => "Your browser's time zone could not be read, so a schedule cannot be set here: its times "
        + $"would name no moment. {stillWorks}; reload the page to try again.";
}
