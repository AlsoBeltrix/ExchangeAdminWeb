using System.Net;
using System.Security.Principal;
using System.Text.Json;

namespace ExchangeAdminWeb.Services;

/// <summary>How a read of a synced recipient's on-premises SID ended (docs/ProtectedPrincipalIdentifiers-Plan.md C.2).</summary>
public enum OnPremisesSidOutcome
{
    /// <summary>The source answered with a SID: <see cref="OnPremisesSidAnswer.Sid"/>, canonical.</summary>
    Reported,

    /// <summary>The source answered, and reports no on-premises SID for the recipient. Only this falls to the address path.</summary>
    NoneReported,

    /// <summary>
    /// The source could not be asked, or its answer could not be read: no setting, a credential that could not be read,
    /// a throttled or failed request, an answer that is not a SID. Never "no SID": the check refuses (C.2 step 6).
    /// </summary>
    NotAnswered,
}

/// <summary>One read of a synced recipient's on-premises SID.</summary>
/// <param name="Reason">For <see cref="OnPremisesSidOutcome.NotAnswered"/>, why - for the log; never a secret.</param>
/// <param name="Synced">
/// What Graph says of the object's sync from on-premises: true when
/// <c>onPremisesSyncEnabled</c> is true; false when it is false or null, which is how Graph reports a cloud-only object;
/// null when the flag was absent or not a boolean, so the question is unanswered.
/// </param>
/// <param name="ObjectId">For a read by user principal name that Graph answered, the user's Entra object id.</param>
/// <param name="UserNotFound">For a read by user principal name, true when Graph holds no such user (a 404).</param>
/// <param name="UserPrincipalName">For a read by object id that Graph answered, the user's own UPN when Graph gave one.</param>
public sealed record OnPremisesSidAnswer(
    OnPremisesSidOutcome Outcome, string? Sid = null, string? Reason = null, bool? Synced = null, string? ObjectId = null,
    bool UserNotFound = false, string? UserPrincipalName = null)
{
    public static OnPremisesSidAnswer NotAnswered(string reason) => new(OnPremisesSidOutcome.NotAnswered, Reason: reason);
}

/// <summary>One directory object the source holds as synced from an on-premises SID.</summary>
/// <param name="ObjectId">The object's Entra object id - Exchange's ExternalDirectoryObjectId for its recipient.</param>
/// <param name="Group">True for a group, false for a user.</param>
public sealed record DirectoryObjectBySid(string ObjectId, bool Group);

/// <summary>
/// One search of the source for the directory objects synced from an on-premises SID: the read in reverse.
/// </summary>
/// <param name="Answered">
/// True only when the source answered in full for users and for groups. False is never "none": a search that could not
/// be made, was cut short, or was answered in a shape that could not be read.
/// </param>
/// <param name="Objects">Every object the source holds under the SID, when it answered; empty when it holds none.</param>
/// <param name="Reason">For a search that was not answered, why - for the log; never a secret.</param>
public sealed record DirectoryObjectsBySidAnswer(bool Answered, IReadOnlyList<DirectoryObjectBySid> Objects, string? Reason = null)
{
    public static DirectoryObjectsBySidAnswer NotAnswered(string reason) => new(false, [], reason);
}

/// <summary>
/// Where the protected-principal check reads the objectSid of the on-premises account a synced Exchange recipient is
/// synced from (docs/ProtectedPrincipalIdentifiers-Plan.md C.2 step 3). Exchange Online does not report it: its
/// <c>Get-User</c> <c>Sid</c> is a cloud-generated SID (plan I.1, the owner's live read).
/// </summary>
public interface IOnPremisesSidSource
{
    /// <summary>The source's name, for the timing line.</summary>
    string Name { get; }

    /// <summary>
    /// The on-premises SID of the directory object <paramref name="externalDirectoryObjectId"/> (Exchange's
    /// ExternalDirectoryObjectId, the Entra object id), with the user's own UPN
    /// (<see cref="OnPremisesSidAnswer.UserPrincipalName"/>). Never throws: a read that could not be made is
    /// <see cref="OnPremisesSidOutcome.NotAnswered"/>.
    /// </summary>
    Task<OnPremisesSidAnswer> ReadAsync(string externalDirectoryObjectId);

