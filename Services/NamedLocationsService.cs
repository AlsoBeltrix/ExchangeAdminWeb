using System.Text.Json;

namespace ExchangeAdminWeb.Services;

public class NamedLocationsService
{
    private readonly ILogger<NamedLocationsService> _logger;
    private readonly GraphClientFactory _graphClients;

    public NamedLocationsService(ILogger<NamedLocationsService> logger, GraphClientFactory graphClients)
    {
        _logger = logger;
        _graphClients = graphClients;
    }

    private async Task<GraphTokenClient> GetGraphClientAsync() =>
        (await _graphClients.GetClientAsync("NamedLocations")).ClientOrThrow("Named Locations");

    public bool IsAvailable => _graphClients.IsConfigured("NamedLocations");

    /// <summary>Configured, Secret ID not set, or configuration unreadable - from one read, for the page's availability guard.</summary>
    public GraphModuleConfiguration Configuration => _graphClients.Configuration("NamedLocations");

    /// <summary>PlatformCutover: the label of the secret-ID field this instance reads, for the page's "not configured" notice.</summary>
    public string SecretIdFieldLabel => _graphClients?.SecretIdFieldLabel ?? GraphClientFactory.SecretIdFieldLabelOnOldVault;

    public async Task<List<NamedLocation>> GetAllAsync()
    {
        var client = await GetGraphClientAsync();
        var locations = new List<NamedLocation>();
        string? endpoint = "/identity/conditionalAccess/namedLocations";
        var isFirstPage = true;

        while (endpoint != null)
        {
            var (doc, status) = await client.GetWithStatusAsync(endpoint);
            if (doc == null)
            {
                // First-page failure must surface as an error, not render as
                // "no named locations exist".
                if (isFirstPage)
                    throw new InvalidOperationException($"Graph request for named locations failed: {(int)status} {status}.");

                // Audit finding A17. A later page failing used to log and return the partial
                // list, which reaches the caller indistinguishable from a complete one - and
                // named locations gate conditional access, so a missing entry reads as "that
                // network is not trusted anywhere". The log was the only trace and nobody
                // reads logs to decide whether a list is whole.
                _logger.LogWarning("Graph API returned {Status} on a subsequent page after {Count} locations", status, locations.Count);
                throw new InvalidOperationException(
                    $"Graph request for named locations failed partway through: {(int)status} {status}. "
                    + $"{locations.Count} location(s) had been read; the list would have been incomplete.");
            }

            using var _ = doc;
            isFirstPage = false;

            foreach (var item in doc.RootElement.GetProperty("value").EnumerateArray())
            {
                locations.Add(ParseNamedLocation(item));
            }

            endpoint = null;
            if (doc.RootElement.TryGetProperty("@odata.nextLink", out var nextLink))
            {
                var next = nextLink.GetString();
                if (!string.IsNullOrEmpty(next) && next.Contains("/v1.0"))
                    endpoint = next.Substring(next.IndexOf("/v1.0") + 5);
            }
        }

        return locations.OrderBy(l => l.DisplayName).ToList();
    }

    private const string LocationsEndpoint = "/identity/conditionalAccess/namedLocations";

