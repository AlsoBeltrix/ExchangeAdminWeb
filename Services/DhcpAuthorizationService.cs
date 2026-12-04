using System.Management.Automation;
using System.Management.Automation.Runspaces;

namespace ExchangeAdminWeb.Services;

public class DhcpAuthorizationService
{
    private readonly ILogger<DhcpAuthorizationService> _logger;
    private readonly ModuleCredentialService _moduleCredentials;
    private readonly ModuleConfigService _moduleConfig;

    public DhcpAuthorizationService(ILogger<DhcpAuthorizationService> logger, ModuleCredentialService moduleCredentials, ModuleConfigService moduleConfig)
    {
        _logger = logger;
        _moduleCredentials = moduleCredentials;
        _moduleConfig = moduleConfig;
    }

    private int? GetSecretId() => _moduleConfig.GetSecretId("DhcpAuthorization", "DelineaSecretId");

    // PlatformCutover: the setting named is the one this instance reads.
    private string NotConfigured => $"DHCP module not configured. Set {_moduleConfig.SecretIdFieldName("DelineaSecretId")} in Module Config.";

    public async Task<List<DhcpServerEntry>> GetAuthorizedServersAsync()
    {
        return await Task.Run(() =>
        {
            using var runspace = NewRunspace();
            runspace.Open();
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            ps.AddCommand("Import-Module")
              .AddParameter("Name", "DhcpServer")
              .AddParameter("ErrorAction", "Stop");
            ps.Invoke();
            ps.Commands.Clear();

            ps.AddCommand("Get-DhcpServerInDC")
              .AddParameter("ErrorAction", "Stop");
            var results = ps.Invoke();
            ps.Commands.Clear();

            var servers = new List<DhcpServerEntry>();
            foreach (var r in results)
            {
                servers.Add(new DhcpServerEntry
                {
                    DnsName = r.Properties["DnsName"]?.Value?.ToString() ?? "",
                    IpAddress = r.Properties["IPAddress"]?.Value?.ToString() ?? ""
                });
            }

            return servers;
        });
    }

    /// <summary>
    /// The runspace a change is made on. A TEST SEAM: a test hands a runspace whose commands are stand-ins, so the
    /// whole change - credential, session, discovery, the authorization re-check and the command - runs without a domain.
    /// </summary>
    internal Func<Runspace> NewRunspace { get; init; } = DirectorySessionPool.DefaultRunspace;

    /// <param name="authority">
    /// Everything the change was allowed on, from the page that holds the operator. Asked as the last thing awaited before
    /// the change is issued, after the credential, the session and the domain controller's discovery. REQUIRED: none
    /// handed over, or one that throws or does not answer, refuses. A refusal issues nothing and comes back as
    /// <see cref="DhcpOperationResult.RecheckRefusal"/>.
    /// </param>
    public async Task<DhcpOperationResult> AuthorizeServerAsync(string dnsName, string ipAddress, WriteAuthority? authority)
    {
        var secretId = GetSecretId();
        if (secretId is null)
            return new DhcpOperationResult { Success = false, Message = NotConfigured };
        var creds = await _moduleCredentials.GetCredentialsAsync("DhcpAuthorization", "DHCP authorization");
        if (creds is null)
            return new DhcpOperationResult { Success = false, Message = "Enterprise Admin credentials unavailable from Delinea." };

        return await Task.Run(async () =>
        {
            using var runspace = NewRunspace();
            runspace.Open();
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            return await AuthorizeServer(ps, creds.Value, dnsName, ipAddress, authority);
        });
    }