    /// <summary>
    /// The on-premises SID of the Entra user <paramref name="userPrincipalName"/> names, with its object id
    /// (<see cref="OnPremisesSidAnswer.ObjectId"/>), for a write that names its user by UPN. Never throws.
    /// </summary>
    Task<OnPremisesSidAnswer> ReadByUserPrincipalNameAsync(string userPrincipalName);

    /// <summary>
    /// The on-premises SID of the group <paramref name="externalDirectoryObjectId"/> names. Never throws. A source that
    /// does not read groups has not answered: the default is <see cref="OnPremisesSidOutcome.NotAnswered"/>, never "no SID".
    /// </summary>
    Task<OnPremisesSidAnswer> ReadGroupAsync(string externalDirectoryObjectId) =>
        Task.FromResult(OnPremisesSidAnswer.NotAnswered("this source does not read groups"));

    /// <summary>
    /// The read in reverse: every user and group the source holds as synced from the on-premises object whose objectSid
    /// is <paramref name="sid"/>. Never throws. A source that does not search has not answered: the default is not
    /// answered, never "none".
    /// </summary>
    /// <param name="group">
    /// What the on-premises object is, when its class says: true a group, searched among groups only; false a user
    /// account, searched among users only - as the reads by id ask one kind. Null when it is neither or not known:
    /// both are searched, and both must answer.
    /// </param>
    Task<DirectoryObjectsBySidAnswer> FindBySidAsync(string sid, bool? group = null) =>
        Task.FromResult(DirectoryObjectsBySidAnswer.NotAnswered("this source does not search by on-premises SID"));
}

/// <summary>
/// Reads <c>onPremisesSecurityIdentifier</c> from Microsoft Graph (<c>GET /users/{id}</c>) through the protection
/// service's own app-wide credential: the Admin Settings field "Graph Directory Read Credential (Delinea Secret ID)"
/// (<see cref="ProtectedPrincipalService.GraphDirectoryReadSecretConfigKey"/>), whose secret holds an app registration with
/// the application permissions <c>User.Read.All</c> and, to read a group, <c>Group.Read.All</c>. Owner ruling 2026-11-03 (<c>.agents/decisions.md</c>): the field is its
/// own and empty until an admin fills it - nothing is read from any module's Graph setting.
/// </summary>
/// <remarks>
/// <para>
/// Fail closed: no setting, a secret that cannot be read or lacks a field, a token that cannot be had, any status but 200,
/// and a value that is not a SID are each <see cref="OnPremisesSidOutcome.NotAnswered"/>. Only a 200 whose
/// <c>onPremisesSecurityIdentifier</c> is absent or null is <see cref="OnPremisesSidOutcome.NoneReported"/>.
/// </para>
/// <para>
/// The Graph client - its token with it - is kept for the Secret ID it was built from, as each Graph client keeps its
/// token until five minutes before it expires: a check does not fetch the secret and a token every time. A changed
/// Secret ID builds a new one; a 401 or 403, or a token that could not be had, drops it, so a rotated secret is read
/// again on the next check. Nothing from Secret Server is logged (Constitution), only the Secret ID's absence.
/// </para>
/// </remarks>
public sealed class GraphOnPremisesSidSource : IOnPremisesSidSource
{
    private readonly ModuleConfigService _moduleConfig;
    private readonly DelineaService? _delinea;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly ILogger<GraphOnPremisesSidSource> _logger;
    private readonly object _lock = new();
    private (int SecretId, GraphTokenClient Client)? _client;
    private int _firstReadLogged;