    /// <summary>
    /// How every write here is sent: the Graph client first, with an access token taken from it, the request built in
    /// full, then the caller's authorization re-check as the last thing awaited before the request is handed over - with
    /// that token, so nothing is fetched between the ask and the request - and the circuit's revocation mark read once
    /// more immediately before it (<see cref="AuthorizationRecheck.SendAsync{T}"/>).
    /// </summary>
    /// <param name="authority">
    /// Everything the write was allowed on, from the page that holds the operator. REQUIRED: none handed over, or one
    /// that throws or does not answer, refuses. A refusal sends nothing and comes back as
    /// <see cref="NamedLocationResult.RecheckRefusal"/>.
    /// </param>
    /// <param name="notKnown">What the operator is told when the send threw and may have reached Graph.</param>
    private async Task<NamedLocationResult> WriteAsync<T>(
        WriteAuthority? authority, string write, string notKnown,
        Func<GraphTokenClient, GraphTokenClient.TokenInHand, GraphTokenClient.PreparedWrite> prepare,
        Func<GraphTokenClient.PreparedWrite, Task<T>> send,
        Func<T, NamedLocationResult> read)
    {
        var client = await GetGraphClientAsync();
        var token = await client.TakeTokenAsync();
        var request = prepare(client, token);

        var sent = await AuthorizationRecheck.SendAsync(authority, _logger, write, () => AttemptAsync(send, request));
        if (sent.Refusal is { } refusal)
            return new NamedLocationResult { Success = false, Message = refusal.Message, RecheckRefusal = refusal };

        var (answer, lost) = sent.Result;
        if (lost is null)
            return read(answer!);

        // The send threw. Only a request that provably never left is a failure; any other throw - a time-out, a
        // connection dropped after the request went - may have followed Graph acting on it.
        if (request.ProvablyNotSent(lost))
        {
            AuthorizationRecheck.Report(() => _logger.LogError(lost, "Graph could not be reached for {Write}; nothing was sent", write));
            return new NamedLocationResult { Success = false, Message = GraphNotReached };
        }

        AuthorizationRecheck.Report(() => _logger.LogError(lost, "{Write} was sent and Graph's answer was not received; its outcome is not known", write));
        return NotKnown($"Graph's answer was not received, so it is not known whether {notKnown}");
    }

    // Nothing here but the send: what it threw is the request's own, and is read by the caller, outside the ask.
    private static async Task<(T? Answer, Exception? Lost)> AttemptAsync<T>(
        Func<GraphTokenClient.PreparedWrite, Task<T>> send, GraphTokenClient.PreparedWrite request)
    {
        try
        {
            return (await send(request), null);
        }
        catch (Exception ex)
        {
            return (default, ex);
        }
    }

    internal const string GraphNotReached = "Graph could not be reached; nothing was sent.";

    /// <summary>A write that was sent and whose outcome is not known: never said as done, nor as not done.</summary>
    private static NamedLocationResult NotKnown(string message) => new() { Success = false, OutcomeUnknown = true, Message = message };

    /// <summary>
    /// How an answer to an update or a delete is read: an answer that leaves the outcome unknown
    /// (<see cref="GraphTokenClient.LeavesTheOutcomeUnknown"/>), a refusal, a success that is not the completion status
    /// (<see cref="GraphTokenClient.ConfirmsTheChange"/>), or done.
    /// </summary>
    private static NamedLocationResult ReadChange(
        (bool Ok, System.Net.HttpStatusCode StatusCode, string? SafeError) answer, string notKnown, string failed, Func<NamedLocationResult> done)
    {
        if (GraphTokenClient.LeavesTheOutcomeUnknown(answer.StatusCode))
            return NotKnown($"Graph's answer ({(int)answer.StatusCode}) does not show whether {notKnown}");
        if (!answer.Ok)
            return new NamedLocationResult { Success = false, Message = failed };
        if (!GraphTokenClient.ConfirmsTheChange(answer.StatusCode))
            return NotKnown($"Graph accepted the request ({(int)answer.StatusCode}) but did not confirm whether {notKnown}");
        return done();
    }

    /// <param name="created">
    /// The result of a create Graph confirmed, handed a reader of the new location's id. The id is for the log alone: the
    /// reader may throw on an answer whose id cannot be decoded, so it is called only inside a best-effort log call.
    /// </param>
    private Task<NamedLocationResult> CreateAsync(string displayName, Dictionary<string, object> body, WriteAuthority? authority,
        Func<Func<string?>, NamedLocationResult> created) =>
        WriteAsync(authority, "a named location create", CreatedNotKnown(displayName),
            (client, token) => client.PreparePostNoContent(LocationsEndpoint, body, token),
            request => request.SendForDocumentAsync(),
            answer =>
            {
                using (answer.Document)
                {
                    // The status decides the create: only 201 Created confirms it. An answer that leaves the outcome
                    // unknown - a gateway time-out among them - and another success - an accepted request still in
                    // progress - are not a create done, nor one refused. The id is for the log alone, read only where the
                    // answer carries it as a string on an object; any other shape, or a string that cannot be decoded,
                    // leaves it unknown and the create still done.
                    if (GraphTokenClient.LeavesTheOutcomeUnknown(answer.StatusCode))
                        return NotKnown($"Graph's answer ({(int)answer.StatusCode}) does not show whether {CreatedNotKnown(displayName)}");

                    if (!answer.Ok)
                        return new NamedLocationResult { Success = false, Message = "Failed to create named location. Check module configuration and Graph app access." };

                    if (answer.StatusCode != System.Net.HttpStatusCode.Created)
                    {
                        return NotKnown($"Graph accepted the request for location '{displayName}' ({(int)answer.StatusCode}) but did not confirm it. "
                            + "Refresh the list to see whether it exists before trying again.");
                    }

                    var document = answer.Document;
                    return created(() => document is { RootElement: { ValueKind: JsonValueKind.Object } root }
                        && root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                            ? idProp.GetString()
                            : null);
                }
            });

