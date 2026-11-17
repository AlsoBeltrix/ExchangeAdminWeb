using System.Text.Json;

namespace ExchangeAdminWeb.Services;

public class MfaResetService
{
    private readonly ILogger<MfaResetService> _logger;
    private readonly GraphClientFactory _graphClients;

    public MfaResetService(ILogger<MfaResetService> logger, GraphClientFactory graphClients)
    {
        _logger = logger;
        _graphClients = graphClients;
    }

    private async Task<GraphTokenClient?> GetGraphClientAsync() => (await _graphClients.GetClientAsync("MfaReset")).Client;

    public bool IsAvailable => _graphClients.IsConfigured("MfaReset");

    public async Task<List<AuthMethod>> GetUserMethodsAsync(string userPrincipalName)
    {
        var client = await GetGraphClientAsync() ?? throw new InvalidOperationException("MFA Reset Graph credentials not available.");
        return await ReadMethodsAsync(client, userPrincipalName);
    }

    private static async Task<List<AuthMethod>> ReadMethodsAsync(GraphTokenClient client, string userPrincipalName)
    {
        var methods = new List<AuthMethod>();
        var (doc, status) = await client.GetWithStatusAsync($"/users/{Uri.EscapeDataString(userPrincipalName)}/authentication/methods");

        // A failed request must not read as "user has no methods" - that turned
        // Graph 403/404/429/5xx into a blanket-success MFA reset.
        if (doc == null)
            throw new InvalidOperationException($"Graph request for {userPrincipalName} failed: {(int)status} {status}.");

        using var _ = doc;

        foreach (var item in doc.RootElement.GetProperty("value").EnumerateArray())
        {
            var type = item.GetProperty("@odata.type").GetString() ?? "";
            var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;

            if (string.IsNullOrEmpty(id)) continue;

            var method = new AuthMethod
            {
                Id = id,
                ODataType = type,
                MethodType = ParseMethodType(type),
                Detail = ExtractDetail(item, type)
            };

            if (method.MethodType != "Password")
                methods.Add(method);
        }

        return methods;
    }

    /// <summary>
    /// Removes the user's registered methods one by one. Each delete is a write of its own, so the caller's
    /// authorization re-check is asked as the last thing awaited before each one is sent: the whole reset uses one
    /// Graph client, obtained with its access token before the first delete, so nothing is fetched between a
    /// delete's re-check and the delete.
    /// </summary>
    /// <param name="reauthorize">
    /// The caller's re-check: null while the operator may still reset, otherwise the refusal. REQUIRED: none handed
    /// over, or one that throws, refuses. A refusal before the first delete removes nothing
    /// (<see cref="MfaResetResult.RefusedBeforeAnyDelete"/>); one after it stops the reset part-way, and the result
    /// names what was removed and what was not (<see cref="MfaResetResult.StoppedPartWay"/>).
    /// </param>
    public async Task<MfaResetResult> ResetAllMethodsAsync(string userPrincipalName, Func<Task<string?>>? reauthorize)
    {
        GraphTokenClient client;
        List<AuthMethod> methods;
        try
        {
            client = await GetGraphClientAsync() ?? throw new InvalidOperationException("MFA Reset Graph credentials not available.");
            methods = await ReadMethodsAsync(client, userPrincipalName);
        }
        catch (InvalidOperationException ex)
        {
            return new MfaResetResult { Success = false, Message = $"Could not read MFA methods - nothing was reset. {ex.Message}", RemovedCount = 0 };
        }

        // Reaching here means Graph answered 200; an empty list is genuinely
        // "user has no methods", not a failed request.
        if (methods.Count == 0)
            return new MfaResetResult { Success = true, Message = "No MFA methods to remove.", RemovedCount = 0 };

        var removed = new List<AuthMethod>();
        var errors = new List<string>();
        var deletesSent = 0;

        var ordered = OrderForRemoval(methods);

        foreach (var method in ordered)
        {
            var endpoint = GetDeleteEndpoint(userPrincipalName, method);
            if (endpoint == null)
            {
                errors.Add($"{method.MethodType}: no delete endpoint");
                continue;
            }

            // The token is renewed here if it has run out, so that only the delete follows the ask.
            await client.EnsureTokenAsync();

            // Asked with the client and its token in hand, as the last thing awaited before this delete is sent: the
            // deletes before it took time, and an operator whose permission went meanwhile removes nothing more.
            if (await AuthorizationRecheck.RefusalAsync(reauthorize, _logger, "an MFA method delete") is { } refusal)
                return StoppedByTheRecheck(userPrincipalName, refusal, ordered, removed, errors, deletesSent);

            deletesSent++;
            var success = await client.DeleteAsync(endpoint);
            if (success)
            {
                removed.Add(method);
                _logger.LogInformation("Removed {Type} for {User}", method.MethodType, userPrincipalName);
            }
            else
            {
                errors.Add($"{method.MethodType}: delete failed");
                _logger.LogWarning("Failed to remove {Type} ({Id}) for {User}", method.MethodType, method.Id, userPrincipalName);
            }
        }

        return new MfaResetResult
        {
            Success = errors.Count == 0,
            Message = errors.Count == 0
                ? $"Successfully removed {removed.Count} MFA method(s). User will be prompted to re-register at next sign-in."
                : $"Removed {removed.Count} method(s). Errors: {string.Join("; ", errors)}",
            RemovedCount = removed.Count,
            TotalMethods = methods.Count,
            DeletesSent = deletesSent
        };
    }

