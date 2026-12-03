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

    // The client, or the refusal that names why there is none - no Secret ID, a secret the vault did not return, or one
    // short of a field - in the words every module's Graph refusal uses; logged here, since no caller logs it.
    private async Task<GraphTokenClient> GetGraphClientAsync()
    {
        var lookup = await _graphClients.GetClientAsync("MfaReset");
        try
        {
            return lookup.ClientOrThrow("MFA Reset");
        }
        catch (InvalidOperationException ex)
        {
            // Best-effort: a logging provider that throws must not replace the refusal its caller is owed.
            AuthorizationRecheck.Report(() => _logger.LogWarning("MFA Reset has no Graph client: {Cause}", ex.Message));
            throw;
        }
    }

    public bool IsAvailable => _graphClients.IsConfigured("MfaReset");

    public async Task<List<AuthMethod>> GetUserMethodsAsync(string userPrincipalName)
    {
        var client = await GetGraphClientAsync();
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
                Detail = ExtractDetail(item, type),
                PhoneType = type.Contains("phone") && item.TryGetProperty("phoneType", out var phoneType) ? phoneType.GetString() ?? "" : ""
            };

            if (method.MethodType != "Password")
                methods.Add(method);
        }

        return methods;
    }

    /// <summary>
    /// Removes the user's registered methods one by one. Each delete is a write of its own, so the caller's
    /// authorization re-check is asked as the last thing awaited before each one is sent: the whole reset uses one
    /// Graph client, and each delete is sent with an access token taken from it before that delete's re-check, so
    /// nothing is fetched between a delete's re-check and the delete. A failure once a delete has been sent - no answer to a delete, or a sign-in
    /// that cannot be renewed between deletes - does not escape: it ends the reset as the same part-way result, with
    /// the cause, and a delete nothing answered is listed as outcome unknown. So is one Graph answered with a server
    /// or gateway error, a timeout, or a success that does not confirm it (only 204 and 200 do), after which the reset
    /// goes on to the next method; a reset with any method of
    /// unknown outcome is one that could not be confirmed (<see cref="MfaResetResult.OutcomeUnknown"/>).
    /// </summary>
    /// <param name="authority">
    /// Everything the reset was allowed on, from the page that holds the operator. REQUIRED: none handed over, or one
    /// that throws, refuses. A refusal before the first delete removes nothing
    /// (<see cref="MfaResetResult.RefusedBeforeAnyDelete"/>); one after it stops the reset part-way, and the result
    /// names what was removed and what was not (<see cref="MfaResetResult.StoppedPartWay"/>).
    /// </param>
    public async Task<MfaResetResult> ResetAllMethodsAsync(string userPrincipalName, WriteAuthority? authority)
    {
        // The servicer note of the ask under which the last delete was issued, taken as it is issued: what a later ask
        // decides, or a revocation found at the next issue, does not change the grant a delete already sent went under.
        var issuedUnder = new System.Runtime.CompilerServices.StrongBox<string?>();
        var result = await ResetAsync(userPrincipalName, authority, issuedUnder);
        result.ServicedNote = issuedUnder.Value;
        return result;
    }

    private async Task<MfaResetResult> ResetAsync(
        string userPrincipalName, WriteAuthority? authority, System.Runtime.CompilerServices.StrongBox<string?> issuedUnder)
    {
        GraphTokenClient client;
        List<AuthMethod> methods;
        try
        {
            client = await GetGraphClientAsync();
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

        var ordered = OrderForRemoval(methods);

        // What became of each method, in the order they are tried. One of a kind with no delete endpoint is that from
        // the start, wherever the reset ends; any other the reset never reaches stays never attempted.
        var outcomes = ordered
            .Select(m => new MfaMethodOutcome(NameOf(m),
                GetDeleteEndpoint(userPrincipalName, m) is null ? MfaMethodFate.CannotDelete : MfaMethodFate.NotAttempted,
                Type: m.MethodType))
            .ToArray();
        var deletesSent = 0;

        for (var i = 0; i < ordered.Count; i++)
        {
            var method = ordered[i];
            var endpoint = GetDeleteEndpoint(userPrincipalName, method);
            if (endpoint == null)
                continue;

            // The token this delete is sent with is taken here, before the ask - renewed if it has run out - so that
            // only the delete follows the ask and nothing is fetched in between. A renewal that fails once deletes
            // have been sent ends the reset where it stands: nothing was sent for this method.
            GraphTokenClient.TokenInHand token;
            try
            {
                token = await client.TakeTokenAsync();
            }
            catch (Exception ex) when (deletesSent > 0)
            {
                return StoppedByAFailure(userPrincipalName,
                    $"the Graph sign-in could not be renewed before the delete of {outcomes[i].Method}", ex, outcomes, deletesSent);
            }

            // Asked with the client and its token in hand, as the last thing awaited before this delete is sent: the
            // deletes before it took time, and an operator whose permission went meanwhile removes nothing more.
            // Built in full before the ask, so all that follows the last check is handing it over.
            var request = client.PrepareDelete(endpoint, token);
            SentWrite<(bool Ok, System.Net.HttpStatusCode StatusCode, string? SafeError)> sent;
            try
            {
                sent = await AuthorizationRecheck.SendAsync(authority, _logger, "an MFA method delete", () =>
                {
                    deletesSent++;
                    issuedUnder.Value = authority?.ServicedNote;
                    return request.SendAsync();
                });
            }
            catch (Exception ex)
            {
                // Sent with the token in hand, so what throws here is the delete itself and never a sign-in. No answer
                // came back to a delete that may have reached Graph: whether the method is gone is not known, and it
                // must not be said to be still registered. The reset ends here; the rest were not tried.
                outcomes[i] = outcomes[i] with { Fate = MfaMethodFate.OutcomeUnknown };
                return StoppedByAFailure(userPrincipalName,
                    $"no answer came back to the delete of {outcomes[i].Method}", ex, outcomes, deletesSent);
            }

            if (sent.Refusal is { } refusal)
                return StoppedByTheRecheck(userPrincipalName, refusal, outcomes, deletesSent);

            var (answeredWithASuccess, status, graphError) = sent.Result;
            if (answeredWithASuccess && GraphTokenClient.ConfirmsTheChange(status))
            {
                outcomes[i] = outcomes[i] with { Fate = MfaMethodFate.Removed };
                AuthorizationRecheck.Report(() => _logger.LogInformation("Removed {Type} for {User}", method.MethodType, userPrincipalName));
            }
            else
            {
                // A 404 is Graph saying the method was not there to delete. A success that does not confirm the delete
                // (202 Accepted among them), a server or gateway error, or a timeout, does not say whether the delete was
                // applied. Anything else is Graph refusing to delete it.
                var answer = $"{(int)status} {status}";
                outcomes[i] = status == System.Net.HttpStatusCode.NotFound
                    ? outcomes[i] with { Fate = MfaMethodFate.AlreadyGone }
                    : answeredWithASuccess || GraphTokenClient.LeavesTheOutcomeUnknown(status)
                        ? outcomes[i] with { Fate = MfaMethodFate.OutcomeUnknown, Answer = answer }
                        : outcomes[i] with { Fate = MfaMethodFate.RefusedByGraph, Answer = answer };
                AuthorizationRecheck.Report(() => _logger.LogWarning(
                    "The delete of {Type} ({Id}) for {User} did not confirm a removal: {Status} {GraphError}",
                    method.MethodType, method.Id, userPrincipalName, (int)status, graphError));
            }
        }

        if (outcomes.All(o => o.Fate == MfaMethodFate.Removed))
        {
            return new MfaResetResult
            {
                Success = true,
                Message = $"Successfully removed {outcomes.Length} MFA method(s). User will be prompted to re-register at next sign-in.",
                RemovedCount = outcomes.Length,
                TotalMethods = outcomes.Length,
                DeletesSent = deletesSent,
                Methods = outcomes
            };
        }

        // A method whose delete was sent and whose outcome is not known may be gone: the reset is not said to have left
        // it, only that it could not be confirmed.
        return NotEveryMethodRemoved(userPrincipalName,
            outcomes.Any(o => o.Fate == MfaMethodFate.OutcomeUnknown)
                ? "MFA reset could not be confirmed."
                : "MFA reset finished without removing every method.",
            outcomes, deletesSent);
    }

    /// <summary>
    /// The result of a reset the authorization re-check stopped. Before any delete was sent it is the refusal itself
    /// and nothing was removed. After one it is a reset stopped part-way: never a success, and it says what became
    /// of every method, so nobody has to work out what state the account is in.
    /// </summary>
    private MfaResetResult StoppedByTheRecheck(string userPrincipalName, WriteRefusal refusal, MfaMethodOutcome[] outcomes, int deletesSent)
    {
        if (deletesSent == 0)
        {
            AuthorizationRecheck.Report(() => _logger.LogWarning(
                "MFA reset for {User} refused by the authorization re-check before any method was removed", userPrincipalName));
            return new MfaResetResult
            {
                Success = false,
                Message = refusal.Message,
                RemovedCount = 0,
                TotalMethods = outcomes.Length,
                RecheckRefusal = refusal
            };
        }

        // Nothing-was-written is true only of a re-check that refused before the first delete.
        var why = refusal.CouldNotBeMade ? AuthorizationRecheck.Unreadable : refusal.Message;
        return NotEveryMethodRemoved(userPrincipalName,
            $"MFA reset stopped part-way: the operator's permission to reset could no longer be confirmed ({why.TrimEnd('.')}).",
            outcomes, deletesSent, refusal);
    }

    /// <summary>
    /// The result of a reset a failure stopped after at least one delete had been sent: the same part-way result a
    /// refused re-check gives, opening with <paramref name="what"/> failed and why.
    /// </summary>
    private MfaResetResult StoppedByAFailure(
        string userPrincipalName, string what, Exception failure, MfaMethodOutcome[] outcomes, int deletesSent)
    {
        AuthorizationRecheck.Report(() => _logger.LogError(failure, "MFA reset for {User} stopped part-way: {What}", userPrincipalName, what));
        return NotEveryMethodRemoved(userPrincipalName,
            $"MFA reset stopped part-way: {what} ({failure.Message.TrimEnd('.')}).", outcomes, deletesSent);
    }

    /// <summary>What a reset with a method of unknown outcome says of itself, after how it ended.</summary>
    internal const string CouldNotBeConfirmed =
        "Whether the reset removed every method it sent a delete for could not be confirmed - "
        + "list the user's methods again to see which are still registered.";

    /// <summary>
    /// The result of a reset that left at least one method not removed, however it ended: never a success. Its message
    /// opens with <paramref name="how"/> it ended and then says what became of every method, each group apart. Where
    /// what became of a method is not known, it says so first: such a reset is one that could not be confirmed, not
    /// one that failed.
    /// </summary>
    private MfaResetResult NotEveryMethodRemoved(
        string userPrincipalName, string how, MfaMethodOutcome[] outcomes, int deletesSent, WriteRefusal? recheckRefusal = null)
    {
        var unknown = outcomes.Any(o => o.Fate == MfaMethodFate.OutcomeUnknown);
        var message = unknown
            ? $"{how} {CouldNotBeConfirmed} {Describe(outcomes)}"
            : $"{how} {Describe(outcomes)}";
        // Logged as what the reset came to: one with a delete that may have landed could not be confirmed.
        var outcome = unknown ? MfaResetOutcome.CouldNotBeConfirmed : MfaResetOutcome.NotRemoved;
        AuthorizationRecheck.Report(() => _logger.LogWarning("MFA reset for {User} ended {Outcome}: {Result}", userPrincipalName, outcome, message));

        return new MfaResetResult
        {
            Success = false,
            Message = message,
            RemovedCount = outcomes.Count(o => o.Fate == MfaMethodFate.Removed),
            TotalMethods = outcomes.Length,
            DeletesSent = deletesSent,
            RecheckRefusal = recheckRefusal,
            Methods = outcomes
        };
    }

    /// <summary>
    /// What became of every method, each group in its own sentence: removed, outcome unknown, never attempted, refused
    /// by Graph (with its answer), already gone, and not deletable here. A group nothing fell into is left out; removed
    /// is always said.
    /// </summary>
    internal static string Describe(IReadOnlyList<MfaMethodOutcome> outcomes)
    {
        string[] Of(MfaMethodFate fate) => outcomes.Where(o => o.Fate == fate).Select(o => o.Method).ToArray();

        var removed = Of(MfaMethodFate.Removed);
        var said = new List<string>
        {
            $"Confirmed removals: {removed.Length} of {outcomes.Count} method(s): {(removed.Length == 0 ? "none" : string.Join(", ", removed))}.",
        };

        void Say(string heading, string[] methods)
        {
            if (methods.Length > 0)
                said.Add($"{heading}: {string.Join(", ", methods)}.");
        }

        // Two ways a delete's outcome is not known, each said as what it was: nothing came back, or what came back
        // does not say.
        Say("Outcome unknown - no answer came back to its delete, so it may or may not have been removed",
            outcomes.Where(o => o.Fate == MfaMethodFate.OutcomeUnknown && o.Answer is null).Select(o => o.Method).ToArray());
        Say("Outcome unknown - Graph's answer to its delete does not say whether it was applied, so it may or may not have been removed",
            outcomes.Where(o => o.Fate == MfaMethodFate.OutcomeUnknown && o.Answer is not null).Select(o => $"{o.Method} ({o.Answer})").ToArray());
        Say("Never attempted", Of(MfaMethodFate.NotAttempted));
        Say("Refused by Graph", outcomes.Where(o => o.Fate == MfaMethodFate.RefusedByGraph).Select(o => $"{o.Method} ({o.Answer})").ToArray());
        Say("Already gone when its delete was sent (Graph answered 404 Not Found)", Of(MfaMethodFate.AlreadyGone));
        Say("Cannot be deleted here (no delete endpoint for this kind of method)", Of(MfaMethodFate.CannotDelete));
        return string.Join(" ", said);
    }

    /// <summary>
    /// What a method is called in a result, an audit row and a mail: its type, for a phone the kind of phone as Graph
    /// names it, and its Graph id. Never <see cref="AuthMethod.Detail"/> - a phone number, a mail address or a device
    /// name stays on the page that listed it.
    /// </summary>
    internal static string NameOf(AuthMethod method) =>
        method.PhoneType.Length == 0 ? $"{method.MethodType} (id {method.Id})" : $"{method.MethodType} ({method.PhoneType}, id {method.Id})";

    // The order the methods are removed in: phones first, and among phones the alternate mobile before the mobile. A
    // user cannot have an alternate mobile number without a mobile one, so a mobile whose alternate is still there
    // is not one Graph can delete. Every phone method is a "Phone" here; which phone it is, is its phoneType.
    private static readonly string[] RemovalOrder =
        ["Phone", "MicrosoftAuthenticator", "Fido2", "Email", "SoftwareOath", "TemporaryAccessPass", "WindowsHello"];

    private static readonly string[] PhoneRemovalOrder = ["alternateMobile", "mobile", "office"];

    internal static List<AuthMethod> OrderForRemoval(List<AuthMethod> methods) =>
        methods
            .OrderBy(m => Array.IndexOf(RemovalOrder, m.MethodType) is var idx && idx >= 0 ? idx : 99)
            .ThenBy(m => Array.FindIndex(PhoneRemovalOrder, kind => string.Equals(kind, m.PhoneType, StringComparison.OrdinalIgnoreCase))
                is var kindIdx && kindIdx >= 0 ? kindIdx : 99)
            .ToList();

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

    /// <summary>For a phone method, the kind of phone as Graph names it (mobile, alternateMobile, office); otherwise empty.</summary>
    public string PhoneType { get; set; } = "";
}