    /// <remarks>
    /// Internal as a TEST SEAM (psl-3): import, discovery and the change on a caller-supplied
    /// PowerShell, so the sequence runs against local stand-in functions without a domain. The
    /// async method above keeps the configuration and credential gates and owns the runspace.
    /// The import and the discovery block on the directory and run on the pool; the command is then built, the
    /// authorization re-check asked, and the command issued on the pool by the thread that claims it
    /// (<see cref="AuthorizationRecheck.SendOnPoolAsync{T}"/>), with nothing built between the claim and the command.
    /// </remarks>
    internal async Task<DhcpOperationResult> AuthorizeServer(
        PowerShell ps, (string username, string password, string domain) creds, string dnsName, string ipAddress, WriteAuthority? authority)
    {
        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        var dc = await Task.Run(() =>
        {
            ActiveDirectoryModuleImport.Import(ps);
            return DiscoverDomainController(ps, credential);
        });
        if (dc == null)
            return NoWritableController;

        // psl-10. The import's error stream is redirected (2>$null): the script imports and changes in one Invoke-Command,
        // whose records come back in the one stream the HadErrors check below reads, so a record the import wrote past Stop
        // failed a change that had been made. No clear can come between them from here, and $Error.Clear() in the script
        // would not help - the record has already been written to the stream (measured). Under Stop the import's own failure
        // is still thrown, stopping the script before the change: the import's error is the one it throws.
        var script = ScriptBlock.Create("param($DnsName, $IPAddress) Import-Module DhcpServer -ErrorAction Stop 2>$null; Add-DhcpServerInDC -DnsName $DnsName -IPAddress $IPAddress -ErrorAction Stop");
        ps.AddCommand("Invoke-Command")
          .AddParameter("ComputerName", dc)
          .AddParameter("Credential", credential)
          .AddParameter("ScriptBlock", script)
          .AddParameter("ArgumentList", new object[] { dnsName, ipAddress });

        var sent = await AuthorizationRecheck.SendOnPoolAsync(authority, _logger, "a DHCP server authorization",
            () => IssueAuthorize(ps, dnsName, ipAddress, dc));
        return sent.Refusal is { } refusal
            ? new DhcpOperationResult { Success = false, Message = refusal.Message, RecheckRefusal = refusal }
            : sent.Result!;
    }

    private DhcpOperationResult IssueAuthorize(PowerShell ps, string dnsName, string ipAddress, string dc)
    {
        try
        {
            ps.Invoke();
            if (ps.HadErrors)
            {
                var errors = string.Join("; ", ps.Streams.Error.Select(e => e.ToString()));
                return new DhcpOperationResult { Success = false, Message = $"Failed to authorize: {errors}" };
            }

            _logger.LogInformation("DHCP server authorized: {DnsName} ({Ip}) via DC {DC}", dnsName, ipAddress, dc);
            return new DhcpOperationResult { Success = true, Message = $"Successfully authorized DHCP server {dnsName} ({ipAddress})." };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Add-DhcpServerInDC exception for {DnsName}/{Ip} via DC {DC}", dnsName, ipAddress, dc);
            return new DhcpOperationResult { Success = false, Message = $"Failed to authorize: {ex.Message}" };
        }
    }

    /// <param name="authority">As <see cref="AuthorizeServerAsync(string, string, WriteAuthority?)"/>'s.</param>
    public async Task<DhcpOperationResult> DeauthorizeServerAsync(string dnsName, string ipAddress, WriteAuthority? authority)
    {
        var secretId = GetSecretId();
        if (secretId is null)
            return new DhcpOperationResult { Success = false, Message = NotConfigured };
        var creds = await _moduleCredentials.GetCredentialsAsync("DhcpAuthorization", "DHCP deauthorization");
        if (creds is null)
            return new DhcpOperationResult { Success = false, Message = "Enterprise Admin credentials unavailable from Delinea." };

        return await Task.Run(async () =>
        {
            using var runspace = NewRunspace();
            runspace.Open();
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;

            return await DeauthorizeServer(ps, creds.Value, dnsName, ipAddress, authority);
        });
    }