    /// <summary>
    /// The result of a reset the authorization re-check stopped. Before any delete was sent it is the refusal itself
    /// and nothing was removed. After one it is a reset stopped part-way: never a success, and it names the methods
    /// removed and the methods left, so nobody has to work out what state the account is in.
    /// </summary>
    private MfaResetResult StoppedByTheRecheck(
        string userPrincipalName, string refusal, List<AuthMethod> ordered, List<AuthMethod> removed, List<string> errors, int deletesSent)
    {
        if (deletesSent == 0)
        {
            _logger.LogWarning("MFA reset for {User} refused by the authorization re-check before any method was removed", userPrincipalName);
            return new MfaResetResult
            {
                Success = false,
                Message = refusal,
                RemovedCount = 0,
                TotalMethods = ordered.Count,
                RecheckRefusal = refusal
            };
        }

        var removedTypes = removed.Select(m => m.MethodType).ToArray();
        var notRemovedTypes = ordered.Where(m => !removed.Contains(m)).Select(m => m.MethodType).ToArray();
        // Nothing-was-written is true only of a re-check that refused before the first delete.
        var why = refusal == AuthorizationRecheck.UnreadableNothingWritten ? AuthorizationRecheck.Unreadable : refusal;
        var message =
            $"MFA reset stopped part-way: the operator's permission to reset could no longer be confirmed ({why.TrimEnd('.')}). "
            + $"Removed {removedTypes.Length} of {ordered.Count} method(s): {(removedTypes.Length == 0 ? "none" : string.Join(", ", removedTypes))}. "
            + $"Not removed: {string.Join(", ", notRemovedTypes)}."
            + (errors.Count == 0 ? "" : $" Errors: {string.Join("; ", errors)}");

        _logger.LogWarning(
            "MFA reset for {User} stopped part-way by the authorization re-check: removed {Removed}, not removed {NotRemoved}",
            userPrincipalName, string.Join(", ", removedTypes), string.Join(", ", notRemovedTypes));

        return new MfaResetResult
        {
            Success = false,
            Message = message,
            RemovedCount = removedTypes.Length,
            TotalMethods = ordered.Count,
            DeletesSent = deletesSent,
            RecheckRefusal = refusal,
            RemovedMethodTypes = removedTypes,
            NotRemovedMethodTypes = notRemovedTypes
        };
    }

    private static List<AuthMethod> OrderForRemoval(List<AuthMethod> methods)
    {
        var order = new[] { "AlternateMobile", "Mobile", "Phone", "MicrosoftAuthenticator", "Fido2", "Email", "SoftwareOath", "TemporaryAccessPass", "WindowsHello" };
        return methods.OrderBy(m => Array.IndexOf(order, m.MethodType) is var idx && idx >= 0 ? idx : 99).ToList();
    }