public class MfaResetResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public int RemovedCount { get; set; }
    public int TotalMethods { get; set; }

    /// <summary>How many deletes had been sent to Graph when the reset ended.</summary>
    public int DeletesSent { get; set; }

    /// <summary>
    /// The servicer note of the grant under which the last delete was issued: who could service the protected user when
    /// that delete was sent. Null for a user who is not protected, and when no delete was sent.
    /// </summary>
    public string? ServicedNote { get; set; }

    /// <summary>The refusal of the authorization re-check that stopped the reset; null when none did.</summary>
    public WriteRefusal? RecheckRefusal { get; set; }

    /// <summary>The re-check refused before any delete was sent: nothing was removed.</summary>
    public bool RefusedBeforeAnyDelete => RecheckRefusal is not null && DeletesSent == 0;

    /// <summary>The re-check refused after at least one delete had been sent: some methods may be gone and the rest are not.</summary>
    public bool StoppedPartWay => RecheckRefusal is not null && DeletesSent > 0;

    /// <summary>The reset reached its deletes and did not remove every method, however it ended.</summary>
    public bool LeftMethodsBehind => !Success && Methods.Count > 0;

    /// <summary>
    /// What became of at least one method is not known: its delete was sent, and nothing came back that says whether
    /// it was applied. The reset is then one that could not be confirmed - not one that failed - and is filed and told
    /// as that.
    /// </summary>
    public bool OutcomeUnknown => Methods.Any(method => method.Fate == MfaMethodFate.OutcomeUnknown);

    /// <summary>
    /// The one outcome the page's banner, the audit record and the administrators' mail are all told from: every
    /// method removed, not every method removed, or could not be confirmed.
    /// </summary>
    public MfaResetOutcome Outcome =>
        Success ? MfaResetOutcome.Removed : OutcomeUnknown ? MfaResetOutcome.CouldNotBeConfirmed : MfaResetOutcome.NotRemoved;

    /// <summary>
    /// What became of each method, in the order the reset tried them. Empty when the reset never reached its
    /// deletes: the methods could not be read, there were none, or the re-check refused before the first.
    /// </summary>
    public IReadOnlyList<MfaMethodOutcome> Methods { get; set; } = [];

    /// <summary>The methods that ended as <paramref name="fate"/>, in the order tried; one Graph refused carries Graph's answer.</summary>
    public string[] MethodsThat(MfaMethodFate fate) => Methods
        .Where(method => method.Fate == fate)
        .Select(method => method.Answer is null ? method.Method : $"{method.Method} ({method.Answer})")
        .ToArray();
}