    /// <remarks>
    /// Internal as a TEST SEAM (psl-3); see <see cref="AuthorizeServer"/>.
    /// </remarks>
    internal async Task<DhcpOperationResult> DeauthorizeServer(
        PowerShell ps, (string username, string password, string domain) creds, string dnsName, string ipAddress, WriteAuthority? authority)
    {
        var credential = VaultCredential.ToPSCredential(creds.username, creds.password, creds.domain);
        var dc = await Task.Run(() =>
        {
            ActiveDirectoryModuleImport.Import(ps);
            return DiscoverDomainController(ps, credential);
        });
        if (dc == null)
            return NoWritableController;

        // psl-10. The import's error stream redirected, as in AuthorizeServer and for the same reason.
        var script = ScriptBlock.Create("param($DnsName, $IPAddress) Import-Module DhcpServer -ErrorAction Stop 2>$null; Remove-DhcpServerInDC -DnsName $DnsName -IPAddress $IPAddress -ErrorAction Stop");
        ps.AddCommand("Invoke-Command")
          .AddParameter("ComputerName", dc)
          .AddParameter("Credential", credential)
          .AddParameter("ScriptBlock", script)
          .AddParameter("ArgumentList", new object[] { dnsName, ipAddress });

        var sent = await AuthorizationRecheck.SendOnPoolAsync(authority, _logger, "a DHCP server deauthorization",
            () => IssueDeauthorize(ps, dnsName, ipAddress, dc));
        return sent.Refusal is { } refusal
            ? new DhcpOperationResult { Success = false, Message = refusal.Message, RecheckRefusal = refusal }
            : sent.Result!;
    }

    private DhcpOperationResult IssueDeauthorize(PowerShell ps, string dnsName, string ipAddress, string dc)
    {
        try
        {
            ps.Invoke();
            if (ps.HadErrors)
            {
                var errors = string.Join("; ", ps.Streams.Error.Select(e => e.ToString()));
                return new DhcpOperationResult { Success = false, Message = $"Failed to deauthorize: {errors}" };
            }

            _logger.LogInformation("DHCP server deauthorized: {DnsName} ({Ip}) via DC {DC}", dnsName, ipAddress, dc);
            return new DhcpOperationResult { Success = true, Message = $"Successfully deauthorized DHCP server {dnsName} ({ipAddress})." };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Remove-DhcpServerInDC exception for {DnsName}/{Ip} via DC {DC}", dnsName, ipAddress, dc);
            return new DhcpOperationResult { Success = false, Message = $"Failed to deauthorize: {ex.Message}" };
        }
    }