    public GraphOnPremisesSidSource(ModuleConfigService moduleConfig, DelineaService delinea, IHttpClientFactory httpClientFactory,
        ILogger<GraphOnPremisesSidSource> logger)
    {
        _moduleConfig = moduleConfig;
        _delinea = delinea;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>Test seam: the source over a stand-in secret store and Graph. Production builds both from DI.</summary>
    internal GraphOnPremisesSidSource(ModuleConfigService moduleConfig, Func<int, Task<Dictionary<string, string>?>> secretFields,
        Func<HttpClient> httpClient, ILogger<GraphOnPremisesSidSource> logger)
    {
        _moduleConfig = moduleConfig;
        _logger = logger;
        SecretFieldsFetch = secretFields;
        HttpClientForTests = httpClient;
    }

    internal Func<int, Task<Dictionary<string, string>?>>? SecretFieldsFetch { get; }
    internal Func<HttpClient>? HttpClientForTests { get; }

    public string Name => "Graph";

    public Task<OnPremisesSidAnswer> ReadAsync(string externalDirectoryObjectId)
    {
        if (!Guid.TryParse(externalDirectoryObjectId?.Trim(), out var objectId) || objectId == Guid.Empty)
            return Task.FromResult(NotAnswered("Exchange reported no usable ExternalDirectoryObjectId for the recipient"));

        return ReadUserAsync(
            $"/users/{objectId:D}?$select=onPremisesSecurityIdentifier,onPremisesSyncEnabled,userPrincipalName", byName: false);
    }

    /// <summary>
    /// <c>GET /groups/{id}</c>, which the credential's app registration must be allowed to read (<c>Group.Read.All</c>).
    /// Without it Graph answers 403, which is not answered - and, being the permission's and not the credential's, does
    /// not drop the client the user reads share.
    /// </summary>
    public Task<OnPremisesSidAnswer> ReadGroupAsync(string externalDirectoryObjectId)
    {
        if (!Guid.TryParse(externalDirectoryObjectId?.Trim(), out var objectId) || objectId == Guid.Empty)
            return Task.FromResult(NotAnswered("Exchange reported no usable ExternalDirectoryObjectId for the recipient"));

        return ReadUserAsync(
            $"/groups/{objectId:D}?$select=onPremisesSecurityIdentifier,onPremisesSyncEnabled", byName: false, group: true);
    }

    public Task<OnPremisesSidAnswer> ReadByUserPrincipalNameAsync(string userPrincipalName)
    {
        if (string.IsNullOrWhiteSpace(userPrincipalName))
            return Task.FromResult(NotAnswered("no user principal name was given"));

        return ReadUserAsync(
            $"/users/{Uri.EscapeDataString(userPrincipalName.Trim())}?$select=id,onPremisesSecurityIdentifier,onPremisesSyncEnabled",
            byName: true);
    }

    /// <summary>
    /// <c>GET /users</c> and <c>GET /groups</c>, each filtered to <c>onPremisesSecurityIdentifier eq '{sid}'</c>, with the
    /// same credential and the same permissions the reads by id need: a user account is searched among users
    /// (<c>User.Read.All</c>), a group among groups (<c>Group.Read.All</c>), an object of neither or unknown kind among
    /// both. Answered only when every list asked for came back whole: a status other than 200, a list with a further
    /// page, an entry without an object id or under another SID is not answered - never "none".
    /// </summary>
    public async Task<DirectoryObjectsBySidAnswer> FindBySidAsync(string sid, bool? group = null)
    {
        var wanted = ProtectedPrincipalIdEntry.CanonicalSid(sid);
        if (wanted is null)
            return DirectoryObjectsBySidAnswer.NotAnswered("the on-premises SID to search for is not a SID");

        var (client, secretId, why) = await ClientAsync();
        if (client is null)
            return DirectoryObjectsBySidAnswer.NotAnswered(why!);

        var found = new List<DirectoryObjectBySid>();
        try
        {
            foreach (var groups in group is { } one ? [one] : new[] { false, true })
            {
                var search = await SearchBySidAsync(client, wanted, groups);
                if (search.ObjectIds is null)
                {
                    if (search.Status == HttpStatusCode.Unauthorized || (search.Status == HttpStatusCode.Forbidden && !groups))
                        Drop(secretId);
                    return DirectoryObjectsBySidAnswer.NotAnswered(groups && search.Status == HttpStatusCode.Forbidden
                        ? "Graph answered 403 for the search of groups: the Graph Directory Read Credential's app registration may not read groups (Group.Read.All)"
                        : search.Reason!);
                }

                found.AddRange(search.ObjectIds.Select(id => new DirectoryObjectBySid(id, groups)));
            }
        }
        catch (Exception ex)
        {
            Drop(secretId);
            _logger.LogWarning(ex, "The Graph search by on-premises SID failed");
            return DirectoryObjectsBySidAnswer.NotAnswered("the Graph search failed");
        }

        return new DirectoryObjectsBySidAnswer(true, found);
    }

    /// <summary>
    /// One list, users or groups, filtered to <c>onPremisesSecurityIdentifier eq '{sid}'</c>, asked with the Graph client
    /// given: the object ids Graph holds under the SID. It is the one place the search is sent and its answer read, for
    /// this source's own credential and for a module that searches with its own.
    /// </summary>
    /// <returns>
    /// The ids when the list came back whole - empty when Graph holds none. Otherwise no ids and why: a status other
    /// than 200 (<c>Status</c> is then set), a list that could not be read or has a further page, an entry without an
    /// object id or under another SID. Never "none" for a search that was not answered in full. A request that fails
    /// to be made throws, as the client does.
    /// </returns>
    /// <param name="canonicalSid">The SID, canonical (<see cref="ProtectedPrincipalIdEntry.CanonicalSid"/>).</param>
    internal static async Task<(IReadOnlyList<string>? ObjectIds, HttpStatusCode? Status, string? Reason)> SearchBySidAsync(
        GraphTokenClient client, string canonicalSid, bool groups)
    {
        var kind = groups ? "groups" : "users";
        var (doc, status) = await client.GetWithStatusAsync(
            $"/{kind}?$filter=" + Uri.EscapeDataString($"onPremisesSecurityIdentifier eq '{canonicalSid}'") + "&$select=id,onPremisesSecurityIdentifier");
        if (doc is null)
            return (null, status, $"Graph answered {(int)status} for the search of {kind} by on-premises SID");

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("value", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return (null, null, $"Graph's answer to the search of {kind} by on-premises SID could not be read");
            }
            if (doc.RootElement.TryGetProperty("@odata.nextLink", out _))
                return (null, null, $"Graph's answer to the search of {kind} by on-premises SID was not whole");

            var found = new List<string>();
            foreach (var entry in list.EnumerateArray())
            {
                var id = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("id", out var idValue)
                    && idValue.ValueKind == JsonValueKind.String && Guid.TryParse(idValue.GetString(), out var parsed) && parsed != Guid.Empty
                        ? parsed.ToString("D")
                        : null;
                var held = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("onPremisesSecurityIdentifier", out var sidValue)
                    && sidValue.ValueKind == JsonValueKind.String
                        ? ProtectedPrincipalIdEntry.CanonicalSid(sidValue.GetString())
                        : null;
                if (id is null || !string.Equals(held, canonicalSid, StringComparison.Ordinal))
                    return (null, null, $"Graph answered the search of {kind} with an entry that has no object id or is under another SID");
                found.Add(id);
            }

            return (found, null, null);
        }
    }