    private static string CreatedNotKnown(string displayName) =>
        $"location '{displayName}' was created. Refresh the list to see whether it exists before trying again.";

    private static string UpdatedNotKnown(string displayName) =>
        $"'{displayName}' was updated. Refresh the list to see what it holds before trying again.";

    private static string DeletedNotKnown(string displayName) =>
        $"'{displayName}' was deleted. Refresh the list to see whether it is still there before trying again.";

    private Task<NamedLocationResult> UpdateAsync(string id, string displayName, Dictionary<string, object> body, WriteAuthority? authority,
        Func<NamedLocationResult> updated) =>
        WriteAsync(authority, "a named location update", UpdatedNotKnown(displayName),
            (client, token) => client.PreparePatch($"{LocationsEndpoint}/{Uri.EscapeDataString(id)}", body, token),
            request => request.SendAsync(),
            answer => ReadChange(answer, UpdatedNotKnown(displayName), "Failed to update named location.", updated));

    public Task<NamedLocationResult> CreateIpLocationAsync(string displayName, List<string> cidrRanges, bool isTrusted, WriteAuthority? authority)
    {
        var body = new Dictionary<string, object>
        {
            ["@odata.type"] = "#microsoft.graph.ipNamedLocation",
            ["displayName"] = displayName,
            ["isTrusted"] = isTrusted,
            ["ipRanges"] = cidrRanges.Select(c => new Dictionary<string, string>
            {
                ["@odata.type"] = c.Contains(':') ? "#microsoft.graph.iPv6CidrRange" : "#microsoft.graph.iPv4CidrRange",
                ["cidrAddress"] = c
            }).ToList()
        };

        return CreateAsync(displayName, body, authority, readId =>
        {
            AuthorizationRecheck.Report(() => _logger.LogInformation("Created IP named location '{Name}' (id={Id})", displayName, readId()));
            return new NamedLocationResult { Success = true, Message = $"Created IP location '{displayName}'." };
        });
    }

    public Task<NamedLocationResult> CreateCountryLocationAsync(string displayName, List<string> countryCodes, bool includeUnknown, WriteAuthority? authority)
    {
        var body = new Dictionary<string, object>
        {
            ["@odata.type"] = "#microsoft.graph.countryNamedLocation",
            ["displayName"] = displayName,
            ["countriesAndRegions"] = countryCodes,
            ["includeUnknownCountriesAndRegions"] = includeUnknown
        };

        return CreateAsync(displayName, body, authority, _ =>
        {
            AuthorizationRecheck.Report(() => _logger.LogInformation("Created country named location '{Name}'", displayName));
            return new NamedLocationResult { Success = true, Message = $"Created country location '{displayName}'." };
        });
    }

    public Task<NamedLocationResult> UpdateIpLocationAsync(string id, string displayName, List<string> cidrRanges, bool isTrusted, WriteAuthority? authority)
    {
        var body = new Dictionary<string, object>
        {
            ["@odata.type"] = "#microsoft.graph.ipNamedLocation",
            ["displayName"] = displayName,
            ["isTrusted"] = isTrusted,
            ["ipRanges"] = cidrRanges.Select(c => new Dictionary<string, string>
            {
                ["@odata.type"] = c.Contains(':') ? "#microsoft.graph.iPv6CidrRange" : "#microsoft.graph.iPv4CidrRange",
                ["cidrAddress"] = c
            }).ToList()
        };

        return UpdateAsync(id, displayName, body, authority, () =>
        {
            AuthorizationRecheck.Report(() => _logger.LogInformation("Updated IP named location '{Name}' (id={Id})", displayName, id));
            return new NamedLocationResult { Success = true, Message = $"Updated '{displayName}'." };
        });
    }