    private static string? GetDeleteEndpoint(string upn, AuthMethod method)
    {
        var escaped = Uri.EscapeDataString(upn);
        return method.ODataType switch
        {
            "#microsoft.graph.phoneAuthenticationMethod" => $"/users/{escaped}/authentication/phoneMethods/{method.Id}",
            "#microsoft.graph.microsoftAuthenticatorAuthenticationMethod" => $"/users/{escaped}/authentication/microsoftAuthenticatorMethods/{method.Id}",
            "#microsoft.graph.fido2AuthenticationMethod" => $"/users/{escaped}/authentication/fido2Methods/{method.Id}",
            "#microsoft.graph.emailAuthenticationMethod" => $"/users/{escaped}/authentication/emailMethods/{method.Id}",
            "#microsoft.graph.softwareOathAuthenticationMethod" => $"/users/{escaped}/authentication/softwareOathMethods/{method.Id}",
            "#microsoft.graph.temporaryAccessPassAuthenticationMethod" => $"/users/{escaped}/authentication/temporaryAccessPassMethods/{method.Id}",
            "#microsoft.graph.windowsHelloForBusinessAuthenticationMethod" => $"/users/{escaped}/authentication/windowsHelloForBusinessMethods/{method.Id}",
            _ => null
        };
    }

    private static string ParseMethodType(string odataType) => odataType switch
    {
        "#microsoft.graph.phoneAuthenticationMethod" => "Phone",
        "#microsoft.graph.microsoftAuthenticatorAuthenticationMethod" => "MicrosoftAuthenticator",
        "#microsoft.graph.fido2AuthenticationMethod" => "Fido2",
        "#microsoft.graph.emailAuthenticationMethod" => "Email",
        "#microsoft.graph.softwareOathAuthenticationMethod" => "SoftwareOath",
        "#microsoft.graph.temporaryAccessPassAuthenticationMethod" => "TemporaryAccessPass",
        "#microsoft.graph.windowsHelloForBusinessAuthenticationMethod" => "WindowsHello",
        "#microsoft.graph.passwordAuthenticationMethod" => "Password",
        _ => odataType
    };

    private static string ExtractDetail(JsonElement item, string odataType)
    {
        if (odataType.Contains("phone") && item.TryGetProperty("phoneNumber", out var phone))
            return phone.GetString() ?? "";
        if (odataType.Contains("email") && item.TryGetProperty("emailAddress", out var email))
            return email.GetString() ?? "";
        if (odataType.Contains("microsoftAuthenticator") && item.TryGetProperty("displayName", out var display))
            return display.GetString() ?? "";
        if (odataType.Contains("fido2") && item.TryGetProperty("displayName", out var fido))
            return fido.GetString() ?? "";
        return "";
    }
}

public class AuthMethod
{
    public string Id { get; set; } = "";
    public string ODataType { get; set; } = "";
    public string MethodType { get; set; } = "";
    public string Detail { get; set; } = "";
}

public class MfaResetResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public int RemovedCount { get; set; }
    public int TotalMethods { get; set; }

    /// <summary>How many deletes had been sent to Graph when the reset ended.</summary>
    public int DeletesSent { get; set; }

    /// <summary>The refusal of the authorization re-check that stopped the reset; null when none did.</summary>
    public string? RecheckRefusal { get; set; }

    /// <summary>The re-check refused before any delete was sent: nothing was removed.</summary>
    public bool RefusedBeforeAnyDelete => RecheckRefusal is not null && DeletesSent == 0;

    /// <summary>The re-check refused after at least one delete had been sent: some methods may be gone and the rest are not.</summary>
    public bool StoppedPartWay => RecheckRefusal is not null && DeletesSent > 0;

    /// <summary>Of a reset stopped part-way, the methods removed, by type, in the order they were removed.</summary>
    public string[] RemovedMethodTypes { get; set; } = [];

    /// <summary>Of a reset stopped part-way, the methods still registered, by type: those not reached and those whose delete failed.</summary>
    public string[] NotRemovedMethodTypes { get; set; } = [];
}