/// <summary>What a reset came to, as a whole.</summary>
public enum MfaResetOutcome
{
    /// <summary>Every method was removed, or there was none to remove.</summary>
    Removed,

    /// <summary>At least one method is known still to be registered, or was never attempted.</summary>
    NotRemoved,

    /// <summary>A delete was sent and nothing says whether it was applied: whether every method is gone is not known.</summary>
    CouldNotBeConfirmed,
}

/// <summary>What became of one method in a reset.</summary>
public enum MfaMethodFate
{
    /// <summary>The reset ended before it reached the method: no delete was sent for it.</summary>
    NotAttempted,

    /// <summary>Graph answered that it deleted the method.</summary>
    Removed,

    /// <summary>Graph answered 404 Not Found: the method was not there to delete.</summary>
    AlreadyGone,

    /// <summary>Graph refused the delete: the method is still registered.</summary>
    RefusedByGraph,

    /// <summary>
    /// The delete was sent and nothing says whether it was applied - no answer came back, or the answer was a server
    /// or gateway error, a timeout, or a success that does not confirm it: the method may or may not have been removed.
    /// </summary>
    OutcomeUnknown,

    /// <summary>This kind of method has no delete endpoint here: no delete was sent for it.</summary>
    CannotDelete,
}

/// <summary>One method of a reset and what became of it.</summary>
/// <param name="Method">What the method is called in the result, the audit row and the mail.</param>
/// <param name="Answer">Graph's answer when it did not delete the method, as "status-code status"; otherwise null.</param>
/// <param name="Type">The method's type, as the audit row's methodTypes names it.</param>
public sealed record MfaMethodOutcome(string Method, MfaMethodFate Fate, string? Answer = null, string Type = "");