    public Task<NamedLocationResult> UpdateCountryLocationAsync(string id, string displayName, List<string> countryCodes, bool includeUnknown, WriteAuthority? authority)
    {
        var body = new Dictionary<string, object>
        {
            ["@odata.type"] = "#microsoft.graph.countryNamedLocation",
            ["displayName"] = displayName,
            ["countriesAndRegions"] = countryCodes,
            ["includeUnknownCountriesAndRegions"] = includeUnknown
        };

        return UpdateAsync(id, displayName, body, authority, () =>
        {
            AuthorizationRecheck.Report(() => _logger.LogInformation("Updated country named location '{Name}' (id={Id})", displayName, id));
            return new NamedLocationResult { Success = true, Message = $"Updated '{displayName}'." };
        });
    }

    public Task<NamedLocationResult> DeleteAsync(string id, string displayName, WriteAuthority? authority) =>
        WriteAsync(authority, "a named location delete", DeletedNotKnown(displayName),
            (client, token) => client.PrepareDelete($"{LocationsEndpoint}/{Uri.EscapeDataString(id)}", token),
            request => request.SendAsync(),
            answer => ReadChange(answer, DeletedNotKnown(displayName), "Failed to delete named location.", () =>
            {
                AuthorizationRecheck.Report(() => _logger.LogInformation("Deleted named location '{Name}' (id={Id})", displayName, id));
                return new NamedLocationResult { Success = true, Message = $"Deleted '{displayName}'." };
            }));

    private static NamedLocation ParseNamedLocation(JsonElement item)
    {
        var odataType = item.TryGetProperty("@odata.type", out var t) ? t.GetString() ?? "" : "";
        var loc = new NamedLocation
        {
            Id = item.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
            DisplayName = item.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "",
            CreatedDateTime = item.TryGetProperty("createdDateTime", out var cd) ? cd.GetString() ?? "" : "",
            ModifiedDateTime = item.TryGetProperty("modifiedDateTime", out var md) ? md.GetString() ?? "" : "",
        };

        if (odataType.Contains("ipNamedLocation"))
        {
            loc.LocationType = NamedLocationType.Ip;
            loc.IsTrusted = item.TryGetProperty("isTrusted", out var tr) && tr.GetBoolean();
            if (item.TryGetProperty("ipRanges", out var ranges))
            {
                foreach (var range in ranges.EnumerateArray())
                {
                    var cidr = range.TryGetProperty("cidrAddress", out var c) ? c.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(cidr))
                        loc.IpRanges.Add(cidr);
                }
            }
        }
        else if (odataType.Contains("countryNamedLocation"))
        {
            loc.LocationType = NamedLocationType.Country;
            loc.IncludeUnknownCountries = item.TryGetProperty("includeUnknownCountriesAndRegions", out var iu) && iu.GetBoolean();
            if (item.TryGetProperty("countriesAndRegions", out var countries))
            {
                foreach (var country in countries.EnumerateArray())
                {
                    var code = country.GetString() ?? "";
                    if (!string.IsNullOrEmpty(code))
                        loc.CountryCodes.Add(code);
                }
            }
        }

        return loc;
    }
}

public enum NamedLocationType { Ip, Country }

public class NamedLocation
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public NamedLocationType LocationType { get; set; }
    public bool IsTrusted { get; set; }
    public List<string> IpRanges { get; set; } = new();
    public List<string> CountryCodes { get; set; } = new();
    public bool IncludeUnknownCountries { get; set; }
    public string CreatedDateTime { get; set; } = "";
    public string ModifiedDateTime { get; set; } = "";
}

public class NamedLocationResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";

    /// <summary>The authorization re-check made immediately before the write refused it: nothing was sent.</summary>
    public WriteRefusal? RecheckRefusal { get; init; }

    /// <summary>
    /// The write was sent and whether Graph applied it is not known: its answer was lost, it left the outcome unknown, or
    /// it accepted the request without confirming it. Never a success, and never a failure.
    /// </summary>
    public bool OutcomeUnknown { get; init; }
}
