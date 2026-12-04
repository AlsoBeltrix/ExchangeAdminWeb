using ExchangeAdminWeb.Modules;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Security.Claims;
using CsvHelper;
using CsvHelper.Configuration;

namespace ExchangeAdminWeb.Services;

public sealed record LicensePreviewRow(
    string InputIdentity,
    ResolvedDirectoryPrincipal? Principal,
    string? CurrentValue,
    string ProposedValue,
    string? Error);

public sealed record LicensePreviewResult(
    bool Success,
    string? Error,
    string LicenseType,
    List<LicensePreviewRow> Rows);

public sealed record LicenseApplyRow(
    string InputIdentity,
    string? UserPrincipalName,
    string Status,
    string? PreviousValue,
    string? NewValue,
    string? Error)
{
    /// <summary>
    /// The servicer note of a protected account written by an authorised servicer: the note of the grant that held at the
    /// ask before the write, or for a row that ended before it, the first check's. Null for a row an authorization refusal
    /// stopped, and for an account that is not protected.
    /// </summary>
    public string? ServicedNote { get; init; }

    /// <summary>The authorization refusal that stopped this row before its write was sent; null for every other row.</summary>
    public WriteRefusal? Refusal { get; init; }
}

public sealed record LicenseBulkResult(
    bool Success,
    string? Error,
    int TotalRows,
    int Succeeded,
    int Unchanged,
    int Protected,
    int Failed,
    List<LicenseApplyRow> Rows)
{
    /// <summary>
    /// The refusal of the operator's own permission that stopped the run, the rows after it not attempted; null when none
    /// did. A protected account's refusal stops only its own row.
    /// </summary>
    public WriteRefusal? StoppedBy { get; init; }

    /// <summary>The run was stopped by <see cref="StoppedBy"/> before any account's write was sent: nothing was written.</summary>
    public bool StoppedBeforeAnyWrite { get; init; }

    /// <summary>Accounts whose write was sent and whose outcome is not known: counted apart from <see cref="Failed"/>.</summary>
    public int NotConfirmed { get; init; }

    /// <summary>
    /// The run is not a success and every account not done is one whose outcome is not known: recorded Undetermined and
    /// mailed as an outcome not known, never as failed.
    /// </summary>
    public bool OutcomeUnknown { get; init; }
}

public class LicensingUpdatesService
{
    private readonly ModuleCredentialService _moduleCredentials;
    private readonly ModuleConfigService _moduleConfig;
    private readonly ProtectedPrincipalService _protectedPrincipalService;
    private readonly ProtectedPrincipalServicerService _servicers;

    /// <summary>Module id for the servicer grant. Must match the catalog descriptor.</summary>
    private const string ServicerModuleId = "LicensingUpdates";
    private readonly OperationTraceService _operationTrace;
    private readonly AuditService _audit;
    private readonly ILogger<LicensingUpdatesService> _logger;
    private static readonly SemaphoreSlim _adThrottle = new(2, 2);

    private const string TargetAttribute = "extensionAttribute11";

    /// <summary>What the re-check before each account's write is named in the log.</summary>
    private const string WriteName = "a licence attribute write";

    /// <summary>The refusal of a protected account the operator may not service, in the first check's own words.</summary>
    private const string ProtectedRefusal = "Protected principal.";

    internal const string RefusedStatus = "Refused";
    internal const string NotConfirmedStatus = "NotConfirmed";
    internal const string NotAttemptedStatus = "NotAttempted";

    internal const string NotAttemptedAfterRefusal = "Not attempted - the run stopped at a refusal of your permission.";

    /// <summary>The refusal of an account that, read again by its objectGUID before the write, is not where its protection check was made.</summary>
    internal static readonly string ChangedSinceChecked = GroupManagementService.ChangedSinceChecked("account", then: null);

    internal const string NoObjectGuid =
        "The account's objectGUID was not read, so the account to write cannot be established. Nothing was written.";

