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
    private async Task<NamedLocationResult> WriteAsync<T>(
        WriteAuthority? authority, string write,
        Func<GraphTokenClient, GraphTokenClient.TokenInHand, GraphTokenClient.PreparedWrite> prepare,
        Func<GraphTokenClient.PreparedWrite, Task<T>> send,
        Func<T, NamedLocationResult> read)
    {
        var client = await GetGraphClientAsync();
        var token = await client.TakeTokenAsync();
        var request = prepare(client, token);

        var sent = await AuthorizationRecheck.SendAsync(authority, _logger, write, () => send(request));
        return sent.Refusal is { } refusal
            ? new NamedLocationResult { Success = false, Message = refusal.Message, RecheckRefusal = refusal }
            : read(sent.Result!);
    }

    private Task<NamedLocationResult> CreateAsync(string displayName, Dictionary<string, object> body, WriteAuthority? authority,
        Func<string?, NamedLocationResult> created) =>
        WriteAsync(authority, "a named location create",
            (client, token) => client.PreparePostNoContent(LocationsEndpoint, body, token),
            request => request.SendForDocumentAsync(),
            answer =>
            {
                using (answer.Document)
                {
                    // The status decides the create: only 201 Created confirms it. Another success - an accepted request
                    // still in progress - is not a create done. The id is for the log alone, read only where the answer
                    // carries it as a string on an object; any other shape leaves it unknown and the create still done.
                    if (!answer.Ok)
                        return new NamedLocationResult { Success = false, Message = "Failed to create named location. Check module configuration and Graph app access." };

                    if (answer.StatusCode != System.Net.HttpStatusCode.Created)
                    {
                        return new NamedLocationResult
                        {
                            Success = false,
                            Message = $"Graph accepted the request for location '{displayName}' ({(int)answer.StatusCode}) but did not confirm it. "
                                + "Refresh the list to see whether it exists before trying again.",
                        };
                    }

                    return created(answer.Document is { RootElement: { ValueKind: JsonValueKind.Object } root }
                        && root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                            ? idProp.GetString()
                            : null);
                }
            });

    private Task<NamedLocationResult> UpdateAsync(string id, Dictionary<string, object> body, WriteAuthority? authority,
        Func<NamedLocationResult> updated) =>
        WriteAsync(authority, "a named location update",
            (client, token) => client.PreparePatch($"{LocationsEndpoint}/{Uri.EscapeDataString(id)}", body, token),
            request => request.SendAsync(),
            answer => answer.Ok ? updated() : new NamedLocationResult { Success = false, Message = "Failed to update named location." });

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

        return CreateAsync(displayName, body, authority, id =>
        {
            _logger.LogInformation("Created IP named location '{Name}' (id={Id})", displayName, id);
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
            _logger.LogInformation("Created country named location '{Name}'", displayName);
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

        return UpdateAsync(id, body, authority, () =>
        {
            _logger.LogInformation("Updated IP named location '{Name}' (id={Id})", displayName, id);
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

        return UpdateAsync(id, body, authority, () =>
        {
            _logger.LogInformation("Updated country named location '{Name}' (id={Id})", displayName, id);
            return new NamedLocationResult { Success = true, Message = $"Updated '{displayName}'." };
        });
    }

    public Task<NamedLocationResult> DeleteAsync(string id, string displayName, WriteAuthority? authority) =>
        WriteAsync(authority, "a named location delete",
            (client, token) => client.PrepareDelete($"{LocationsEndpoint}/{Uri.EscapeDataString(id)}", token),
            request => request.SendAsync(),
            answer =>
            {
                if (!answer.Ok)
                    return new NamedLocationResult { Success = false, Message = "Failed to delete named location." };

                _logger.LogInformation("Deleted named location '{Name}' (id={Id})", displayName, id);
                return new NamedLocationResult { Success = true, Message = $"Deleted '{displayName}'." };
            });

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
}