    private async Task<OnPremisesSidAnswer> ReadUserAsync(string path, bool byName, bool group = false)
    {
        var (client, secretId, why) = await ClientAsync();
        if (client is null)
            return NotAnswered(why!);

        try
        {
            var (doc, status) = await client.GetWithStatusAsync(path);
            if (doc is null)
            {
                if (status == HttpStatusCode.Unauthorized || (status == HttpStatusCode.Forbidden && !group))
                    Drop(secretId);
                return NotAnswered(group && status == HttpStatusCode.Forbidden
                    ? "Graph answered 403 for the group: the Graph Directory Read Credential's app registration may not read groups (Group.Read.All)"
                    : $"Graph answered {(int)status} for the recipient's directory object") with
                {
                    UserNotFound = byName && status == HttpStatusCode.NotFound,
                };
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return NotAnswered("Graph's answer for the recipient's directory object could not be read");

                string? id = null;
                if (byName)
                {
                    id = doc.RootElement.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String
                        && Guid.TryParse(idValue.GetString(), out var parsed) && parsed != Guid.Empty
                            ? parsed.ToString("D")
                            : null;
                    if (id is null)
                        return NotAnswered("Graph's answer for the user carries no object id");
                }

                var upn = doc.RootElement.TryGetProperty("userPrincipalName", out var upnValue)
                    && upnValue.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(upnValue.GetString())
                        ? upnValue.GetString()!.Trim()
                        : null;

                if (!doc.RootElement.TryGetProperty("onPremisesSecurityIdentifier", out var value)
                    || value.ValueKind == JsonValueKind.Null)
                {
                    return NoneReported(doc.RootElement) with { ObjectId = id, UserPrincipalName = upn };
                }

                if (value.ValueKind != JsonValueKind.String)
                    return NotAnswered("Graph's onPremisesSecurityIdentifier for the recipient is not text");

                var text = value.GetString();
                if (string.IsNullOrWhiteSpace(text))
                    return NoneReported(doc.RootElement) with { ObjectId = id, UserPrincipalName = upn };

                var sid = ProtectedPrincipalIdEntry.CanonicalSid(text);
                if (sid is null)
                    return NotAnswered("Graph's onPremisesSecurityIdentifier for the recipient is not a SID");

                LogFirstRead(sid);
                return new OnPremisesSidAnswer(
                    OnPremisesSidOutcome.Reported, sid, ObjectId: id, Synced: SyncFlag(doc.RootElement), UserPrincipalName: upn);
            }
        }
        catch (Exception ex)
        {
            // A token that could not be had throws here (GraphTokenClient), as does a request that failed outright.
            Drop(secretId);
            _logger.LogWarning(ex, "The Graph read of an on-premises SID failed");
            return NotAnswered("the Graph read failed");
        }
    }