    private static readonly HashSet<string> HeaderIndicators = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "name", "email", "sam", "upn", "identity", "userprincipalname", "samaccountname", "mail"
    };

    public LicensingUpdatesService(
        ModuleCredentialService moduleCredentials,
        ModuleConfigService moduleConfig,
        ProtectedPrincipalService protectedPrincipalService,
        ProtectedPrincipalServicerService servicers,
        OperationTraceService operationTrace,
        AuditService audit,
        ILogger<LicensingUpdatesService> logger)
    {
        _moduleCredentials = moduleCredentials;
        _moduleConfig = moduleConfig;
        _protectedPrincipalService = protectedPrincipalService;
        _servicers = servicers;
        _operationTrace = operationTrace;
        _audit = audit;
        _logger = logger;
    }

    public string[] GetAllowedLicenseTypes()
    {
        var configured = _moduleConfig.GetValue("LicensingUpdates", "AllowedLicenseTypes");
        var raw = string.IsNullOrWhiteSpace(configured) ? ModuleCatalog.DefaultValue("LicensingUpdates", "AllowedLicenseTypes") : configured;
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public async Task<LicensePreviewResult> PreviewCsvAsync(Stream csvStream, string fileName, string licenseType, string performedBy, string ip)
    {
        var allowedTypes = GetAllowedLicenseTypes();
        if (!allowedTypes.Contains(licenseType, StringComparer.OrdinalIgnoreCase))
            return new(false, $"Invalid license type '{licenseType}'. Allowed: {string.Join(", ", allowedTypes)}", licenseType, []);

        var creds = await _moduleCredentials.GetCredentialsAsync("LicensingUpdates", "licensing preview");
        if (creds == null)
            return new(false, $"AD credentials unavailable. Configure the module's {_moduleConfig?.SecretIdFieldName("Delinea Secret ID") ?? "Delinea Secret ID"}.", licenseType, []);

        var identities = await ParseCsvAsync(csvStream);
        if (identities.Count == 0)
            return new(false, "CSV contains no valid user rows.", licenseType, []);

        _operationTrace.Step("LicensingPreviewStarted", details: new Dictionary<string, object?>
        {
            ["fileName"] = fileName,
            ["licenseType"] = licenseType,
            ["rowCount"] = identities.Count
        });

        var rows = new List<LicensePreviewRow>();

        if (!await _adThrottle.WaitAsync(TimeSpan.FromMinutes(2)))
            return new(false, "AD service is busy. Please try again.", licenseType, []);

        try
        {
            rows = await Task.Run(() => ResolveUsers(identities, licenseType, creds.Value));
        }
        finally
        {
            _adThrottle.Release();
        }

        _operationTrace.Step("LicensingPreviewCompleted", details: new Dictionary<string, object?>
        {
            ["resolved"] = rows.Count(r => r.Principal != null),
            ["errors"] = rows.Count(r => r.Error != null)
        });

        return new(true, null, licenseType, rows);
    }

    /// <param name="actingUser">
    /// REQUIRED and not defaulted: the servicer decision needs a real principal, and a default
    /// would silently make every caller that forgot it unable to service - or invite an ambient
    /// lookup, which attributes a bypass to whoever is on the thread. Null refuses.
    /// </param>
    /// <param name="permission">
    /// What each account's write needs of its operator, from the page that holds the operator: asked again, with a
    /// protected account's servicer grant, as the last thing awaited before that account's write. None refuses.
    /// </param>
    public virtual async Task<LicenseBulkResult> ApplyCsvAsync(LicensePreviewResult preview, string ticket, string performedBy, string ip, ClaimsPrincipal? actingUser,
        WritePermission? permission = null)
    {
        var creds = await GetApplyCredentialsAsync();
        if (creds == null)
            return new(false, "AD credentials unavailable.", 0, 0, 0, 0, 0, []);

        var applyRows = preview.Rows.Where(r => r.Principal != null && r.Error == null).ToList();
        if (applyRows.Count == 0)
            return new(true, "No valid rows to apply.", preview.Rows.Count, 0, 0, 0, preview.Rows.Count(r => r.Error != null), []);

        using var scope = _operationTrace.BeginOperation(
            module: "LicensingUpdates",
            action: "BulkApply",
            actor: performedBy,
            ipAddress: ip,
            target: $"{applyRows.Count} users",
            ticket: ticket);

        var (protectionResults, servicedNotes, _, servicerUnreadable) =
            await EvaluateProtectionAsync(applyRows, actingUser);

        if (!await _adThrottle.WaitAsync(TimeSpan.FromMinutes(2)))
            return new(false, "AD service is busy.", 0, 0, 0, 0, 0, []);

        ApplyRun run;
        try
        {
            run = await ApplyChangesAsync(applyRows, preview.LicenseType, creds.Value, protectionResults, servicedNotes, servicerUnreadable, permission);
        }
        finally
        {
            _adThrottle.Release();
        }

        var results = run.Rows;
        var succeeded = results.Count(r => r.Status == "Success");
        var unchanged = results.Count(r => r.Status == "Unchanged");
        var protectedCount = results.Count(r => r.Status == "Protected");
        var checkFailedCount = results.Count(r => r.Status == "CheckFailed");
        // Every row that is not done fails the run: an error, a refusal of the operator's permission and the rows it left
        // not attempted - and a write whose outcome is not known, counted apart.
        var failed = results.Count(r => r.Status is "Error" or RefusedStatus or NotAttemptedStatus);
        var notConfirmed = results.Count(r => r.Status == NotConfirmedStatus);

        foreach (var row in results)
        {
            try
            {
                // A serviced override succeeds, so it cannot ride errorDetail - that field is
                // written as null on success and the record of who permitted it would vanish.
                // An authorization refusal is recorded by what refused, that nothing was attempted and whether it was
                // found at the re-check; a row not attempted says nothing was attempted.
                var extra = row.Refusal?.Extra()
                    ?? (row.Status == NotAttemptedStatus
                        ? new Dictionary<string, object?> { ["mutationAttempted"] = false }
                        : ProtectedPrincipalServicing.Extra(row.ServicedNote));
                // An updated row whose write reported an error keeps that diagnostic: the error field is not written on success.
                if (row.Status == "Success" && row.Error is not null)
                    (extra ??= [])["writeDiagnostic"] = row.Error;

                _audit.LogModuleAction(performedBy, ip, "LicensingUpdates_Update",
                    "LicensingUpdates",
                    $"{row.UserPrincipalName ?? row.InputIdentity} [{row.Status}] {row.PreviousValue ?? "(empty)"} -> {row.NewValue ?? "(empty)"}",
                    row.Status == "Success" || row.Status == "Unchanged",
                    ticketNumber: ticket,
                    errorDetail: row.Refusal?.Recorded ?? row.Error,
                    extra: extra,
                    filedAs: row.Status == NotConfirmedStatus ? AuditResult.Undetermined : null);
            }
            catch (Exception auditEx)
            {
                _logger.LogError(auditEx, "Audit write failed for {User} - AD writes already committed", row.InputIdentity);
            }
        }

        // A protected account refused at the ask before its write - its servicer grant gone - wrote nothing: the run goes on
        // to the next account, but is no success.
        var refusedAtTheSend = results.Count(r => r.Status == "Protected" && r.Refusal is not null);
        var overallSuccess = checkFailedCount == 0 && failed == 0 && refusedAtTheSend == 0 && notConfirmed == 0;
        // Every account not done is one whose outcome is not known: an outcome not known, never a failure.
        var outcomeUnknown = !overallSuccess && notConfirmed > 0 && checkFailedCount == 0 && failed == 0 && refusedAtTheSend == 0;
        scope.Complete(overallSuccess ? AuditResult.Success : outcomeUnknown ? AuditResult.Undetermined : AuditResult.Failed, !overallSuccess
            ? $"{checkFailedCount} check failures, {failed} errors, {notConfirmed} not confirmed, {refusedAtTheSend} refused before the write"
            : null);

        string? error;
        if (run.StoppedBy is { } stoppedBy)
        {
            // Refused before any account's write was sent: the refusal itself. After one was sent, never "nothing was
            // written": what was updated, the account it stopped at - refused, so not written - and those after it, which
            // were not attempted.
            error = run.StoppedBeforeAnyWrite
                ? stoppedBy.Message
                : $"Stopped part-way: your permission to update licences could no longer be confirmed " +
                  $"({(stoppedBy.CouldNotBeMade ? AuthorizationRecheck.Unreadable : stoppedBy.Message)}). " +
                  $"{succeeded} of {preview.Rows.Count} account(s) updated" +
                  $"{(notConfirmed > 0 ? $", {notConfirmed} not confirmed" : "")}; 1 refused, " +
                  $"{results.Count(r => r.Status == NotAttemptedStatus)} not attempted - see the results table.";
        }
        else
        {
            error = checkFailedCount > 0 ? "Protection system unavailable for some targets."
                : failed > 0 && notConfirmed > 0 ? $"{failed} row(s) failed and {notConfirmed} could not be confirmed - see the results table."
                : failed > 0 ? $"{failed} row(s) failed."
                : refusedAtTheSend > 0 && notConfirmed > 0 ? $"{refusedAtTheSend} protected account(s) refused before the write and {notConfirmed} could not be confirmed - see the results table."
                : notConfirmed > 0 ? $"{notConfirmed} account(s) could not be confirmed: the write was sent and the read-back did not show the value - see the results table."
                : refusedAtTheSend > 0 ? $"{refusedAtTheSend} protected account(s) refused before the write: nothing was written to them - see the results table."
                : null;
        }

        return new(overallSuccess, error,
            preview.Rows.Count, succeeded, unchanged, protectedCount + checkFailedCount, failed, results)
        {
            StoppedBy = run.StoppedBy,
            StoppedBeforeAnyWrite = run.StoppedBeforeAnyWrite,
            NotConfirmed = notConfirmed,
            OutcomeUnknown = outcomeUnknown,
        };
    }

    /// <summary>The module's directory credential for the apply. Internal virtual as a TEST SEAM.</summary>
    internal virtual Task<(string username, string password, string domain)?> GetApplyCredentialsAsync() =>
        _moduleCredentials.GetCredentialsAsync("LicensingUpdates", "licensing apply");

    /// <summary>The apply's directory session. Internal virtual as a TEST SEAM, so a test hands it a stand-in directory.</summary>
    internal virtual Runspace CreateDirectoryRunspace() => DirectorySessionPool.DefaultRunspace();

    /// <summary>What an apply came to: each row's result, and the refusal of the operator's permission that stopped it, if one did.</summary>
    internal sealed record ApplyRun(List<LicenseApplyRow> Rows, WriteRefusal? StoppedBy, bool StoppedBeforeAnyWrite);

    private List<LicensePreviewRow> ResolveUsers(List<string> identities, string licenseType, (string username, string password, string domain) creds)
    {
        using var runspace = DirectorySessionPool.DefaultRunspace();
        runspace.Open();
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        return ResolveUsers(ps, identities, licenseType, creds);
    }

    /// <remarks>
    /// Internal as a TEST SEAM (psl-2): the resolve sequence on a caller-supplied PowerShell, so it
    /// runs against local stand-in functions without a directory. The overload above owns the
    /// runspace.
    /// </remarks>
    internal List<LicensePreviewRow> ResolveUsers(PowerShell ps, List<string> identities, string licenseType, (string username, string password, string domain) creds)
    {
        var rows = new List<LicensePreviewRow>();

        ActiveDirectoryModuleImport.Import(ps);

        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);

        foreach (var identity in identities)
        {
            try
            {
                var escaped = ProtectedPrincipalService.EscapeLdapFilter(identity);
                var filter = $"(|(userPrincipalName={escaped})(mail={escaped})(sAMAccountName={escaped}))";

                ps.AddCommand("Get-ADUser")
                  .AddParameter("LDAPFilter", filter)
                  .AddParameter("Properties", new[] { "DisplayName", "UserPrincipalName", "SamAccountName", "mail", "DistinguishedName", "ObjectGUID", "objectSid", TargetAttribute })
                  .AddParameter("Credential", credential)
                  .AddParameter("ErrorAction", "Stop");
                var users = ps.Invoke();
                ps.Commands.Clear();

                if (users.Count == 0)
                {
                    rows.Add(new(identity, null, null, licenseType, "User not found."));
                    continue;
                }
                if (users.Count > 1)
                {
                    rows.Add(new(identity, null, null, licenseType, $"Ambiguous: matches {users.Count} users."));
                    continue;
                }

                var adUser = users[0];
                var principal = new ResolvedDirectoryPrincipal(
                    Source: "OnPremAD",
                    DisplayName: adUser.Properties["DisplayName"]?.Value?.ToString() ?? adUser.Properties["Name"]?.Value?.ToString() ?? identity,
                    UserPrincipalName: adUser.Properties["UserPrincipalName"]?.Value?.ToString() ?? "",
                    SamAccountName: adUser.Properties["SamAccountName"]?.Value?.ToString(),
                    PrimarySmtpAddress: adUser.Properties["mail"]?.Value?.ToString(),
                    DistinguishedName: adUser.Properties["DistinguishedName"]?.Value?.ToString(),
                    ObjectGuid: adUser.Properties["ObjectGUID"]?.Value?.ToString(),
                    EntraObjectId: null,
                    ObjectSid: ProtectedPrincipalService.ObjectSidOf(adUser));

                var currentValue = adUser.Properties[TargetAttribute]?.Value?.ToString();
                rows.Add(new(identity, principal, currentValue, licenseType, null));
            }
            catch (Exception ex)
            {
                ps.Commands.Clear();
                rows.Add(new(identity, null, null, licenseType, ex.Message));
                _logger.LogWarning(ex, "Failed to resolve {Identity} for licensing preview", identity);
            }
            finally
            {
                // Commands.Clear() leaves error records behind; no row inherits another's records.
                ps.Streams.Error.Clear();
            }
        }

        return rows;
    }

    private async Task<ApplyRun> ApplyChangesAsync(
        List<LicensePreviewRow> rows, string licenseType,
        (string username, string password, string domain) creds,
        Dictionary<string, ProtectedPrincipalResult> protectionResults,
        Dictionary<string, string> servicedNotes, IReadOnlySet<string> servicerUnreadable, WritePermission? permission)
    {
        using var runspace = CreateDirectoryRunspace();
        await Task.Run(runspace.Open);
        using var ps = PowerShell.Create();
        ps.Runspace = runspace;

        return await ApplyChangesAsync(ps, rows, licenseType, creds, protectionResults, servicedNotes, servicerUnreadable, permission);
    }

    /// <remarks>
    /// Internal as a TEST SEAM (psl-2): the apply sequence on a caller-supplied PowerShell, so it
    /// runs against local stand-in functions without a directory. The overload above owns the
    /// runspace; the protection results and servicer notes are decided before either is called.
    /// Each account is written in two halves on the pool, the throttle held across both by the caller: the first
    /// locates a writable domain controller of the account's own domain, re-reads the account there and builds the
    /// write, addressed by its objectGUID; between them the operator's authorization is asked once more, as the last
    /// thing awaited before the write is sent (<see cref="AuthorizationRecheck.SendOnPoolAsync{T}"/>). A refusal of the
    /// operator's own permission stops the run: the rows after it are not attempted.
    /// </remarks>
    internal async Task<ApplyRun> ApplyChangesAsync(
        PowerShell ps, List<LicensePreviewRow> rows, string licenseType,
        (string username, string password, string domain) creds,
        Dictionary<string, ProtectedPrincipalResult> protectionResults,
        Dictionary<string, string> servicedNotes, IReadOnlySet<string> servicerUnreadable, WritePermission? permission)
    {
        var results = new List<LicenseApplyRow>();

        var credential = await Task.Run(() =>
        {
            ActiveDirectoryModuleImport.Import(ps);
            return VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        });

        WriteRefusal? stoppedBy = null;
        var anyWriteSent = false;
        foreach (var row in rows)
        {
            var principal = row.Principal!;
            if (stoppedBy is not null)
            {
                results.Add(new(row.InputIdentity, principal.UserPrincipalName, NotAttemptedStatus, row.CurrentValue, null, NotAttemptedAfterRefusal));
                continue;
            }

            var key = PrincipalKey(principal);
            // An authorised servicer proceeds; the note was decided on the request thread above.
            var servicedNote = servicedNotes.GetValueOrDefault(key);
            try
            {
                if (!protectionResults.TryGetValue(key, out var protectionResult))
                    protectionResult = ProtectedPrincipalResult.Failed("Protected-principal check result is unavailable.");
                if (protectionResult.CheckFailed)
                {
                    results.Add(new(row.InputIdentity, principal.UserPrincipalName, "CheckFailed", row.CurrentValue, null, protectionResult.Reason));
                    continue;
                }
                // A servicer entry that could not be read says nothing of the operator's grant: a check that could not
                // be made, which stops the run as every refusal of the operator's own permission does.
                if (protectionResult.IsProtected && servicerUnreadable.Contains(key))
                {
                    stoppedBy = ProtectedPrincipalServicing.ServicerUnreadableRefusal;
                    results.Add(RefusedRow(row, stoppedBy));
                    continue;
                }
                if (protectionResult.IsProtected && servicedNote == null)
                {
                    results.Add(new(row.InputIdentity, principal.UserPrincipalName, "Protected", row.CurrentValue, null, ProtectedRefusal));
                    continue;
                }

                var (ended, prepared) = await Task.Run(() => PrepareRow(ps, credential, row, licenseType));
                if (prepared is null)
                {
                    var endedRow = ended ?? throw new InvalidOperationException("The row's preparation ended with neither a result nor a write to make.");
                    results.Add(endedRow with { ServicedNote = servicedNote });
                    continue;
                }

                var authority = permission?.ForTarget(protectionResult.IsProtected
                    ? TargetProtection.Protected(_servicers, ServicerModuleId, protectionResult.MatchedRules, principal.UserPrincipalName,
                        new WriteRefusal(ProtectedRefusal, WriteRefusal.ProtectedPrincipalStep))
                    : TargetProtection.NotProtected);

                var sent = await AuthorizationRecheck.SendOnPoolAsync(authority, _logger, WriteName,
                    () => ConfirmRow(ps, credential, row, prepared, licenseType));
                if (sent.Refusal is { } refusal)
                {
                    // The write built for this account is dropped unsent.
                    ps.Commands.Clear();
                    results.Add(refusal.OfTheTarget
                        ? new LicenseApplyRow(row.InputIdentity, principal.UserPrincipalName, "Protected", row.CurrentValue, null, refusal.Message) { Refusal = refusal }
                        : RefusedRow(row, refusal));
                    if (!refusal.OfTheTarget)
                        stoppedBy = refusal;
                    continue;
                }

                anyWriteSent = true;
                results.Add(sent.Result! with { ServicedNote = authority?.ServicedNote });
            }
            catch (Exception ex)
            {
                ps.Commands.Clear();
                results.Add(new LicenseApplyRow(row.InputIdentity, principal.UserPrincipalName, "Error", row.CurrentValue, null, ex.Message) { ServicedNote = servicedNote });
                _logger.LogWarning(ex, "Failed to apply license for {Identity}", row.InputIdentity);
            }
            finally
            {
                // psl-2: this row's consumers (the catch's ex.Message, the HadErrors branch) have
                // run. Drop its records so the next row's HadErrors and first record are its own:
                // a retained one named the wrong row and failed a later row's clean write.
                ps.Streams.Error.Clear();
            }
        }

        return new ApplyRun(results, stoppedBy, stoppedBy is not null && !anyWriteSent);
    }

    private static LicenseApplyRow RefusedRow(LicensePreviewRow row, WriteRefusal refusal) =>
        new(row.InputIdentity, row.Principal!.UserPrincipalName, RefusedStatus, row.CurrentValue, null, refusal.Message) { Refusal = refusal };

    /// <summary>An account's write built in full: the objectGUID it is addressed by, the controller it goes to and the value it replaces.</summary>
    internal sealed record PreparedLicenceWrite(Guid ObjectGuid, string Controller, string? FreshValue);

    /// <summary>
    /// The first half of an account's write, on the pool: a writable domain controller of the account's own domain
    /// located, the account re-read there and verified by its objectGUID, and the write built - addressed by that
    /// objectGUID, sent to that controller - and left on <paramref name="ps"/>. A row that needs no write, or cannot be
    /// written, ends here with nothing sent. A controller that cannot be located ends the row: it is never written blind.
    /// </summary>
    private (LicenseApplyRow? Ended, PreparedLicenceWrite? Prepared) PrepareRow(
        PowerShell ps, PSCredential credential, LicensePreviewRow row, string licenseType)
    {
        var principal = row.Principal!;
        LicenseApplyRow Ended(string status, string? previous, string? value, string? error) =>
            new(row.InputIdentity, principal.UserPrincipalName, status, previous, value, error);

        // The write and its read-back are addressed by the account's objectGUID, which a rename does not change and a
        // reused name does not carry.
        if (!Guid.TryParse(principal.ObjectGuid, out var objectGuid))
            return (Ended("Error", null, null, NoObjectGuid), null);

        // One writable controller of the account's own domain, as the shared locator names it now.
        var (controller, notLocated) = GroupManagementService.LocateWritableControllerOf(ps, principal.DistinguishedName);
        if (controller is null)
        {
            return (Ended("Error", null, null,
                $"No writable domain controller of the account's domain could be located ({notLocated}). Nothing was written."), null);
        }

        // Re-read by the objectGUID the write goes by, on the controller it goes to, so the check and the write name one
        // object. An account that cannot be read there, or is not where its protection check was made - moved, into a
        // protected container among others, or renamed - is refused: that check is not made again, and the write by
        // objectGUID would reach it on its earlier clearance.
        PSObject? reRead;
        try
        {
            ps.AddCommand("Get-ADUser")
              .AddParameter("Identity", objectGuid.ToString())
              .AddParameter("Properties", new[] { TargetAttribute, "ObjectGUID", "DistinguishedName" })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop")
              .AddParameter("Server", controller);
            var found = ps.Invoke();
            reRead = ps.HadErrors || found.Count != 1 ? null : found[0];
        }
        catch (Exception)
        {
            reRead = null;
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }

        var freshGuid = reRead?.Properties["ObjectGUID"]?.Value?.ToString();
        if (reRead is null
            || !Guid.TryParse(freshGuid, out var readGuid) || readGuid != objectGuid
            || !GroupManagementService.SameName(reRead.Properties["DistinguishedName"]?.Value?.ToString(), principal.DistinguishedName))
        {
            var changed = new WriteRefusal(ChangedSinceChecked, GroupManagementService.ChangedSinceCheckedStep);
            return (Ended("Error", null, null, ChangedSinceChecked) with { Refusal = changed }, null);
        }

        var freshValue = reRead.Properties[TargetAttribute]?.Value?.ToString();

        if (string.Equals(freshValue, licenseType, StringComparison.OrdinalIgnoreCase))
            return (Ended("Unchanged", freshValue, licenseType, null), null);

        // Built in full before the ask: only the handover follows it.
        ps.AddCommand("Set-ADUser")
          .AddParameter("Identity", objectGuid.ToString())
          .AddParameter("Replace", new Dictionary<string, object> { [TargetAttribute] = licenseType })
          .AddParameter("Credential", credential)
          .AddParameter("ErrorAction", "Stop")
          .AddParameter("Server", controller);
        return (null, new PreparedLicenceWrite(objectGuid, controller, freshValue));
    }

    /// <summary>
    /// The second half, issued on the pool by the thread that claimed the write: the write built by
    /// <see cref="PrepareRow"/>, and its read-back by the same objectGUID on the same controller, whether or not the write
    /// ended in an error. A row counts as updated only when the read-back shows the value (a write error kept in its
    /// detail); a write error the read-back does not show fails the row; a clean write it does not show, and any read-back
    /// that failed, is not confirmed. Only the write sits inside its try.
    /// </summary>
    private LicenseApplyRow ConfirmRow(
        PowerShell ps, PSCredential credential, LicensePreviewRow row, PreparedLicenceWrite prepared, string licenseType)
    {
        var principal = row.Principal!;
        Exception? writeError = null;
        try
        {
            ps.Invoke();
        }
        catch (Exception ex)
        {
            writeError = ex;
        }
        finally
        {
            ps.Commands.Clear();
        }

        // A write that ended in an error may still have been applied - a controller can commit the attribute and lose the
        // reply - so it is read back like any other, its error kept as the row's diagnostic.
        string? writeDiagnostic = null;
        var previous = prepared.FreshValue;
        if (writeError is not null)
        {
            AuthorizationRecheck.Report(() => _logger.LogWarning(writeError, "Failed to apply license for {Identity}", row.InputIdentity));
            writeDiagnostic = writeError.Message;
            previous = row.CurrentValue;
        }
        else if (ps.HadErrors)
        {
            writeDiagnostic = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "Set-ADUser failed.";
        }
        ps.Streams.Error.Clear();
        var notReadBack = writeDiagnostic is null
            ? $"Not confirmed: the account could not be read back by its objectGUID on {prepared.Controller} after the write."
            : $"Not confirmed: the write reported an error ({writeDiagnostic}) and the account could not be read back by its objectGUID on {prepared.Controller}.";

        string? readBack;
        try
        {
            ps.AddCommand("Get-ADUser")
              .AddParameter("Identity", prepared.ObjectGuid.ToString())
              .AddParameter("Properties", new[] { TargetAttribute })
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop")
              .AddParameter("Server", prepared.Controller);
            var after = ps.Invoke();
            if (ps.HadErrors || after.Count != 1)
                return new(row.InputIdentity, principal.UserPrincipalName, NotConfirmedStatus, previous, null, notReadBack);
            readBack = after[0].Properties[TargetAttribute]?.Value?.ToString();
        }
        catch (Exception ex)
        {
            AuthorizationRecheck.Report(() => _logger.LogWarning(ex, "The licence read-back failed for {Identity}", row.InputIdentity));
            return new(row.InputIdentity, principal.UserPrincipalName, NotConfirmedStatus, previous, null, notReadBack);
        }
        finally
        {
            ps.Commands.Clear();
            ps.Streams.Error.Clear();
        }

        if (string.Equals(readBack, licenseType, StringComparison.OrdinalIgnoreCase))
        {
            // Updated: the read-back shows the value. A write that reported an error keeps its diagnostic in the detail.
            return new(row.InputIdentity, principal.UserPrincipalName, "Success", previous, licenseType,
                writeDiagnostic is null ? null
                    : $"The write reported an error ({writeDiagnostic}), but the account read back by its objectGUID on {prepared.Controller} shows the value.");
        }

        // A write that reported an error and does not show is the failure it reported; one that returned cleanly and does
        // not show is not confirmed.
        return writeDiagnostic is not null
            ? new(row.InputIdentity, principal.UserPrincipalName, "Error", previous, null, writeDiagnostic)
            : new(row.InputIdentity, principal.UserPrincipalName, NotConfirmedStatus, previous, null,
                $"Not confirmed: the account read back by its objectGUID on {prepared.Controller} shows {readBack ?? "no value"}, not {licenseType}.");
    }

    /// <summary>
    /// Runs the protection check and the servicer decision for every row, before any AD write.
    /// </summary>
    /// <remarks>
    /// The servicer decision is made HERE, on the request thread beside the protection check, and
    /// never inside <c>ApplyChanges</c>: that runs on a worker thread via <c>Task.Run</c>, where
    /// the acting principal is not on the ambient context and reading one would attribute the
    /// override to whoever owns the thread. Decided per row, so a batch can service one protected
    /// user and still refuse another.
    ///
    /// Two keyed views come back deliberately. The apply loop keys on <c>PrincipalKey</c>, which
    /// prefers ObjectGuid, and carries each row's note on its <c>LicenseApplyRow</c> for the audit
    /// loop - the first check's, or for a written row the note of the grant that held at the ask
    /// before its write; the UPN view names the same notes by the key the rows carry. Looking the
    /// notes up by UPN against the PrincipalKey view would silently find nothing and drop the
    /// override from the audit record - the one place it must never be missing. The rows whose
    /// servicer entry could not be read are named apart: refused as a check that could not be made.
    ///
    /// Internal as a TEST SEAM (the project already exposes internals to ExchangeAdminWeb.Tests):
    /// ApplyCsvAsync returns at the credential gate before reaching this, so the servicer decision
    /// is not otherwise reachable without a live directory. It is a decision with no side effects.
    /// </remarks>
    internal async Task<(
        Dictionary<string, ProtectedPrincipalResult> protectionResults,
        Dictionary<string, string> servicedNotes,
        Dictionary<string, string> servicedNotesByUpn,
        HashSet<string> servicerUnreadable)> EvaluateProtectionAsync(
        List<LicensePreviewRow> applyRows,
        ClaimsPrincipal? actingUser)
    {
        var protectionResults = new Dictionary<string, ProtectedPrincipalResult>(StringComparer.OrdinalIgnoreCase);
        var servicedNotes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var servicedNotesByUpn = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var servicerUnreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // kd-88: one operation for the batch - every row's check shares one fetch of the directory-read credential, where
        // each fetched it for itself; each check still logs its own timing line.
        using var directoryRead = DirectoryReadOperation.Begin();

        foreach (var row in applyRows)
        {
            var key = PrincipalKey(row.Principal!);
            var check = await _protectedPrincipalService.CheckAsync(row.Principal!);
            protectionResults[key] = check;

            // Protection is evaluated first and never weakened - this only decides whether THIS
            // operator may act on a user already known to be protected. A failed check is not
            // serviceable: it does not know whether the user is protected, so there is no refusal
            // to override. A null actingUser refuses. A servicer entry that could not be read says nothing of the
            // operator's grant: the row is refused as a check that could not be made, never as a protected user.
            if (check.IsProtected && !check.CheckFailed)
            {
                var (note, couldNotBeRead) = ProtectedPrincipalServicing.Servicing(
                    _servicers, actingUser, ServicerModuleId, check.MatchedRules,
                    qualifier: row.Principal!.UserPrincipalName);

                if (note != null)
                {
                    servicedNotes[key] = note;
                    servicedNotesByUpn[row.Principal!.UserPrincipalName] = note;
                }
                else if (couldNotBeRead)
                {
                    servicerUnreadable.Add(key);
                }
            }
        }

        return (protectionResults, servicedNotes, servicedNotesByUpn, servicerUnreadable);
    }

    private static string PrincipalKey(ResolvedDirectoryPrincipal principal) =>
        principal.ObjectGuid ?? principal.DistinguishedName ?? principal.UserPrincipalName;

    internal static async Task<List<string>> ParseCsvAsync(Stream csvStream)
    {
        var identities = new List<string>();
        using var reader = new StreamReader(csvStream);
        using var csv = CreateCsvReader(reader);
        var isFirstRow = true;

        while (await csv.ReadAsync())
        {
            var firstCol = csv.GetField(0)?.Trim();
            if (string.IsNullOrWhiteSpace(firstCol)) continue;

            if (isFirstRow)
            {
                isFirstRow = false;
                if (HeaderIndicators.Any(h => string.Equals(firstCol, h, StringComparison.OrdinalIgnoreCase)))
                    continue;
            }

            identities.Add(firstCol);
        }

        return identities;
    }

    private static CsvReader CreateCsvReader(TextReader reader)
    {
        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HasHeaderRecord = false,
            HeaderValidated = null,
            MissingFieldFound = null,
            BadDataFound = null
        };
        return new CsvReader(reader, config);
    }
}