    /// <summary>
    /// The host name a controller row names, or null: a non-blank string, or the first non-blank string of a collection -
    /// the module answers the name either way - trimmed. Anything else names no host.
    /// </summary>
    internal static string? HostNameOf(PSObject? row)
    {
        static object? Unwrapped(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;

        var value = Unwrapped(row?.Properties["HostName"]?.Value);
        var host = value switch
        {
            string single => single,
            System.Collections.IEnumerable many => many.Cast<object?>().Select(Unwrapped).OfType<string>().FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(host) ? null : host.Trim();
    }

    /// <summary>
    /// Whether a controller row says it is writable: its <c>IsReadOnly</c> is the Boolean false, as handed back or wrapped
    /// in a <c>PSObject</c>. A string, a collection or no value says nothing, and is not taken for writable.
    /// </summary>
    internal static bool SaysWritable(PSObject? row) =>
        row?.Properties["IsReadOnly"]?.Value switch
        {
            bool readOnly => !readOnly,
            PSObject { BaseObject: bool wrapped } => !wrapped,
            _ => false,
        };

    // Why an answer was not used, before its error stream is cleared, so a refusal from a read that failed is told apart in
    // the log from a list of read-only controllers. The text is the directory command's own (a domain or controller name
    // at most; the credential is never part of it). Best-effort: a log line cannot change what was found.
    private void ReportDiscarded(PowerShell ps, string stage)
    {
        var error = ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "the command reported an error";
        AuthorizationRecheck.Report(() => _logger.LogWarning(
            "DHCP authorization: the answer of {Stage} was not used because the command reported an error: {Error}", stage, error));
    }

    /// <summary>The step a change is refused at when no writable domain controller was found: nothing was sent.</summary>
    internal const string ControllerDiscoveryStep = "DomainControllerDiscovery";

    /// <summary>The refusal of a change for which no writable domain controller was found.</summary>
    internal const string NoWritableControllerMessage =
        "Could not discover a writable domain controller. Nothing was sent.";

    private static DhcpOperationResult NoWritableController => new()
    {
        Success = false,
        Message = NoWritableControllerMessage,
        RefusedAt = ControllerDiscoveryStep,
    };

    // A writable domain controller the change can be sent to: the locator's answer for a writable one, or, when that
    // names none, the first controller of the domain's list that says it is not read-only. An answer read with an
    // error is not taken. Null when neither names one. The locator is asked as the app's own identity - the cmdlet's
    // -Discover parameter set takes no credential, and the shared locator asks it the same way; the list is read under
    // the module's credential.
    private string? DiscoverDomainController(PowerShell ps, PSCredential credential)
    {
        try
        {
            ps.AddCommand("Get-ADDomainController")
              .AddParameter("Discover", true)
              .AddParameter("Writable", true)
              .AddParameter("Service", "ADWS")
              .AddParameter("ErrorAction", "Stop");
            var result = ps.Invoke();
            var clean = !ps.HadErrors;
            if (!clean)
                ReportDiscarded(ps, "the writable discovery (Get-ADDomainController -Discover)");
            ps.Commands.Clear();

            var dc = clean ? HostNameOf(result.FirstOrDefault()) : null;
            if (!string.IsNullOrEmpty(dc))
            {
                _logger.LogInformation("Discovered domain controller: {DC}", dc);
                return dc;
            }
        }
        catch (Exception ex)
        {
            ps.Commands.Clear();
            _logger.LogWarning(ex, "Get-ADDomainController -Discover failed, falling back to Filter query");
        }
        finally
        {
            // psl-3: Commands.Clear() leaves error records, and the change's HadErrors check is
            // true while ANY record remains, so a discovery record (or the import's, which runs
            // just before) failed a successful change and joined a failed change's report.
            ps.Streams.Error.Clear();
        }

        try
        {
            ps.AddCommand("Get-ADDomainController")
              .AddParameter("Filter", "*")
              .AddParameter("Credential", credential)
              .AddParameter("ErrorAction", "Stop");
            var results = ps.Invoke();
            var clean = !ps.HadErrors;
            if (!clean)
                ReportDiscarded(ps, "the domain's list of controllers (Get-ADDomainController -Filter *)");
            ps.Commands.Clear();

            // The first row that both says it is writable and names a host: a writable row with no usable name is passed
            // over for a later one that has both.
            var dc = clean
                ? results.Where(SaysWritable).Select(HostNameOf).FirstOrDefault(host => host is not null)
                : null;
            if (!string.IsNullOrEmpty(dc))
            {
                _logger.LogInformation("Using domain controller from filter query: {DC}", dc);
                return dc;
            }
        }
        catch (Exception ex)
        {
            ps.Commands.Clear();
            _logger.LogError(ex, "Failed to discover any domain controller");
        }
        finally
        {
            // psl-3: as above - the change after discovery must see only its own records.
            ps.Streams.Error.Clear();
        }

        return null;
    }
}

public class DhcpServerEntry
{
    public string DnsName { get; set; } = "";
    public string IpAddress { get; set; } = "";
}

public class DhcpOperationResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";

    /// <summary>The authorization re-check made immediately before the change refused it: nothing was issued.</summary>
    public WriteRefusal? RecheckRefusal { get; init; }

    /// <summary>The step that refused the change before anything was sent, for the audit row; null when it was sent.</summary>
    public string? RefusedAt { get; init; }
}