    private OnPremisesSidAnswer NotAnswered(string reason) => OnPremisesSidAnswer.NotAnswered(reason);

    private static OnPremisesSidAnswer NoneReported(JsonElement user) =>
        new(OnPremisesSidOutcome.NoneReported, Synced: SyncFlag(user));

    private static bool? SyncFlag(JsonElement user) =>
        !user.TryGetProperty("onPremisesSyncEnabled", out var flag)
            ? null
            : flag.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False or JsonValueKind.Null => false,
                _ => null,
            };

    /// <summary>
    /// The deploy's check list confirms the attribute is populated in this tenant from this one line: the first SID Graph
    /// reports in this process, by its domain part only - never the account's RID.
    /// </summary>
    private void LogFirstRead(string sid)
    {
        if (Interlocked.Exchange(ref _firstReadLogged, 1) != 0)
            return;

        string domain;
        try
        {
            domain = new SecurityIdentifier(sid).AccountDomainSid?.Value ?? "(not a domain account SID)";
        }
        catch (ArgumentException)
        {
            domain = "(unreadable)";
        }
        _logger.LogInformation(
            "Graph reported an on-premises SID for the first time in this process: onPremisesSecurityIdentifier is populated (domain {DomainSid})",
            domain);
    }

    private async Task<(GraphTokenClient? Client, int SecretId, string? Why)> ClientAsync()
    {
        if (!_moduleConfig.TryGetModuleConfig(ProtectedPrincipalService.ProtectedPrincipalsModuleKey, out var values))
        {
            _logger.LogWarning("The Graph Directory Read Credential (Delinea Secret ID) setting could not be read");
            return (null, 0, "the Graph Directory Read Credential setting could not be read");
        }

        if (_moduleConfig.GetSecretId(values, ProtectedPrincipalService.GraphDirectoryReadSecretConfigKey) is not { } secretId)
        {
            _logger.LogWarning(
                "The Graph Directory Read Credential (Delinea Secret ID) is not set on Admin Settings (Protected Principals): "
                + "the on-premises SID of a synced recipient cannot be read, so every synced write target is refused");
            return (null, 0, "the Graph Directory Read Credential (Delinea Secret ID) is not set");
        }

        lock (_lock)
        {
            if (_client is { } kept && kept.SecretId == secretId)
                return (kept.Client, secretId, null);
        }

        Dictionary<string, string>? fields;
        try
        {
            fields = SecretFieldsFetch is { } fetch ? await fetch(secretId) : await _delinea!.GetSecretFieldsAsync(secretId);
        }
        catch (Exception)
        {
            fields = null;
        }

        if (fields is null)
        {
            // No secret detail in the message: the Constitution forbids logging PAM responses.
            _logger.LogError("The Graph Directory Read Credential (Secret ID {SecretId}) could not be read from Secret Server", secretId);
            return (null, secretId, "the Graph Directory Read Credential could not be read from Secret Server");
        }

        var tenantId = fields.GetValueOrDefault("Tenant ID") ?? "";
        var clientId = fields.GetValueOrDefault("Application ID") ?? "";
        var clientSecret = fields.GetValueOrDefault("Client Secret") ?? "";
        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
        {
            _logger.LogError(
                "The Graph Directory Read Credential (Secret ID {SecretId}) is missing one of Tenant ID, Application ID or Client Secret", secretId);
            return (null, secretId, "the Graph Directory Read Credential's secret is missing a field");
        }

        var client = new GraphTokenClient(tenantId, clientId, clientSecret,
            HttpClientForTests is { } http ? http() : _httpClientFactory!.CreateClient("MicrosoftGraph"));
        lock (_lock)
        {
            _client = (secretId, client);
        }
        return (client, secretId, null);
    }

    private void Drop(int secretId)
    {
        lock (_lock)
        {
            if (_client is { } kept && kept.SecretId == secretId)
                _client = null;
        }
    }
}
