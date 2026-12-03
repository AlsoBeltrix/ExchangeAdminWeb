using ExchangeAdminWeb.Modules;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Management.Automation;
using System.Security.Claims;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

public class MigrationService : ExchangeServiceBase
{
    private readonly IConfiguration _config;
    private readonly ModuleConfigService _moduleConfig;
    private readonly ProtectedPrincipalService _protectedPrincipals;
    private readonly ProtectedPrincipalServicerService _servicers;

    /// <summary>Module id for the servicer grant. Must match the catalog descriptor.</summary>
    private const string ServicerModuleId = "Migration";
    private readonly string[] _adminNotificationEmails;

    private string MigrationConfig(string key, string fallbackConfigKey)
    {
        var val = _moduleConfig.GetValue("Migration", key);
        if (_moduleConfig.IsModuleCorrupt("Migration")) return "";
        if (val != null) return val;
        if (!_moduleConfig.HasModuleConfigFile("Migration"))
            return _config[fallbackConfigKey] ?? ModuleCatalog.DefaultValue("Migration", key);
        return ModuleCatalog.DefaultValue("Migration", key);
    }

    private string _hybridEndpoint => MigrationConfig("HybridEndpoint", "Migration:HybridEndpoint");
    private string _cloudTargetDomain => MigrationConfig("CloudTargetDeliveryDomain", "Migration:CloudTargetDeliveryDomain");
    private string _onPremTargetDomain => MigrationConfig("OnPremTargetDeliveryDomain", "Migration:OnPremTargetDeliveryDomain");
    private long _cloudQuotaGB => long.TryParse(MigrationConfig("CloudQuotaGB", "Migration:CloudQuotaGB"), out var v) ? v : ModuleCatalog.DefaultInt("Migration", "CloudQuotaGB");
    private string[] _excludedADGroups
    {
        get
        {
            var val = _moduleConfig.GetValue("Migration", "ExcludedADGroups");
            if (!string.IsNullOrEmpty(val))
                return val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!_moduleConfig.HasModuleConfigFile("Migration"))
                return _config.GetSection("Migration:ExcludedADGroups").Get<string[]>() ?? Array.Empty<string>();
            return Array.Empty<string>();
        }
    }

    public MigrationService(IConfiguration config, ExoConnectionPool exoPool, DelineaService delineaService, ILogger<MigrationService> logger, ModuleConfigService moduleConfig, ModuleCredentialService moduleCredentials, OperationTraceService operationTrace, ProtectedPrincipalService protectedPrincipals, ProtectedPrincipalServicerService servicers)
        : base(exoPool, delineaService, logger, config["OnPremExchange:ServerUri"] ?? "", moduleCredentials, "Migration", operationTrace)
    {
        _config = config;
        _moduleConfig = moduleConfig;
        _protectedPrincipals = protectedPrincipals;
        _servicers = servicers;

        var adminEmail = config["Email:AdminNotificationEmail"] ?? "";
        // Comma- or semicolon-separated, split as EmailService splits every list (sweep-d item 32).
        _adminNotificationEmails = EmailService.SplitAddresses(adminEmail).ToArray();
    }

    // aud-a23r. One check is one run of the excluded-group check's directory reads (DirectoryLookupRun); a bulk file is one
    // run for all its rows (CheckBulkMigrationEligibilityAsync).
    public Task<MigrationEligibilityResult> CheckMigrationEligibilityAsync(string emailAddress, MigrationDirection direction) =>
        CheckEligibilityAsync(emailAddress, direction, new DirectoryLookupRun());

    private async Task<MigrationEligibilityResult> CheckEligibilityAsync(string emailAddress, MigrationDirection direction, DirectoryLookupRun directoryRun)
    {
        var result = await RunPooledQueryAsync((ps, tracker) =>
        {
            var r = new MigrationEligibilityResult
            {
                EmailAddress = emailAddress,
                Status = MigrationStatus.Eligible
            };

            // aud-a23h. The read in flight when the check fails, so the reason names it; none once both are in.
            string? reading = "Get-MigrationUser";
            try
            {
                // aud-a23h. Stop, not Ignore. Under Ignore a read that failed - an error the cmdlet wrote, even a throw,
                // which Ignore runs straight past - came back as no rows: "no migration in progress" here, "no cloud
                // mailbox" below, and a mailbox Exchange could not be asked about was called eligible. ReadUnlessNotFound
                // keeps Exchange's own "no such object" an answer and throws every other failure into the catch.
                ps.AddCommand("Get-MigrationUser")
                  .AddParameter("Identity", emailAddress)
                  .AddParameter("ErrorAction", "Stop");
                var migUser = ReadUnlessNotFound(ps, tracker);
                if (migUser.Any())
                {
                    r.Status = MigrationStatus.Ineligible;
                    r.IneligibilityReasons.Add("Migration already in progress");
                }

                reading = "Get-Mailbox";
                ps.AddCommand("Get-Mailbox")
                  .AddParameter("Identity", emailAddress)
                  .AddParameter("ErrorAction", "Stop");
                var cloudMbx = ReadUnlessNotFound(ps, tracker);
                reading = null;
                var isCloudMailbox = false;

                if (cloudMbx.Any())
                {
                    var recipientType = cloudMbx.FirstOrDefault()?.Properties["RecipientTypeDetails"]?.Value?.ToString();
                    isCloudMailbox = recipientType?.Contains("UserMailbox") == true || recipientType?.Contains("SharedMailbox") == true;
                }

                if (direction == MigrationDirection.ToCloud)
                {
                    if (isCloudMailbox)
                    {
                        r.Status = MigrationStatus.Ineligible;
                        r.IneligibilityReasons.Add("Already a cloud mailbox");
                    }

                    if (_excludedADGroups.Length > 0)
                    {
                        r.NeedsAdGroupCheck = true;
                    }
                }
                else
                {
                    if (!isCloudMailbox)
                    {
                        r.Status = MigrationStatus.Ineligible;
                        r.IneligibilityReasons.Add("Not a cloud mailbox (must be in Exchange Online to migrate back to on-premises)");
                    }
                    else
                    {
                        var mbxObj = cloudMbx.FirstOrDefault();
                        var mailboxLocationsRaw = mbxObj?.Properties["MailboxLocations"]?.Value;
                        var hasAuxArchive = false;
                        if (mailboxLocationsRaw is System.Collections.IEnumerable locations and not string)
                        {
                            foreach (var loc in locations)
                                if (loc?.ToString()?.Contains("AuxArchive", StringComparison.OrdinalIgnoreCase) == true)
                                { hasAuxArchive = true; break; }
                        }
                        else if (mailboxLocationsRaw?.ToString()?.Contains("AuxArchive", StringComparison.OrdinalIgnoreCase) == true)
                        {
                            hasAuxArchive = true;
                        }
                        if (hasAuxArchive)
                        {
                            r.Status = MigrationStatus.Ineligible;
                            r.IneligibilityReasons.Add("Mailbox has AuxArchive locations and cannot be moved back to on-premises");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // aud-a23h. A read that failed is not an answer. An Eligible verdict becomes Undetermined - "could not be
                // determined" on the page, and not Eligible, so no size step runs and no batch can be created from it;
                // Ineligible would be a guess too. An Ineligible verdict already reached stands: its reason is known
                // whatever the read that failed would have said. The reason in the cmdlet's own words (ResolveFailure).
                if (r.Status == MigrationStatus.Eligible)
                    r.Status = MigrationStatus.Undetermined;
                var reason = ResolveFailure(ex).primary;
                r.IneligibilityReasons.Add(reading is null
                    ? $"Could not be determined: {reason}"
                    : $"Could not be determined: {reading} failed: {reason}");
                _logger.LogError(ex, "Migration eligibility for {Email} could not be determined", emailAddress);
            }

            return r;
        }, allowRetry: true);

        if (direction == MigrationDirection.ToCloud && result.NeedsAdGroupCheck)
        {
            try
            {
                CheckExcludedGroups(result, _excludedADGroups, directoryRun);
            }
            catch (Exception ex)
            {
                // aud-a23j. A check that could not be completed is no answer. It used to add a warning and leave the
                // mailbox Eligible, so a batch could be created for a member of an excluded group. An Eligible verdict
                // becomes Undetermined - no size step, no batch (aud-a23h); an Ineligible one stands, its reason known.
                _logger.LogError(ex, "The excluded-group check for {Email} could not be completed", emailAddress);
                if (result.Status == MigrationStatus.Eligible)
                    result.Status = MigrationStatus.Undetermined;
                result.IneligibilityReasons.Add($"Could not be determined: the excluded-group check could not be completed: {ResolveFailure(ex).primary}");
            }
        }

        if (result.Status == MigrationStatus.Eligible)
        {
            try
            {
                if (direction == MigrationDirection.ToCloud)
                {
                    // aud-a23o. A size that could not be read is not 0 and not a reason to refuse: an Eligible verdict becomes
                    // Undetermined, in the base's words - no batch can be created from it - and a known reason (a size that was
                    // read and is over the quota) stands. It read an unparseable size as 0, which passed any quota, and filed
                    // every other failure as Ineligible "(on-prem connection unavailable)", a cause the base never reported.
                    var size = await GetOnPremMailboxSizeAsync(emailAddress);
                    result.MailboxSizeGB = size.MailboxGB;
                    result.ArchiveSizeGB = size.ArchiveGB;
                    result.MailboxSizeUnreadable = size.MailboxUnreadable;
                    result.ArchiveSizeUnreadable = size.ArchiveUnreadable;
                    result.CloudQuotaGB = _cloudQuotaGB;

                    // The primary mailbox and the archive are each capped at the per-mailbox
                    // limit on their own. Their combined size is not a migration criterion,
                    // so a user with a large mailbox AND a large archive stays eligible.
                    if (size.MailboxUnreadable is null && result.MailboxExceedsQuota)
                    {
                        result.Status = MigrationStatus.Ineligible;
                        result.IneligibilityReasons.Add($"Primary mailbox size ({size.MailboxGB:F2} GB) exceeds the per-mailbox limit ({_cloudQuotaGB} GB)");
                    }

                    if (size.ArchiveUnreadable is null && result.ArchiveExceedsQuota)
                    {
                        result.Status = MigrationStatus.Ineligible;
                        result.IneligibilityReasons.Add($"Archive size ({size.ArchiveGB:F2} GB) exceeds the per-mailbox limit ({_cloudQuotaGB} GB)");
                    }

                    if (size.UnreadableReason("on-premises") is { } unreadable)
                    {
                        if (result.Status == MigrationStatus.Eligible)
                            result.Status = MigrationStatus.Undetermined;
                        result.IneligibilityReasons.Add($"Could not be determined: {unreadable}");
                    }
                }
                else
                {
                    // aud-a23k. A size that could not be read is a marker with its reason, never 0. No move back
                    // on-premises is decided by size (no quota applies there), so none is refused: the page says it.
                    var cloudSize = await GetCloudMailboxSizeAsync(emailAddress);
                    result.MailboxSizeGB = cloudSize.MailboxGB;
                    result.ArchiveSizeGB = cloudSize.ArchiveGB;
                    result.MailboxSizeUnreadable = cloudSize.MailboxUnreadable;
                    result.ArchiveSizeUnreadable = cloudSize.ArchiveUnreadable;
                }
            }
            catch (Exception sizeEx)
            {
                _logger.LogWarning(sizeEx, "Could not retrieve mailbox size for {Email}", emailAddress);
                if (direction == MigrationDirection.ToCloud)
                {
                    // aud-a23o. A size read that failed as a whole - the throttle, a cancellation neither read's catch takes -
                    // marks both sizes and is Undetermined, never Ineligible.
                    var unread = MailboxSizes.Unreadable(ResolveFailure(sizeEx).primary.TrimEnd('.'));
                    result.MailboxSizeUnreadable = unread.MailboxUnreadable;
                    result.ArchiveSizeUnreadable = unread.ArchiveUnreadable;
                    if (result.Status == MigrationStatus.Eligible)
                        result.Status = MigrationStatus.Undetermined;
                    result.IneligibilityReasons.Add($"Could not be determined: {unread.UnreadableReason("on-premises")}");
                }
                else
                {
                    // aud-a23k. A size read that failed as a whole - the pool, the connection, a cancellation neither
                    // read's own catch takes - marks both sizes; this catch used to drop it and the page showed none.
                    result.MailboxSizeUnreadable = result.ArchiveSizeUnreadable =
                        $"the size read failed: {ResolveFailure(sizeEx).primary.TrimEnd('.')}";
                }
            }
        }

        // Flag protected principals as a separate axis from the Ex/AD verdict. A protected
        // target keeps its real Eligible/Ineligible status but must be escalated outside this
        // tool; the UI suppresses single-user batch creation for it, and the GAP 2 gate filters
        // it out of bulk batches at creation time. Fail-closed via the shared protection check.
        await ApplyProtectionFlagAsync(result);

        return result;
    }

    // sweep-c item 14. The warm directory sessions the excluded-group check is lent: the protected-principal check's
    // (DirectorySessionPool, kd-88) - the ActiveDirectory module already imported, kept open between checks - where every
    // check opened a runspace and imported the module before its first read. Internal virtual as the test seam, the shape of
    // GroupManagementService's: a test hands back sessions whose AD reads are stand-ins, so the check runs for real with no
    // directory. The reads run as the app pool's identity, as they did in a session of its own; a session holds no identity.
    internal virtual DirectorySessionPool DirectorySessions => _protectedPrincipals.DirectorySessions;

    /// <summary>sweep-c item 14. The excluded-group check's name in the timing line (kd-88).</summary>
    internal const string ExcludedGroupCheckName = "Excluded-group check";

    // aud-a23j. The excluded-group check of a move to Exchange Online, moved here from
    // ExchangeServiceBase.CheckAdGroupMembership. That matched each configured value as a SUBSTRING of the user's memberOf
    // DNs - a group of a similar name, the name in an OU path, a fragment of a DN cut at the setting's commas all matched
    // groups that are not the excluded one - and returned without checking when no directory user had the address as its
    // UPN. Here each configured value is RESOLVED to its group (Get-ADGroup -Identity: a DN, GUID, SID or sAMAccountName)
    // and that group's DN compared exactly, ignoring case as AD does, with the user's memberOf - the Constitution's "OU and
    // group checks must be based on resolved directory objects, not substring matches". Whatever keeps the check from
    // completing - the module, the lookup, no user or several, no memberOf, a domain that cannot be asked - throws to the
    // caller, which makes the verdict Undetermined. Membership is direct (memberOf), as before.
    //
    // aud-a23r. Across the forest, not the host's domain: the user is found on the forest's global catalog (discovered at
    // runtime from the host's own forest, nothing named - Invariant 7) and read again on its own domain for memberOf, which a
    // catalog holds only partly for another domain's user; one found nowhere in the forest is still Undetermined. Each
    // configured group is resolved in each domain of the forest (ResolveExcludedGroup). The catalog, the domains and each
    // group are read once per run and kept, failures too. ASSUMPTION, unverified (no live call): an -LDAPFilter search on
    // the catalog port spans the forest's domains, as the repo measured (ADDirectorySearchService.ResolveGlobalCatalog); and
    // the app-pool identity can read the catalog and a domain controller of each domain. Either wrong, and the check is
    // Undetermined - visible, never Eligible.
    //
    // sweep-c item 14. The user is the one directory user carrying the typed address - as its userPrincipalName, its mail or
    // an smtp proxy address - in one catalog read: a mailbox whose UPN differs from its address (shared and resource
    // mailboxes most often) read "no directory user has the user principal name ..." and every such move was Undetermined.
    // A configured name two domains hold is no longer a refusal: the user is excluded if a member of either, and the result
    // names the group, its domain and the domains holding the name (a warning when the user is in neither). The check runs
    // in a warm session and is timed (DirectoryReadOperation.BeginCheck).
    private void CheckExcludedGroups(MigrationEligibilityResult result, IReadOnlyList<string> excludedGroups, DirectoryLookupRun run)
    {
        using var timing = DirectoryReadOperation.BeginCheck(_logger, ExcludedGroupCheckName, result.EmailAddress);

        DirectorySessionPool.DirectorySession session;
        try
        {
            session = DirectorySessions.Lease(ProtectedPrincipalService.SessionWait);
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException($"no directory session was free: {ex.Message.TrimEnd('.')}", ex);
        }
        catch (Exception ex) when (!IsCancellation(ex))
        {
            throw new InvalidOperationException($"the ActiveDirectory module could not be loaded: {ResolveFailure(ex).primary.TrimEnd('.')}", ex);
        }

        using (session)
        {
            try
            {
                CheckExcludedGroupsIn(session.PowerShell, result, excludedGroups, run);
            }
            catch
            {
                session.Fail(); // kd-88's rule: a session a read failed in is not lent again
                throw;
            }
        }
    }

    private void CheckExcludedGroupsIn(PowerShell ps, MigrationEligibilityResult result, IReadOnlyList<string> excludedGroups, DirectoryLookupRun run)
    {
        var catalog = (run.Catalog ??= DirectoryRead<string>.Of(() => ForestGlobalCatalog(ps))).Get();

        var address = result.EmailAddress.Trim();
        // The empty -SearchBase makes the catalog search every partition, as Microsoft documents it on a catalog port: with
        // none the AD cmdlets start at the catalog's own domain partition, which does not hold another tree's users.
        ps.AddCommand("Get-ADUser")
          .AddParameter("LDAPFilter", AddressFilter(address))
          .AddParameter("Server", catalog)
          .AddParameter("SearchBase", "")
          .AddParameter("ErrorAction", "Stop");
        var users = DirectoryStep(ps, "Get-ADUser failed");
        if (users.Count != 1)
        {
            throw new InvalidOperationException(users.Count == 0
                ? $"no directory user in the forest carries the address {address} as its user principal name, mail or proxy address"
                : $"{users.Count} directory users in the forest carry the address {address} as their user principal name, mail or proxy address ({string.Join("; ", users.Select(u => u.Properties["DistinguishedName"]?.Value?.ToString()?.Trim() ?? "no DN"))})");
        }

        var userDn = users[0].Properties["DistinguishedName"]?.Value?.ToString()?.Trim();
        var userDomain = GroupManagementService.ServerFromDn(userDn)
            ?? throw new InvalidOperationException(
                $"the directory user found for {result.EmailAddress} has no distinguished name that names its domain ({(string.IsNullOrEmpty(userDn) ? "none" : userDn)})");

        ps.AddCommand("Get-ADUser")
          .AddParameter("Identity", userDn)
          .AddParameter("Server", userDomain)
          .AddParameter("Properties", "memberOf")
          .AddParameter("ErrorAction", "Stop");
        var inDomain = DirectoryStep(ps, $"reading {userDn} in its own domain {userDomain} failed");
        if (inDomain.Count != 1)
            throw new InvalidOperationException($"reading {userDn} in its own domain {userDomain} returned {inDomain.Count} users");

        var memberOf = MemberOfDistinguishedNames(inDomain[0], result.EmailAddress);

        foreach (var configured in excludedGroups)
        {
            if (!run.Groups.TryGetValue(configured, out var read))
                run.Groups[configured] = read = DirectoryRead<IReadOnlyList<ExcludedGroup>>.Of(() => ResolveExcludedGroup(ps, configured, run));

            var groups = read.Get();
            var held = groups.FirstOrDefault(group => memberOf.Contains(group.Dn));
            if (groups.Count == 1)
            {
                if (held is not null)
                {
                    result.Status = MigrationStatus.Ineligible;
                    result.IneligibilityReasons.Add($"Member of excluded group: {configured}");
                    _logger.LogWarning("User {Email} is ineligible for cloud migration - member of {Group}", result.EmailAddress, configured);
                }

                continue;
            }

            // sweep-c item 14: one name, a group in each of several domains. Which one the setting means cannot be told, so a
            // member of any is excluded (the fail-closed reading), and a member of none is in none of them - a complete answer.
            var domains = string.Join(", ", groups.Select(group => group.Domain).Distinct(StringComparer.OrdinalIgnoreCase));
            var ambiguity = $"the excluded group name '{configured}' is held by {groups.Count} groups across the forest ({domains}); set it by DN or SID to name one";
            _logger.LogWarning("The excluded group name {Group} is held by {Count} groups across the forest ({Domains}) - a member of any is excluded",
                configured, groups.Count, domains);
            if (held is not null)
            {
                result.Status = MigrationStatus.Ineligible;
                result.IneligibilityReasons.Add($"Member of excluded group: {configured} ({held.Dn}, in {held.Domain}; {ambiguity})");
                _logger.LogWarning("User {Email} is ineligible for cloud migration - member of {Group} ({GroupDn})", result.EmailAddress, configured, held.Dn);
            }
            else
            {
                result.Warnings.Add($"Not a member of any group named '{configured}', but {ambiguity}.");
            }
        }
    }

    /// <summary>
    /// sweep-c item 14. The catalog search for the user carrying <paramref name="address"/>: as its userPrincipalName, its
    /// mail, or an smtp proxy address (proxyAddresses compares without case, so "smtp:" finds the primary "SMTP:" too). User
    /// objects only (Get-ADUser), so a contact carrying the address is not a mailbox to move. Escaped for LDAP.
    /// </summary>
    internal static string AddressFilter(string address)
    {
        var value = ProtectedPrincipalService.EscapeLdapFilter(address.Trim());
        return $"(|(userPrincipalName={value})(mail={value})(proxyAddresses=smtp:{value}))";
    }

    // aud-a23r. The forest's global catalog as "host:3268", from the host's own forest. AddScript with the projection inside
    // PowerShell: GlobalCatalogs read off the returned object comes back empty in a fresh runspace (measured -
    // ADDirectorySearchService.ResolveGlobalCatalog). Never a bare ":3268", which the AD cmdlets accept and quietly answer
    // from the local domain - the one-domain search this replaces.
    private static string ForestGlobalCatalog(PowerShell ps)
    {
        ps.AddScript("(Get-ADForest -ErrorAction Stop).GlobalCatalogs | Select-Object -First 1");
        var host = DirectoryStep(ps, "the forest's global catalog could not be found").FirstOrDefault(o => o is not null)?.ToString()?.Trim();
        return string.IsNullOrEmpty(host)
            ? throw new InvalidOperationException("the forest reported no global catalog")
            : $"{host}:3268";
    }

    // aud-a23r. The forest's domain names, projected inside PowerShell for the reasons ADDirectorySearchService's
    // GetForestDomains gives; blank entries dropped. None is no answer. docs/DirectoryObjectVerify-Plan.md B.2 (slice V4):
    // internal, so Verify asks the forest for its domains as this module does.
    internal static IReadOnlyList<string> ForestDomains(PowerShell ps)
    {
        ps.AddScript("(Get-ADForest -ErrorAction Stop).Domains");
        var domains = DirectoryStep(ps, "the forest's domains could not be read")
            .Select(o => o?.ToString()?.Trim())
            .Where(d => !string.IsNullOrEmpty(d))
            .Select(d => d!)
            .ToList();
        return domains.Count > 0 ? domains : throw new InvalidOperationException("the forest reported no domains");
    }

    /// <summary>sweep-c item 14. One group a configured excluded-group value resolved to, and the domain that holds it.</summary>
    internal sealed record ExcludedGroup(string Domain, string Dn);

    /// <summary>
    /// docs/DirectoryObjectVerify-Plan.md B.2 (slice V4). What <see cref="TryResolveExcludedGroup"/> found for one configured
    /// excluded-group value, as a typed answer rather than a throw: the groups it names (one per domain that holds it), none in
    /// any domain of the forest, or a domain that could not be asked.
    /// </summary>
    internal abstract record ExcludedGroupResolution
    {
        private ExcludedGroupResolution() { }

        /// <summary>At least one domain holds a group by this value; several is a name two domains use.</summary>
        public sealed record Found(IReadOnlyList<ExcludedGroup> Groups) : ExcludedGroupResolution;

        /// <summary>Every domain was asked and answered that it holds no such group; <see cref="Absent"/> is each domain's answer.</summary>
        public sealed record NotFound(IReadOnlyList<string> Absent) : ExcludedGroupResolution;

        /// <summary>A domain could not be asked, or answered with a group it could not identify: nothing is known.</summary>
        public sealed record Unreadable(string Domain, string Reason, Exception? Cause) : ExcludedGroupResolution;
    }

    // aud-a23r. A configured group resolved in each domain of the forest with Get-ADGroup -Identity (its sAMAccountName, SID
    // or objectGUID - what the cmdlet takes): the AD module's not-found there, by structure, is "not in that domain". None,
    // or a domain that could not be asked, cannot be checked: another domain might hold the group. sweep-c item 14: several
    // - a name two domains use - is every one of them, each with its domain; the caller excludes a member of any and names
    // them, where it used to refuse the check. ASSUMPTION, unverified (no live call): "not in this domain" is
    // ADIdentityNotFoundException under ObjectNotFound, the shape IsNotFound reads.
    // docs/DirectoryObjectVerify-Plan.md B.2 (slice V4): a thin caller of TryResolveExcludedGroup, which Verify shares, throwing
    // exactly as before on none and on a domain that could not be asked.
    private static IReadOnlyList<ExcludedGroup> ResolveExcludedGroup(PowerShell ps, string configured, DirectoryLookupRun run)
    {
        var domains = (run.Domains ??= DirectoryRead<IReadOnlyList<string>>.Of(() => ForestDomains(ps))).Get();
        return TryResolveExcludedGroup(ps, configured, domains) switch
        {
            ExcludedGroupResolution.Found found => found.Groups,
            ExcludedGroupResolution.NotFound none => throw new InvalidOperationException(
                $"the excluded group '{configured}' could not be resolved in any domain of the forest ({string.Join("; ", none.Absent)})"),
            ExcludedGroupResolution.Unreadable unreadable => throw new InvalidOperationException(unreadable.Reason, unreadable.Cause),
            _ => throw new InvalidOperationException($"the excluded group '{configured}' could not be resolved"),
        };
    }

    /// <summary>
    /// docs/DirectoryObjectVerify-Plan.md B.2 (slice V4). The module's own lookup of one configured excluded-group value, in
    /// each of <paramref name="domains"/> in turn - the one rule the eligibility check (through <see cref="ResolveExcludedGroup"/>)
    /// and Verify both use. The AD module's not-found in a domain is that domain's answer; any other failure, or a group
    /// returned without its distinguished name, stops the lookup there as unreadable. A cancellation escapes.
    /// </summary>
    internal static ExcludedGroupResolution TryResolveExcludedGroup(PowerShell ps, string configured, IReadOnlyList<string> domains)
    {
        var found = new List<ExcludedGroup>();
        var absent = new List<string>();
        foreach (var domain in domains)
        {
            ps.AddCommand("Get-ADGroup")
              .AddParameter("Identity", configured)
              .AddParameter("Server", domain)
              .AddParameter("ErrorAction", "Stop");
            DirectoryReadOperation.CountRead();
            Collection<PSObject> groups;
            try
            {
                groups = Invoke(ps);
            }
            catch (Exception ex) when (IsNotFound(ex, configured))
            {
                absent.Add($"{domain}: {ResolveFailure(ex).primary.TrimEnd('.')}");
                continue;
            }
            catch (Exception ex) when (!IsCancellation(ex))
            {
                return new ExcludedGroupResolution.Unreadable(domain,
                    $"the excluded group '{configured}' could not be resolved in {domain}: {ResolveFailure(ex).primary.TrimEnd('.')}", ex);
            }

            if (groups.Count == 0)
                absent.Add($"{domain}: no group was returned");
            foreach (var group in groups)
            {
                var dn = group.Properties["DistinguishedName"]?.Value?.ToString()?.Trim();
                if (string.IsNullOrEmpty(dn))
                    return new ExcludedGroupResolution.Unreadable(domain,
                        $"the excluded group '{configured}' was returned with no distinguished name by {domain}", null);
                found.Add(new ExcludedGroup(domain, dn));
            }
        }

        return found.Count > 0 ? new ExcludedGroupResolution.Found(found) : new ExcludedGroupResolution.NotFound(absent);
    }

    // aud-a23r. What one check run learns of the forest: the catalog, the domains, each configured group's groups - or why
    // one could not be read, kept too, so every row of a run is told the same and the directory is not asked again. A new
    // run asks again, so a group put right in the directory is seen.
    private sealed class DirectoryLookupRun
    {
        public DirectoryRead<string>? Catalog { get; set; }

        public DirectoryRead<IReadOnlyList<string>>? Domains { get; set; }

        public Dictionary<string, DirectoryRead<IReadOnlyList<ExcludedGroup>>> Groups { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    // aud-a23r. A read made once: its value, or why there is none. A cancellation is not kept; it escapes. sweep-c item 14:
    // a failure handed out again says so - it was read once for this run, at the first row that needed it, and a new check
    // reads again - so a bulk file's later rows are not read as failures of their own.
    private sealed record DirectoryRead<T>(T? Value, string? Failure) where T : class
    {
        private int _uses;

        public T Get()
        {
            if (Value is not null)
                return Value;

            var first = Interlocked.Increment(ref _uses) == 1;
            throw new InvalidOperationException(first
                ? Failure
                : $"{Failure} (read once for this run, at the first row that needed it; a new check reads again)");
        }

        public static DirectoryRead<T> Of(Func<T> read)
        {
            try
            {
                return new(read(), null);
            }
            catch (Exception ex) when (!IsCancellation(ex))
            {
                return new(null, ex.Message);
            }
        }
    }

    // aud-a23j. One step of the check under Stop, through the base's Invoke, which fails on an error and on HadErrors alike;
    // a failure names the step, in the cmdlet's own words (ResolveFailure). kd-88: counted for the timing line.
    private static Collection<PSObject> DirectoryStep(PowerShell ps, string failure)
    {
        DirectoryReadOperation.CountRead();
        try
        {
            return Invoke(ps);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{failure}: {ResolveFailure(ex).primary.TrimEnd('.')}", ex);
        }
    }

    // aud-a23j. The user's memberOf as a set of DNs, compared ignoring case. ASSUMPTION, unverified (no live call): the AD
    // module reports a requested memberOf as a list, empty for a user in no group. Absent, or not a list, it cannot be read:
    // the check cannot be completed - visible and blocking - never "in no excluded group".
    private static HashSet<string> MemberOfDistinguishedNames(PSObject user, string emailAddress)
    {
        var reported = user.Properties["memberOf"]?.Value;
        if (reported is PSObject wrapped)
            reported = wrapped.BaseObject;
        if (reported is null)
            throw new InvalidOperationException($"the directory reported no memberOf for {emailAddress}");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (reported is string single)
        {
            if (!string.IsNullOrWhiteSpace(single))
                names.Add(single.Trim());
            return names;
        }

        if (reported is not System.Collections.IEnumerable values)
            throw new InvalidOperationException($"the directory's memberOf for {emailAddress} could not be read as a list of distinguished names");

        foreach (var value in values)
        {
            var name = (value is PSObject item ? item.BaseObject : value)?.ToString();
            if (!string.IsNullOrWhiteSpace(name))
                names.Add(name.Trim());
        }

        return names;
    }

    public async Task<MigrationBatchResult> CheckBulkMigrationEligibilityAsync(Stream csvStream, MigrationDirection direction)
    {
        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HeaderValidated = null,
            MissingFieldFound = null
        };

        using var reader = new StreamReader(csvStream, Encoding.UTF8);
        using var csv = new CsvReader(reader, config);

        var records = new List<MigrationCsvRow>();
        await foreach (var row in csv.GetRecordsAsync<MigrationCsvRow>())
            records.Add(row);
        var results = new List<MigrationEligibilityResult>();
        // aud-a23r. The file is one run: the forest and each excluded group are read once for all its rows.
        var directoryRun = new DirectoryLookupRun();

        foreach (var row in records)
        {
            var eligibility = await CheckEligibilityAsync(row.EmailAddress, direction, directoryRun);
            results.Add(eligibility);
        }

        var eligible = results.Count(r => r.Status == MigrationStatus.Eligible);
        // aud-a23h. An undetermined row is neither eligible nor ineligible: counted apart, and named on the page.
        var ineligible = results.Count(r => r.Status == MigrationStatus.Ineligible);
        var undetermined = results.Count(r => r.Status == MigrationStatus.Undetermined);

        return new MigrationBatchResult
        {
            BatchName = $"{DateTime.Now:yyyy-MM-dd}_{(direction == MigrationDirection.ToCloud ? "Move" : "MoveBack")}",
            Success = true,
            Direction = direction,
            EligibilityResults = results,
            TotalUsers = results.Count,
            EligibleUsers = eligible,
            IneligibleUsers = ineligible,
            UndeterminedUsers = undetermined,
            AutoStart = false,
            AutoComplete = false
        };
    }

    /// <summary>
    /// In-service protected-principal gate, enforced immediately before a migration target is
    /// written into a batch, regardless of caller or identity format. Mirrors
    /// <see cref="GroupManagementService"/>'s gate: fails closed when resolution is Unavailable
    /// or Ambiguous, and on any exception. Returns null when the target is clear to migrate, or
    /// a Fail result (whose Message is the operator-facing reason) to exclude it.
    /// </summary>
    /// <summary>
    /// Outcome of the gate for ONE target: a <paramref name="Denial"/> excluding it, or null to
    /// migrate it. <paramref name="ServicedNote"/> is set only when the target was protected and an
    /// authorised servicer overrode the exclusion; it must reach the page's audit call.
    /// aud-a23l: <paramref name="IsProtected"/> is true only when the denial IS the check's answer
    /// that the target is protected. A check that could not answer - unavailable, ambiguous, failed,
    /// thrown - says nothing either way, so its denial leaves it false; and false is the default, so
    /// a denial added later that forgets it reads "could not be verified", never a claim of protection.
    /// <paramref name="ServicedRules"/> are the rules a serviced target matched, set beside <paramref name="ServicedNote"/>:
    /// its servicer grant is decided again from them at each ask before the batch's writes.
    /// </summary>
    internal readonly record struct ProtectionGate(PermissionResult? Denial, string? ServicedNote, bool IsProtected = false,
        IReadOnlyList<string>? ServicedRules = null);

    private async Task<ProtectionGate> CheckProtectedAsync(string identity, ClaimsPrincipal? actingUser)
    {
        if (string.IsNullOrWhiteSpace(identity))
            return new(null, null);

        try
        {
            // Exchange fallback, not AD-only: an AD miss reports every cloud-only and
            // alias-addressed target as NotFound, which skipped the check entirely.
            // docs/ProtectedPrincipalGapFix-Plan.md GAP B.
            // kd-88: one protected-principal check for the mailbox's resolution and the read of its rules - one credential
            // fetch, one timing line - where each fetched the directory-read credential for itself.
            using var directoryCheck = _protectedPrincipals.BeginCheck(identity);
            var (resolved, status) = await _protectedPrincipals.ResolveWithExchangeFallbackAsync(identity);
            if (status is ProtectedPrincipalService.ResolutionStatus.Unavailable
                       or ProtectedPrincipalService.ResolutionStatus.Ambiguous)
            {
                return new(PermissionResult.Fail(status == ProtectedPrincipalService.ResolutionStatus.Ambiguous
                    ? "Identity is ambiguous - matches multiple AD users."
                    : "Protection check unavailable. Cannot verify if this mailbox is protected."), null);
            }

            if (resolved != null)
            {
                var check = await _protectedPrincipals.CheckAsync(resolved);
                if (check.CheckFailed)
                    return new(PermissionResult.Fail($"Protection check failed: {check.Reason}"), null);

                // An authorised servicer may proceed. Protection is evaluated first and never
                // weakened - this only decides whether THIS operator may migrate a target already
                // known to be protected. A null actingUser refuses, so any caller that does not
                // supply one is safe. Note this overrides only the PROTECTED verdict: an
                // Unavailable, Ambiguous or failed check above already returned, because a check
                // that could not complete does not know whether the target is protected, so there
                // is no refusal for a servicer to override.
                // A servicer entry that could not be read says nothing of the operator's grant: the mailbox IS protected,
                // and is excluded as one whose servicer entry could not be read - its own kind (IsServicerUnreadable),
                // never "could not be verified as unprotected" nor a protected principal the operator may not service.
                if (check.IsProtected)
                {
                    var (servicedNote, servicerUnreadable) = ProtectedPrincipalServicing.Servicing(
                        _servicers, actingUser, ServicerModuleId, check.MatchedRules, qualifier: identity);

                    if (servicerUnreadable)
                        return new(PermissionResult.Fail(ServicerEntryUnreadable), null, IsProtected: true);

                    if (servicedNote is null)
                        return new(PermissionResult.Fail(ProtectedMailboxRefusal), null, IsProtected: true);

                    return new(null, servicedNote, ServicedRules: check.MatchedRules.ToArray());
                }
            }

            return new(null, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Protected principal check failed for migration target {Identity} - excluding as precaution", identity);
            return new(PermissionResult.Fail($"Protection check error: {ex.Message}"), null);
        }
    }

    /// <summary>The exclusion of a protected mailbox the operator may not service, at the check and at the ask before a write.</summary>
    internal const string ProtectedMailboxRefusal = "This mailbox is a protected principal. Operation not permitted.";

    /// <summary>The exclusion of a protected mailbox whose servicer entry could not be read: a check that could not be made.</summary>
    internal const string ServicerEntryUnreadable =
        AuthorizationRecheck.Unreadable + " The protected-principal servicer entry could not be read, so whether you may migrate this protected mailbox is not known.";

    /// <summary>Whether an exclusion entry ("identity - reason") is a protected mailbox whose servicer entry could not be read.</summary>
    internal static bool IsServicerUnreadable(string entry) => entry.EndsWith(" - " + ServicerEntryUnreadable, StringComparison.Ordinal);

    /// <summary>What a create's _ProtectedExclusion row records of one exclusion, by its kind.</summary>
    internal static string ExclusionAuditReason(string entry, IReadOnlyList<string>? unverified) =>
        unverified?.Contains(entry) == true ? "Excluded - could not be verified as unprotected, not migrated"
        : IsServicerUnreadable(entry) ? "Excluded - protected principal whose servicer entry could not be read, not migrated"
        : "Excluded " + (char)0x2014 + " protected principal, not migrated"; // the em dash the row has always carried, kept so the record reads as before

    /// <summary>
    /// Splits migration targets into those clear to migrate and those excluded by the
    /// protected-principal gate. Each excluded entry is an operator-facing "identity - reason"
    /// string. Runs before any batch side effect, so a protected target never reaches the write
    /// path. The <paramref name="checker"/> seam exists for unit testing; production passes null
    /// and the real gate is used.
    /// </summary>
    /// <remarks>
    /// Servicing is decided PER TARGET, so a batch can carry a mix: some targets clear, some
    /// excluded, some protected-but-serviced. The serviced notes come back alongside the allowed
    /// list so the caller can audit each override individually - a batch-level "some target was
    /// serviced" would not say which, which is the fact an audit exists to answer.
    /// </remarks>
    /// <returns>
    /// Beside the lists above, <c>serviced</c>: each protected target an authorised servicer may migrate, with the rules
    /// it matched, so that its grant is decided again at each ask before the batch's writes.
    /// </returns>
    internal async Task<(List<string> allowed, List<string> excluded, List<string> servicedNotes, List<string> unverified,
        List<(string Target, IReadOnlyList<string> Rules)> serviced)> PartitionByProtectionAsync(
        IEnumerable<string> targets,
        ClaimsPrincipal? actingUser = null,
        Func<string, Task<ProtectionGate>>? checker = null)
    {
        checker ??= target => CheckProtectedAsync(target, actingUser);

        var allowed = new List<string>();
        var excluded = new List<string>();
        var servicedNotes = new List<string>();
        var unverified = new List<string>();
        var serviced = new List<(string Target, IReadOnlyList<string> Rules)>();

        // kd-88: one operation for the batch - every target's check shares one directory-read credential fetch.
        using var directoryRead = DirectoryReadOperation.Begin();

        foreach (var target in targets)
        {
            var gate = await checker(target);
            if (gate.Denial == null)
            {
                allowed.Add(target);
                if (!string.IsNullOrWhiteSpace(gate.ServicedNote))
                {
                    servicedNotes.Add(gate.ServicedNote!);
                    serviced.Add((target, gate.ServicedRules ?? []));
                }
            }
            else
            {
                // aud-a23l. Each exclusion is also listed by kind, so the caller can say which it is: a target whose
                // check did not answer is not a protected principal, only one not verified as unprotected.
                var entry = $"{target} - {gate.Denial.Message}";
                excluded.Add(entry);
                if (!gate.IsProtected)
                    unverified.Add(entry);
            }
        }

        return (allowed, excluded, servicedNotes, unverified, serviced);
    }

    /// <summary>
    /// Flags an eligibility result if its target is a protected principal (or protection
    /// cannot be verified - fail-closed). Sets <see cref="MigrationEligibilityResult.IsProtected"/>
    /// and <see cref="MigrationEligibilityResult.ProtectionNote"/> but never changes
    /// <see cref="MigrationEligibilityResult.Status"/>: protection is an orthogonal axis to the
    /// Exchange/AD eligibility verdict. The <paramref name="checker"/> seam exists for unit
    /// testing; production passes null and the real gate is used.
    /// </summary>
    /// <remarks>
    /// This is the ELIGIBILITY display path, not a write, so it deliberately does not service:
    /// no actingUser is taken and the flag reflects the protection verdict alone. An operator who
    /// holds the grant still sees the target flagged as protected, and the override is applied and
    /// recorded at the batch write, which is where the mutation actually happens. Flagging it as
    /// clear here would hide from the operator that they are about to use their grant.
    /// </remarks>
    internal async Task ApplyProtectionFlagAsync(
        MigrationEligibilityResult result,
        Func<string, Task<ProtectionGate>>? checker = null)
    {
        checker ??= target => CheckProtectedAsync(target, actingUser: null);

        var gate = await checker(result.EmailAddress);
        if (gate.Denial != null)
        {
            result.IsProtected = true;
            result.ProtectionNote = gate.Denial.Message;
        }
    }

    /// <param name="actingUser">
    /// REQUIRED and not defaulted: the servicer decision needs a real principal, and a default
    /// would silently make every caller that forgot it unable to service - or invite an ambient
    /// lookup, which attributes a bypass to whoever is on the thread. Null refuses.
    /// </param>
    /// <param name="permission">
    /// What the create needs of its operator (<see cref="CreatePermission"/>), with each serviced protected mailbox's
    /// grant added to it here: asked again immediately before EACH of the create's writes, on the thread that issues it
    /// (<see cref="ExchangeServiceBase.RefusalAtTheCommand"/>), after the protection checks and the name check. A
    /// refusal before <c>New-MigrationBatch</c> sends nothing and is <see cref="PermissionResult.Refused"/>; one after it
    /// leaves the batch made, and the result is the partial create it is (<see cref="CreateShortfall"/>). Null refuses.
    /// </param>
    public Task<PermissionResult> CreateMigrationBatchAsync(MigrationDirection direction, List<string> eligibleEmails, string batchName, bool autoStart, bool autoComplete,
        ClaimsPrincipal? actingUser, WritePermission? permission)
    {
        // A throw before New-MigrationBatch is sent - the target databases, the protection check, a connection the pool
        // could not hand out - leaves as a PermissionWriteNotSubmittedException, as every other Migration write's does:
        // nothing was written, and the page records it as that (CreateNeverSentRecord).
        var submission = new PermissionWriteSubmission();
        return submission.TrackAsync(() => CreateMigrationBatchAsync(direction, eligibleEmails, batchName, autoStart, autoComplete, actingUser, permission, submission));
    }

    private async Task<PermissionResult> CreateMigrationBatchAsync(MigrationDirection direction, List<string> eligibleEmails, string batchName, bool autoStart, bool autoComplete,
        ClaimsPrincipal? actingUser, WritePermission? permission, PermissionWriteSubmission submission)
    {
        string[]? targetDatabases = null;
        if (direction == MigrationDirection.ToOnPrem)
        {
            targetDatabases = MigrationTargetDatabaseSelector.Resolve(_moduleConfig, _config);
            if (targetDatabases.Length == 0)
                return PermissionResult.Fail("No on-prem target databases are configured. Check Migration:OnPremTargetDatabases or the Migration module configuration.");
        }

        // Protected-principal gate (Constitution: protected principals are off-limits to every
        // mutating module). Partition the targets BEFORE building the CSV or invoking
        // New-MigrationBatch so a protected mailbox can never reach the write path. Per owner
        // decision (2026-06-30): one protected target must not block the whole batch and the
        // exclusion must never be silent - filter the protected targets out, migrate the rest,
        // and report the exclusions back clearly.
        var (allowedEmails, excludedTargets, servicedNotes, unverifiedTargets, serviced) = await PartitionByProtectionAsync(eligibleEmails, actingUser);

        if (allowedEmails.Count == 0)
        {
            // Every target was excluded (includes the single-protected-target case). Create
            // nothing and tell the operator plainly why.
            return new PermissionResult
            {
                Success = false,
                Message = AllExcludedMessage(excludedTargets, unverifiedTargets),
                Detail = "Excluded:\n" + string.Join("\n", excludedTargets),
                ExcludedTargets = excludedTargets,
                UnverifiedTargets = unverifiedTargets
            };
        }

        // NOT retry-eligible: New-MigrationBatch plus conditional Start-/Set-MigrationBatch are
        // multiple writes; New- is not idempotent (retry would duplicate or collide on the batch
        // name). A dead session discards; what the writes came to is kept in `progress`, so a batch
        // that was created is never reported as a plain failure by a later write's error.
        var progress = new BatchCreateProgress();
        var nameCheck = default(BatchNameCheck);
        var threwOnceSent = false;

        // Everything the writes are allowed on: the operator's permission, and each serviced protected mailbox's grant,
        // decided again of the operator as read at each ask from the servicer entry as it stands then - one command
        // covers every mailbox, so a grant that no longer holds refuses the write. The notes of the grants that held at
        // the ask before New-MigrationBatch are the ones its record carries.
        var notesNow = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var needed = permission;
        foreach (var (target, rules) in serviced)
            needed = needed?.Also(ask => Task.FromResult(ServicedMailboxRecheck(ask.Operator, target, rules, notesNow)));
        var recheck = new CommandRecheck(needed?.ForTarget(CreateTarget), _logger, MigrationCreateWrite);

        // A throw out of the run once a write may have been sent comes from outside the writes - each of those is
        // settled where it is made (CreateStep). It is made a result here, where what the create recorded of its
        // steps, its mailboxes and its exclusions is at hand, so none of that is lost with the throw. A log that
        // fails does not lose it either.
        async Task<PermissionResult> KnownIfItThrows(Func<Task<PermissionResult>> run)
        {
            try
            {
                return await run();
            }
            catch (Exception ex) when (submission.Submitted)
            {
                threwOnceSent = true;
                try
                {
                    _logger.LogError(ex, "The create of {Batch} threw once a write may have been sent; what it recorded of its steps is reported", batchName);
                }
                catch (Exception)
                {
                    // The log failed: what is known of the create is reported all the same.
                }

                return CreateThrewOnceSent(ex, batchName, autoStart, autoComplete, progress, allowedEmails.Count, nameCheck.Free, CreatedMessage, Details);
            }
        }

        // The ask before an option's write, once the batch was made and that write's command built: a refusal leaves that
        // write and every one after it unsent, recorded as the step the create stopped at, with why.
        bool StoppedBefore(PowerShell ps, BatchCreateStep step)
        {
            if (RefusalAtTheCommand(recheck) is null)
                return false;

            ps.Commands.Clear();
            progress.FailedAt = step;
            progress.Reason = CreateStoppedBy(recheck.Refusal!);
            return true;
        }

        var result = await KnownIfItThrows(() => RunAsync((ps, tracker) =>
        {
            // The name first, on this connection, before anything is sent. A batch that already goes by it is somebody
            // else's - the page defaults the name to the address and takes typed ones, a wave's name reused - so the
            // create is refused here, with nothing written, and never left to Exchange's refusal to be recognised.
            // Nor is it sent on a session the read found dead: Exchange could not be reached, and nothing was sent.
            nameCheck = CheckBatchName(ps, tracker, batchName);
            if (nameCheck.Stopped(batchName) is { } stopped)
                throw new InvalidOperationException(stopped);

            // Create CSV content in memory, and the command, before the ask: the ask is the last step before the send.
            var csvContent = "EmailAddress\r\n" + string.Join("\r\n", allowedEmails);
            var csvBytes = Encoding.UTF8.GetBytes(csvContent);

            if (direction == MigrationDirection.ToCloud)
            {
                ps.AddCommand("New-MigrationBatch")
                  .AddParameter("Name", batchName)
                  .AddParameter("SourceEndpoint", _hybridEndpoint)
                  .AddParameter("TargetDeliveryDomain", _cloudTargetDomain)
                  .AddParameter("CSVData", csvBytes)
                  .AddParameter("NotificationEmails", _adminNotificationEmails)
                  .AddParameter("ErrorAction", "Stop");
            }
            else // ToOnPrem
            {
                ps.AddCommand("New-MigrationBatch")
                  .AddParameter("Name", batchName)
                  .AddParameter("TargetEndpoint", _hybridEndpoint)
                  .AddParameter("TargetDeliveryDomain", _onPremTargetDomain)
                  .AddParameter("TargetDatabases", targetDatabases!)
                  .AddParameter("CSVData", csvBytes)
                  .AddParameter("NotificationEmails", _adminNotificationEmails)
                  .AddParameter("ErrorAction", "Stop");
            }

            progress.SentAtUtc = UtcNow(); // read before the ask and the send: the time a batch this attempt creates is created at or after

            // The operator's permission asked again immediately before each write, on this thread, after the protection
            // checks, the name check and the command's building: a refusal sends that write and none after it.
            if (RefusalAtTheCommand(recheck) is not null)
            {
                ps.Commands.Clear();
                progress.SentAtUtc = null; // nothing was sent
                return;
            }

            submission.Submitting(); // the first write command is invoked next
            Collection<PSObject> made;
            try
            {
                made = CreateStep(ps, tracker, BatchCreateStep.Created, progress);
            }
            finally
            {
                // The notes of the grants that held at the ask just made: the ones the create's record carries.
                var heldAtTheAsk = serviced.Select(mailbox => notesNow.TryGetValue(mailbox.Target, out var note) ? note : null).ToList();
                if (heldAtTheAsk.All(note => note is not null))
                {
                    servicedNotes.Clear();
                    servicedNotes.AddRange(heldAtTheAsk!);
                }
            }

            if (!autoStart && !autoComplete)
                return;

            // The options go to the batch this create made, by the GUID its answer gave it (CreatedBatchGuid). An answer
            // that gives none leaves them unsent, the create partial: made, its options not applied.
            if (CreatedBatchGuid(made, batchName) is not { } madeGuid)
            {
                progress.FailedAt = autoStart ? BatchCreateStep.Started : BatchCreateStep.AutoCompleteSet;
                progress.Reason = NoCreatedBatchIdentity;
                return;
            }

            var madeIdentity = madeGuid.ToString();

            // Auto-start if requested
            if (autoStart)
            {
                ps.AddCommand("Start-MigrationBatch")
                  .AddParameter("Identity", madeIdentity)
                  .AddParameter("ErrorAction", "Stop");
                if (StoppedBefore(ps, BatchCreateStep.Started))
                    return;

                CreateStep(ps, tracker, BatchCreateStep.Started, progress);
            }

            // Auto-complete if requested
            if (autoComplete)
            {
                ps.AddCommand("Set-MigrationBatch")
                  .AddParameter("Identity", madeIdentity)
                  // A PAST time is the Exchange idiom for "finalise at the first opportunity".
                  // Deliberate here: this is the auto-complete the operator ticked at creation.
                  // S8 separated this from a real schedule - see
                  // ScheduleMigrationBatchCompletionAsync, which is the only writer of a FUTURE
                  // CompleteAfter and refuses a past one.
                  .AddParameter("CompleteAfter", DateTime.Now.AddHours(-1))
                  .AddParameter("ErrorAction", "Stop");
                if (StoppedBefore(ps, BatchCreateStep.AutoCompleteSet))
                    return;

                CreateStep(ps, tracker, BatchCreateStep.AutoCompleteSet, progress);
            }

        }, () => (CreatedMessage(), Details())));

        // What a create every write of which was accepted says.
        string CreatedMessage()
        {
            if (autoStart && allowedEmails.Count == 1)
                return $"Mailbox \"{allowedEmails[0]}\" migration is in progress. Please monitor it in the portal.";
            if (autoStart)
                return $"Migration batch '{batchName}' with {allowedEmails.Count} user(s) is in progress. Please monitor it in the portal.";
            if (allowedEmails.Count == 1)
                return $"Mailbox \"{allowedEmails[0]}\" migration batch created. Please monitor it in the portal.";
            return $"Migration batch '{batchName}' created successfully with {allowedEmails.Count} user(s). Please monitor it in the portal.";
        }

        // The batch and every mailbox in it, for a create that succeeded and for one that left a batch behind alike:
        // the mailboxes named are the ones in the batch that exists. A create that stopped part-way (stopped) says of
        // the batch and of each option what was asked for AND what became of it: the options as ticked, alone, would
        // read as applied.
        string Details(PermissionResult? stopped = null)
        {
            var details = $@"Batch Name: {batchName}
Direction: {direction}
On-Prem Target Databases: {(targetDatabases == null || targetDatabases.Length == 0 ? "N/A" : string.Join(", ", targetDatabases))}
Users: {string.Join(", ", allowedEmails)}
Count: {allowedEmails.Count}
" + (stopped is null
                ? $@"Auto-Start: {autoStart}
Auto-Complete: {autoComplete}"
                : $@"Batch: {BatchOutcome(stopped)}
Auto-Start: {OptionOutcome(autoStart, BatchCreateStep.Started, stopped)}
Auto-Complete: {OptionOutcome(autoComplete, BatchCreateStep.AutoCompleteSet, stopped)}");

            if (excludedTargets.Count > 0)
            {
                // aud-a23p. Only protected: the header and the escalation line as before; otherwise each kind counted, and
                // the advice for the kinds present. It said "protected principals" of every exclusion.
                var (header, advice) = unverifiedTargets.Count == 0 && !excludedTargets.Any(IsServicerUnreadable)
                    ? ($"EXCLUDED - protected principals, NOT migrated ({excludedTargets.Count}):", "Escalate these to an administrator outside this tool if migration is required.")
                    : ($"EXCLUDED, NOT migrated ({excludedTargets.Count}) - {ExclusionSummary(excludedTargets, unverifiedTargets)}", ExclusionAdvice(excludedTargets, unverifiedTargets));
                details += $@"

{header}
{string.Join("\n", excludedTargets)}
{advice}";
            }

            details += @"

Monitor progress in the Exchange Admin Center at:
https://admin.exchange.microsoft.com/#/migration";

            return details;
        }

        // A write that failed after the batch was created, or one whose answer never came back, is not the plain failure
        // RunAsync made of its error: the batch exists, or may, and the result says so and names it.
        // A create that threw once sent is already what it recorded of its steps (CreateThrewOnceSent).
        // The operator's permission refused at one of the create's writes: before New-MigrationBatch nothing was sent, and
        // the refusal is the result; after it the batch exists, and the create is the partial one it is - what was made,
        // and the option the refusal left unsent (StoppedBefore) - never "nothing was written".
        if (!threwOnceSent && recheck.Refusal is { } refused)
        {
            // Refused before anything was sent: the exclusions already decided are kept on the refusal, to be recorded beside it.
            if (!progress.Done.Contains(BatchCreateStep.Created))
                return excludedTargets.Count > 0
                    ? WithProtectionOutcome(PermissionResult.Refused(refused), excludedTargets, null, unverifiedTargets)
                    : PermissionResult.Refused(refused);
            result = CreateShortfall(batchName, allowedEmails.Count, autoStart, autoComplete, progress, Details, nameWasFree: nameCheck.Free)!;
        }
        else if (!threwOnceSent && !result.Success && nameCheck.Stopped(batchName) is { } notSent)
            result = CreateNotSent(notSent); // the name check stopped it: nothing was sent, and the result says so
        else if (!threwOnceSent && !result.Success
            && CreateShortfall(batchName, allowedEmails.Count, autoStart, autoComplete, progress, Details, result.Detail, nameCheck.Free) is { } shortfall)
            result = shortfall;
        else if (!threwOnceSent && result.Success && progress.FailedAt is not null
            && CreateShortfall(batchName, allowedEmails.Count, autoStart, autoComplete, progress, Details, nameWasFree: nameCheck.Free) is { } withheld)
            result = withheld; // made, and its options withheld: the answer gave no GUID to send them by

        // A name that could not be checked did not stop the create, and whatever the create came to says so: without the
        // check, a batch found under that name cannot be told from one that was already there.
        if (nameCheck.NotChecked is { } notChecked)
        {
            var said = result.Message.TrimEnd();
            var stop = said.Length == 0 || said[^1] is '.' or '!' or '?' ? "" : ".";
            result = result.WithMessage($"{said}{stop} {BatchNameNotChecked(batchName, notChecked)}");
        }

        // Every serviced override in the batch, one line each, so the audit names which targets
        // were overridden rather than only that some were. Null when nothing was serviced.
        var servicedSummary = servicedNotes.Count > 0 ? string.Join("\n", servicedNotes) : null;

        // Carry the protected-principal exclusions back to the caller so the page and the admin
        // notification can surface them. RunAsync builds the result; re-wrap to attach the list
        // (and prepend a clear note to the success message) without losing anything else.
        if (excludedTargets.Count > 0 || servicedSummary != null)
        {
            return WithProtectionOutcome(result, excludedTargets, servicedSummary, unverifiedTargets);
        }

        return result;
    }

    /// <summary>
    /// The clock a create reads the time of its attempt from, just before its first write is sent - the time an
    /// unknown create's message tells a batch found under its name by - and a schedule reads "now" from, at the page and
    /// again immediately before its command. A test sets it.
    /// </summary>
    internal Func<DateTime> UtcNow { get; set; } = static () => DateTime.UtcNow;

    /// <summary>
    /// What the read of a batch's name came to, made before its create is sent: a batch already goes by it
    /// (<paramref name="TakenBy"/>, what Exchange reported of that batch); the read could not be made
    /// (<paramref name="NotChecked"/>, why); or neither - Exchange answered that it holds no batch of that name.
    /// </summary>
    /// <param name="Unreachable">
    /// The read failed in a way that shows its session failed or its answer never came back (why): the create is not
    /// sent on that session, and nothing was sent.
    /// </param>
    internal readonly record struct BatchNameCheck(string? TakenBy, string? NotChecked, string? Unreachable = null)
    {
        /// <summary>The name was read and no batch goes by it.</summary>
        public bool Free => TakenBy is null && NotChecked is null && Unreachable is null;

        /// <summary>What the create is told when the check stops it before anything is sent; null when the create goes on.</summary>
        public string? Stopped(string batchName) =>
            TakenBy is { } holder ? BatchNameTaken(batchName, holder)
            : Unreachable is { } why ? BatchNameUnreachable(why)
            : null;
    }

    // The name check of a create: Get-MigrationBatch for exactly that name, on the create's own connection. Exchange's own
    // "no such batch" about that name (IsNotFoundOf) is the name being free. A batch that comes back carrying the name
    // is the name taken. Any other failure is the read not made - never "free". One that shows the session failed
    // or the answer was lost stops the create, with nothing sent (ShowsTheSessionFailed). One Exchange answered on a
    // session that still answers lets the create go on, and its result says the name was not checked. Never throws;
    // what its invoke classified is carried to the operation's tracker.
    private static BatchNameCheck CheckBatchName(PowerShell ps, ConnectionErrorTracker operation, string batchName)
    {
        var own = new ConnectionErrorTracker();
        ps.AddCommand("Get-MigrationBatch")
          .AddParameter("Identity", batchName)
          .AddParameter("ErrorAction", "Stop");
        try
        {
            // Free is Exchange's "no such object" about this name - the error names it, or names nothing - or an answer
            // with no batch in it. A not-found that names something else says nothing of the name: the read not made.
            Collection<PSObject> found;
            try
            {
                found = InvokeOptional(ps, own);
            }
            catch (Exception ex) when (IsNotFoundOf(ex, batchName))
            {
                return default;
            }

            if (found.Count == 0)
                return default;

            // Taken is a batch that carries the name asked. Batches of which none does - a wildcard, an identity
            // Exchange resolved to something else - say nothing of the name: it was not checked.
            var holder = found.FirstOrDefault(batch => CarriesTheName(batch, batchName));
            if (holder is null)
                return new BatchNameCheck(null, $"Exchange answered with {found.Count} batch(es), none of them named '{batchName}'");

            var status = holder.Properties["Status"]?.Value?.ToString()?.Trim();
            return new BatchNameCheck(string.IsNullOrEmpty(status) ? "no status reported" : $"status {status}", null);
        }
        catch (Exception ex)
        {
            var why = ResolveFailure(ex).primary.Trim().TrimEnd('.');
            return ShowsTheSessionFailed(ex, own) ? new BatchNameCheck(null, null, why) : new BatchNameCheck(null, why);
        }
        finally
        {
            operation.HasConnectionError |= own.HasConnectionError;
            operation.HasRetriablePrecheckError |= own.HasRetriablePrecheckError;
        }
    }

    // Whether a batch Exchange returned goes by the name asked: its Identity - what the module names a batch by
    // everywhere - or its Name, compared as text, ignoring case.
    private static bool CarriesTheName(PSObject batch, string batchName) =>
        new[] { "Identity", "Name" }.Any(property =>
            string.Equals(batch.Properties[property]?.Value?.ToString()?.Trim(), batchName.Trim(), StringComparison.OrdinalIgnoreCase));

    // What a failed read shows of the session it ran on, by its structure and none of its words: no answer came back
    // (FailureReading.AnswerLost), or the pre-flight error says the session is not connected. A create is not sent on
    // such a session. An error that came back and shows neither - answered, or undecided, whatever words it carries, a
    // batch named after an address holding "connection" or "session" included - is a read Exchange did not make good,
    // on a session that still answers.
    private static bool ShowsTheSessionFailed(Exception ex, ConnectionErrorTracker own) =>
        ReadFailure(ex, own) == FailureReading.AnswerLost
        || own.HasRetriablePrecheckError
        || ExoConnectionPool.IsRetriablePrecheckError(ex);

    /// <summary>What a create is told when Exchange could not be reached to check its name: nothing was sent.</summary>
    internal static string BatchNameUnreachable(string why) =>
        $"Exchange could not be reached to check the batch name, so nothing was sent: {why}. Try again.";

    /// <summary>The step a create's record names (<c>refusedAt</c>) when its name check stopped it before anything was sent.</summary>
    internal const string BatchNameCheckStep = "BatchNameCheck";

    /// <summary>What a create's mail says was applied when nothing was sent to Exchange.</summary>
    internal const string NothingSentApplied = "Nothing: nothing was sent to Exchange";

    /// <summary>
    /// The result of a create its name check stopped before anything was sent: a failure that carries the step that
    /// stopped it (<see cref="PermissionResult.RefusedBeforeWrite"/>), so the page records, mails and shows it as a
    /// refusal before any write - never as a create Exchange was sent and refused.
    /// </summary>
    internal static PermissionResult CreateNotSent(string message) =>
        new() { Success = false, Message = message, RefusedBeforeWrite = BatchNameCheckStep };

    /// <summary>The refusal of a create whose name a batch already goes by: nothing was sent, and what to do.</summary>
    /// <remarks>
    /// It says what is known - a batch of that name was there before this attempt - and not whose it is: after an
    /// earlier attempt under the same name whose answer was lost, the batch found may be the one that attempt made.
    /// </remarks>
    internal static string BatchNameTaken(string batchName, string existing) =>
        $"A migration batch named '{batchName}' was already there before this attempt ({existing}), and nothing was sent to Exchange. "
        + "If an earlier attempt of yours under this name could not be confirmed, that batch may be the one it made: "
        + "check it in Migration Status by its creation time and its mailboxes. Otherwise choose another batch name.";

    /// <summary>What a create's result says when the name could not be checked before it was sent.</summary>
    internal static string BatchNameNotChecked(string batchName, string why) =>
        $"Whether a batch named '{batchName}' already existed could not be checked before the create was sent: {why}.";

    /// <summary>
    /// How to tell whether a batch found under the create's name is the one a create of unknown outcome made. Said
    /// wherever such a create points the operator at Migration Status: the name alone does not make it this one - the
    /// page defaults a name to the address and takes typed ones - and a batch that was already there must not be acted on.
    /// </summary>
    internal static string HowToTellItIsThisBatch(string createdWhen, string holding) =>
        $"A batch listed under that name is this one only if it was created {createdWhen} and holds {holding}; "
        + "one that was already there before this attempt is not this one, and must not be started or deleted on the strength of this message.";

    /// <summary>The writes a create makes, in the order it makes them, each named for what it leaves behind.</summary>
    internal enum BatchCreateStep { Created, Started, AutoCompleteSet }

    /// <summary>
    /// What one create's writes came to: the ones Exchange accepted, and - when one failed - which, why, and whether the
    /// failure was its session's, so that Exchange may have accepted it all the same.
    /// </summary>
    internal sealed class BatchCreateProgress
    {
        public List<BatchCreateStep> Done { get; } = [];

        public BatchCreateStep? FailedAt { get; set; }

        /// <summary>The failed write was sent and its failure shows no refusal: whether it took is not known.</summary>
        public bool OutcomeUnknown { get; set; }

        /// <summary>
        /// What left the outcome unknown, in words: no answer came back, or an error did that does not show whether the
        /// command took effect. Null when the outcome is known.
        /// </summary>
        public string? UnknownBecause { get; set; }

        public string? Reason { get; set; }

        /// <summary>When the create's first write was handed to Exchange; null when it never was.</summary>
        public DateTime? SentAtUtc { get; set; }
    }

    // One write of a create. Invoke, as every Migration write: it fails on HadErrors too. A failure is recorded with its
    // step before it goes on to RunAsync - the cmdlet's own words, and whether it was the session's (OutcomeUnknown, the
    // rule every other write here is read by) - and what its own invoke classified is carried to the operation's
    // tracker, so the pool still discards a dead session. Returns what the write answered: the create's is the batch it made.
    private static Collection<PSObject> CreateStep(PowerShell ps, ConnectionErrorTracker operation, BatchCreateStep step, BatchCreateProgress progress)
    {
        var own = new ConnectionErrorTracker();
        Collection<PSObject> answer;
        try
        {
            answer = Invoke(ps, own);
        }
        catch (Exception ex)
        {
            progress.FailedAt = step;
            progress.OutcomeUnknown = OutcomeUnknown(ex, own);
            progress.UnknownBecause = progress.OutcomeUnknown ? UnknownOutcomeCause(ex, own) : null;
            progress.Reason = ResolveFailure(ex).primary;
            throw;
        }
        finally
        {
            operation.HasConnectionError |= own.HasConnectionError;
            operation.HasRetriablePrecheckError |= own.HasRetriablePrecheckError;
        }

        progress.Done.Add(step);
        return answer;
    }

    /// <summary>
    /// The GUID of the batch a create made, read from what <c>New-MigrationBatch</c> answered: its <c>BatchGuid</c> property,
    /// on the answer's object that carries the create's name - one GUID, not empty - or null when the answer gives none.
    /// The create's follow-ups are sent by it: Set-MigrationBatch's documentation names "GUID (the BatchGuid property
    /// value)" among the values its Identity takes, and Start-MigrationBatch's Identity is of the same type. A name the
    /// operator typed is never used for them: another batch can be made under it between the create and its follow-up.
    /// </summary>
    internal static Guid? CreatedBatchGuid(IEnumerable<PSObject> answer, string batchName)
    {
        var guids = answer
            .Where(batch => batch is not null && CarriesTheName(batch, batchName))
            .Select(batch => batch.Properties["BatchGuid"]?.Value is { } value
                && Guid.TryParse((value is PSObject wrapped ? wrapped.BaseObject : value).ToString(), out var guid)
                && guid != Guid.Empty ? guid : (Guid?)null)
            .ToList();
        return guids.Count > 0 && guids.All(guid => guid is not null) && guids.Distinct().Count() == 1 ? guids[0] : null;
    }

    /// <summary>Why a create's options were not sent when its answer gave no batch GUID to send them by.</summary>
    internal const string NoCreatedBatchIdentity =
        "Exchange's answer to the create did not give the batch's GUID, so it was not sent: sent by the batch's name it could reach another batch made under that name since";

    /// <summary>
    /// The result of a create that failed at a write and may have left a batch behind, or null when it left none: the
    /// first write refused by Exchange, which the caller reports as the plain failure it is.
    /// </summary>
    /// <remarks>
    /// Never a success. A batch that exists with a later write refused is partial: its message begins "Partial:", names
    /// the batch, says it exists and what it has not done, and what to do. A write whose failure shows no refusal is
    /// unknown: the message says which write, and which of the two it was - no answer came back, or an error did that
    /// does not show whether the command took effect, quoted either way - and the result carries it as unconfirmed, so
    /// it is filed Undetermined and never read as "nothing happened". The writes Exchange accepted and the one left unknown are carried in
    /// <see cref="PermissionResult.AppliedRights"/> and <see cref="PermissionResult.UnconfirmedRights"/>, by step name;
    /// <see cref="CreateOutcomeOf"/> reads them back.
    /// </remarks>
    /// <param name="detailOf">
    /// The batch and the mailboxes in it, as a create's Detail lists them, for the result built here - it is handed that
    /// result, so its lines say what became of the batch and of each option (<see cref="OptionOutcome"/>).
    /// </param>
    /// <param name="exchangeAlsoReported">
    /// The failed write's further error lines, which the plain failure carried as its Detail: they are kept, after the
    /// batch's own lines, so the result this one replaces loses nothing Exchange said.
    /// </param>
    /// <param name="nameWasFree">
    /// The create's name was read before it was sent and no batch went by it (<see cref="BatchNameCheck.Free"/>): said
    /// when the create's own outcome is unknown, since it is what makes a batch found under that name likely this one.
    /// </param>
    internal static PermissionResult? CreateShortfall(string batchName, int mailboxes, bool autoStart, bool autoComplete, BatchCreateProgress progress,
        Func<PermissionResult, string?>? detailOf = null, string? exchangeAlsoReported = null, bool nameWasFree = false)
    {
        if (progress.FailedAt is not { } failedAt)
            return null;

        var created = progress.Done.Contains(BatchCreateStep.Created);
        if (!created && !progress.OutcomeUnknown)
            return null;

        var reason = (progress.Reason ?? "no reason was given").Trim().TrimEnd('.');
        var started = progress.Done.Contains(BatchCreateStep.Started);
        var batch = $"migration batch '{batchName}' was created with {mailboxes} mailbox(es)";
        var theBatch = $"Migration batch '{batchName}' was created with {mailboxes} mailbox(es)";
        // The shared wording, as the failure's structure reads: no answer came back, or an error did that shows no outcome.
        // The weaker claim when the step did not say which.
        var because = progress.UnknownBecause ?? ErrorShowsNoOutcome;
        const string notAgain = "Do not create it again.";
        var notSet = autoComplete ? " Auto-complete was not set, so it will not complete by itself." : "";

        // When the create's own answer is lost, the writes after it were never sent: a batch that was created has none of
        // what was ticked, and the operator is told to do only what was ticked - never to start a batch nobody asked to
        // have started. And a batch found under the create's name is not said to be this one: the name does not make it
        // so. The message says how to tell, and that one which was already there is not to be touched on its say-so.
        var (neverSent, ifThisOne) = (autoStart, autoComplete) switch
        {
            (true, true) => (" Auto-start and auto-complete were never sent, so a batch that was created has not started and will not complete by itself.",
                "start it there with Resume and complete it there once it has synced, or delete it."),
            (true, false) => (" Auto-start was never sent, so a batch that was created has not started.",
                "start it there with Resume, or delete it."),
            (false, true) => (" Auto-complete was never sent, so a batch that was created will not complete by itself.",
                "complete it there once it has synced, or delete it."),
            _ => ("", "it needs nothing more: do not create it again."),
        };
        var checkedFree = nameWasFree ? " No batch of that name existed when it was checked just before the create was sent." : "";

        var message = (failedAt, progress.OutcomeUnknown) switch
        {
            (BatchCreateStep.Created, _) =>
                $"Whether migration batch '{batchName}' was created could not be confirmed: {because} ({reason}).{neverSent}{checkedFree} "
                + $"Look for it in Migration Status before creating it again. {HowToTellItIsThisBatch(CreatedWhen(progress), Holding(mailboxes))} "
                + $"If it is this one, {ifThisOne}",
            (BatchCreateStep.Started, false) =>
                $"Partial: {batch} but NOT started: {reason}. The batch exists and has not started.{notSet} "
                + $"Start it from Migration Status with Resume, or delete it there. {notAgain}",
            (BatchCreateStep.Started, true) =>
                $"{theBatch}, but whether it started could not be confirmed: {because} ({reason}). The batch exists.{notSet} "
                + $"Check its status in Migration Status and start it there with Resume if it has not started. {notAgain}",
            (_, false) =>
                $"Partial: {batch}{(started ? " and told to start" : "")}, but auto-complete was NOT set: {reason}. "
                + $"The batch exists{(started ? "" : " and has not been started")} and will not complete by itself. "
                + $"Complete it from Migration Status once it has synced. {notAgain}",
            _ =>
                $"{theBatch}{(started ? " and told to start" : "")}, but whether auto-complete was set could not be confirmed: {because} ({reason}). "
                + $"The batch exists{(started ? "" : " and has not been started")}. "
                + $"Check it in Migration Status and complete it there once it has synced if it does not complete by itself. {notAgain}",
        };

        var result = new PermissionResult
        {
            Success = false,
            Message = message,
            AppliedRights = progress.Done.Select(step => step.ToString()).ToList(),
            UnconfirmedRights = progress.OutcomeUnknown ? [failedAt.ToString()] : null,
        };
        var detail = detailOf?.Invoke(result);
        return WithDetail(result, string.IsNullOrWhiteSpace(exchangeAlsoReported) ? detail : $"{detail}\n\nExchange also reported:\n{exchangeAlsoReported.Trim()}");
    }

    /// <summary>
    /// What became of the batch itself at a create, for the Detail, the record and the mail: created; not confirmed
    /// created - the create's own answer never came back; or not created.
    /// </summary>
    internal static string BatchOutcome(PermissionResult result) =>
        result.Success || result.AppliedRights?.Contains(nameof(BatchCreateStep.Created)) == true ? "created"
        : result.UnconfirmedRights?.Contains(nameof(BatchCreateStep.Created)) == true ? "NOT confirmed created"
        : "NOT created";

    /// <summary>
    /// What became of one option the operator ticked at a create - auto-start, auto-complete - said beside the fact that
    /// it was asked for: an option as ticked, alone, reads as applied. Not requested; requested and applied; requested
    /// and not confirmed - its write's answer never came back; requested and not applied - Exchange refused it, or it
    /// was never sent because a write before it failed.
    /// </summary>
    internal static string OptionOutcome(bool requested, BatchCreateStep step, PermissionResult result) =>
        !requested ? "not requested"
        : result.Success || result.AppliedRights?.Contains(step.ToString()) == true ? "requested and applied"
        : result.UnconfirmedRights?.Contains(step.ToString()) == true ? "requested, NOT confirmed"
        : "requested, NOT applied";

    /// <summary>
    /// The rows of a create's mail that say what was asked for and what was done. A create that succeeded, or made
    /// nothing, has the one Options row it always had. A partial or undetermined one has two: the options requested, and
    /// what was applied - of the batch and of each option.
    /// </summary>
    internal static IReadOnlyList<KeyValuePair<string, string>> CreateOptionRows(PermissionResult result, bool autoStart, bool autoComplete, string exclusionNote)
    {
        var ticked = $"AutoStart:{autoStart} AutoComplete:{autoComplete}{exclusionNote}";
        return CreateOutcomeOf(result) switch
        {
            BatchCreateOutcome.Partial or BatchCreateOutcome.Undetermined =>
            [
                new("Options requested", ticked),
                new("Applied", $"Batch: {BatchOutcome(result)}; AutoStart: {OptionOutcome(autoStart, BatchCreateStep.Started, result)}; AutoComplete: {OptionOutcome(autoComplete, BatchCreateStep.AutoCompleteSet, result)}"),
            ],
            // Stopped before anything was sent: the rows a create that threw before its first write is mailed with.
            BatchCreateOutcome.NotSent => [new("Options requested", ticked), new("Applied", NothingSentApplied)],
            _ => [new("Options", ticked)],
        };
    }

    /// <summary>
    /// How the bulk create's mail counts its mailboxes: a bare count reads as mailboxes being moved, so a partial or
    /// undetermined create says what they are in - and says only what is known of it. A later write Exchange refused:
    /// the batch exists and is not as requested. A later write whose answer was lost: the batch exists, and it may be
    /// exactly as requested - whether it is is not confirmed. The create's own answer lost: its creation is not confirmed.
    /// </summary>
    internal static string CreateMailboxesText(PermissionResult result, int mailboxes) => CreateOutcomeOf(result) switch
    {
        BatchCreateOutcome.Partial => $"{mailboxes} users, in a batch that exists and is not as requested",
        BatchCreateOutcome.Undetermined when BatchOutcome(result) == "created" =>
            $"{mailboxes} users, in a batch that exists; whether it is as requested is not confirmed",
        BatchCreateOutcome.Undetermined => $"{mailboxes} users, in a batch whose creation is not confirmed",
        _ => $"{mailboxes} users",
    };

    /// <summary>What a create came to, for the page, the record and the mail.</summary>
    internal enum BatchCreateOutcome { Created, Partial, Undetermined, Failed, NotSent }

    /// <summary>
    /// A create's result read as one of five: created; partial - a batch exists and a later write was refused;
    /// undetermined - a write's answer never came back; failed - Exchange was sent the create and answered with a refusal;
    /// not sent - a check stopped it before any write (<see cref="PermissionResult.RefusedBeforeWrite"/>).
    /// </summary>
    internal static BatchCreateOutcome CreateOutcomeOf(PermissionResult result) =>
        result.Success ? BatchCreateOutcome.Created
        : result.RefusedBeforeWrite is not null ? BatchCreateOutcome.NotSent
        : result.Unconfirmed ? BatchCreateOutcome.Undetermined
        : result.AppliedRights is { Count: > 0 } ? BatchCreateOutcome.Partial
        : BatchCreateOutcome.Failed;

    /// <summary>
    /// What the create's record carries beside its result: the serviced override, as before, and - for a create that is
    /// partial or undetermined - which it is, the writes Exchange accepted and the one left unknown; for one a check
    /// stopped before anything was sent, that nothing was attempted and the step that refused. Null when there is
    /// nothing to add.
    /// </summary>
    /// <remarks>
    /// An undetermined create is filed under that result: the row's method takes success or failure only, and the extra
    /// is merged last, so the result set here is the row's - the move the Blocked Senders page makes for its own. A
    /// partial create stays filed Failed, as a partial permission change is, its error beginning "Partial:".
    /// </remarks>
    /// <param name="autoStart">Whether auto-start was ticked: the row's own autoStart, which says what was asked for.</param>
    /// <param name="autoComplete">Whether auto-complete was ticked: the row's own autoComplete, likewise.</param>
    internal static Dictionary<string, object?>? CreateAuditExtra(PermissionResult result, bool autoStart, bool autoComplete)
    {
        var extra = ProtectedPrincipalServicing.Extra(result.ServicedNote);
        var outcome = CreateOutcomeOf(result);
        if (outcome is not (BatchCreateOutcome.Partial or BatchCreateOutcome.Undetermined or BatchCreateOutcome.NotSent))
            return extra;

        extra = extra is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(extra);
        if (outcome == BatchCreateOutcome.NotSent)
        {
            // A refusal before any write, in the convention every refusal is recorded in and by its one builder:
            // nothing attempted, and the step that refused.
            foreach (var field in SelfGrantRefusalRecord.RefusalExtra(result.RefusedBeforeWrite!))
                extra[field.Key] = field.Value;
            return extra;
        }

        extra["outcome"] = outcome.ToString();
        // The row's autoStart and autoComplete are what was ticked. What became of the batch and of each is said beside
        // them, so the row is not read as a batch that started or will complete by itself when it did not.
        extra["batchCreated"] = BatchOutcome(result);
        extra["autoStartOutcome"] = OptionOutcome(autoStart, BatchCreateStep.Started, result);
        extra["autoCompleteOutcome"] = OptionOutcome(autoComplete, BatchCreateStep.AutoCompleteSet, result);
        extra["stepsDone"] = (result.AppliedRights ?? []).ToArray();
        if (result.Unconfirmed)
        {
            extra["stepsUnconfirmed"] = result.UnconfirmedRights!.ToArray();
            extra["result"] = "Undetermined";
        }

        return extra;
    }

    /// <summary>
    /// What the record and the mail say of a create whose call threw before anything was sent
    /// (<see cref="PermissionWriteNotSubmittedException"/>), where a batch or mailbox action's throw is recorded by the
    /// page's AuditedIfItThrows: nothing was written. The cause in its own words, looked for inside the not-sent wrapper.
    /// </summary>
    internal static string CreateNeverSentRecord(PermissionWriteNotSubmittedException ex) =>
        $"Nothing was written: the create failed before anything was sent to Exchange: {ResolveFailure(ex.InnerException ?? ex).primary.Trim().TrimEnd('.')}.";

    /// <summary>
    /// The result of a create whose call threw once its first write may have been sent. The throw came from outside the
    /// writes themselves - each of those is settled where it is made (<see cref="CreateStep"/>) - so nothing says how far
    /// the create got beyond what it recorded: the steps it recorded as accepted stay done, and every other step that
    /// was asked for is unconfirmed. With nothing recorded (<paramref name="progress"/> null - the page's own catch,
    /// which has none) the batch and each ticked option are unconfirmed. An undetermined result like any other, so the
    /// page shows, records and mails it as one, with what was asked for and what is not known of it; never the plain
    /// failure of a create Exchange refused. When every step asked for was recorded as accepted, the batch is as
    /// requested and the result is the success it was, saying that the call then failed.
    /// </summary>
    /// <param name="mailboxes">How many mailboxes the create was sent with; null when the caller cannot say.</param>
    /// <param name="nameWasFree">As <see cref="CreateShortfall"/>'s.</param>
    /// <param name="createdMessage">What the create says when every write was accepted.</param>
    /// <param name="detailOf">As <see cref="CreateShortfall"/>'s.</param>
    internal static PermissionResult CreateThrewOnceSent(Exception ex, string batchName, bool autoStart, bool autoComplete,
        BatchCreateProgress? progress = null, int? mailboxes = null, bool nameWasFree = false,
        Func<string>? createdMessage = null, Func<PermissionResult?, string?>? detailOf = null)
    {
        var cause = ResolveFailure(ex).primary.Trim().TrimEnd('.');
        var asked = new List<BatchCreateStep> { BatchCreateStep.Created };
        if (autoStart)
            asked.Add(BatchCreateStep.Started);
        if (autoComplete)
            asked.Add(BatchCreateStep.AutoCompleteSet);
        var done = asked.Where(step => progress?.Done.Contains(step) == true).ToList();
        var unconfirmed = asked.Except(done).ToList();

        static string AskedFor(bool start, bool complete) => (start, complete) switch
        {
            (true, true) => " - started, and set to complete by itself -",
            (true, false) => " - started -",
            (false, true) => " - set to complete by itself -",
            _ => "",
        };

        if (unconfirmed.Count == 0)
        {
            var created = createdMessage?.Invoke() ?? $"Migration batch '{batchName}' was created.";
            return new PermissionResult
            {
                Success = true,
                Message = $"{created} Exchange accepted every write; the create's call then failed ({cause}). The batch exists: do not create it again.",
                Detail = detailOf?.Invoke(null),
            };
        }

        string message;
        if (done.Count == 0)
        {
            var checkedFree = nameWasFree ? " No batch of that name existed when it was checked just before the create was sent." : "";
            message = $"Whether migration batch '{batchName}' was created, and how far the create got, could not be confirmed: {cause}.{checkedFree} "
                + $"Look for it in Migration Status before creating it again. {HowToTellItIsThisBatch(CreatedWhen(progress), Holding(mailboxes))} "
                + $"If it is this one, check it against what was asked for{AskedFor(autoStart, autoComplete)} and put right what is missing, or delete it.";
        }
        else
        {
            // The batch was recorded as created: it exists, and only what came after it is not known.
            var with = mailboxes is { } count ? $" with {count} mailbox(es)" : "";
            var started = done.Contains(BatchCreateStep.Started);
            message = $"Migration batch '{batchName}' was created{with}{(started ? " and told to start" : "")}, but how far the create got after that could not be confirmed: {cause}. "
                + $"The batch exists. Check it in Migration Status against what was asked for{AskedFor(autoStart && !started, unconfirmed.Contains(BatchCreateStep.AutoCompleteSet))} "
                + "and put right what is missing. Do not create it again.";
        }

        var result = new PermissionResult
        {
            Success = false,
            Message = message,
            AppliedRights = done.Select(step => step.ToString()).ToList(),
            UnconfirmedRights = unconfirmed.Select(step => step.ToString()).ToList(),
        };
        return detailOf is null ? result : WithDetail(result, detailOf(result));
    }

    // When a batch this attempt created would have been created: to the minute, in UTC, when the create's first write
    // was sent; otherwise the attempt's own time, which the reader has.
    private static string CreatedWhen(BatchCreateProgress? progress) =>
        progress?.SentAtUtc is { } sent
            ? $"at about {sent.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC, the time of this attempt,"
            : "at the time of this attempt";

    // What a batch this attempt created would hold.
    private static string Holding(int? mailboxes) =>
        mailboxes is { } count ? $"the {count} mailbox(es) of this attempt" : "the mailboxes of this attempt";

    /// <summary>
    /// The administrators' mail's action for a create: marked partial or unconfirmed when it is, as Mailbox Permissions
    /// marks its own, since the mail's subject reads "FAILED" for anything but a success.
    /// </summary>
    internal static string CreateMailAction(MigrationDirection direction, PermissionResult result) =>
        $"CreateMigrationBatch_{direction}" + CreateOutcomeOf(result) switch
        {
            BatchCreateOutcome.Partial => "_PARTIAL",
            BatchCreateOutcome.Undetermined => PermissionChangeNotifier.UnconfirmedSuffix,
            _ => "",
        };

    // aud-a23l. Why nothing was created when every target was excluded, saying which kind each exclusion is. It said "is a
    // protected principal" (or "are protected principals") for all of them, including a target whose protection check
    // could not answer; that is said only of a target the check found protected now, and one it could not verify is "could
    // not be verified as unprotected", with its reason. The Detail lists every target and its reason, as before.
    private static string AllExcludedMessage(IReadOnlyList<string> excluded, IReadOnlyList<string> unverified)
    {
        // A protected mailbox whose servicer entry could not be read is said as that, with what to do.
        if (excluded.Any(entry => !unverified.Contains(entry) && IsServicerUnreadable(entry)))
        {
            return excluded.Count == 1
                ? $"The migration target was excluded: {excluded[0].TrimEnd('.')}; nothing was written. {ExclusionAdvice(excluded, unverified)}"
                : $"All {excluded.Count} migration targets were excluded and nothing was written: {ExclusionSummary(excluded, unverified)} {ExclusionAdvice(excluded, unverified)}";
        }

        if (unverified.Count == 0)
        {
            return excluded.Count == 1
                ? "The migration target is a protected principal and was excluded. Nothing was created. Escalate to an administrator outside this tool if migration is required."
                : $"All {excluded.Count} migration target(s) are protected principals and were excluded. Nothing was created. Escalate to an administrator outside this tool if migration is required.";
        }

        if (excluded.Count == 1)
            return $"The migration target could not be verified as unprotected: {unverified[0].TrimEnd('.')}; nothing was written.";

        if (unverified.Count == excluded.Count)
            return $"None of the {excluded.Count} migration targets could be verified as unprotected; nothing was written.";

        var protectedCount = excluded.Count - unverified.Count;
        return $"All {excluded.Count} migration targets were excluded: {protectedCount} "
            + (protectedCount == 1 ? "is a protected principal" : "are protected principals")
            + $" and {unverified.Count} could not be verified as unprotected; nothing was written. "
            + "Escalate the protected ones to an administrator outside this tool if migration is required.";
    }

    /// <summary>
    /// The exclusion re-wrap: the result <c>RunAsync</c> built, with the batch's protected-principal
    /// exclusions attached, a NOTE on a success's message, and the batch's serviced overrides as its
    /// <see cref="PermissionResult.ServicedNote"/>. Every other field is carried as it was. aud-a23p: and
    /// the exclusions whose protection check did not answer, as <see cref="PermissionResult.UnverifiedTargets"/>,
    /// which the NOTE counts apart (<see cref="ExclusionSummary"/>).
    /// </summary>
    /// <remarks>
    /// Audit finding aud-a23c. This was an initializer at the call site that named the fields it
    /// knew about, so it dropped <see cref="PermissionResult.AppliedRights"/> (aud-a23) and reset
    /// <see cref="PermissionResult.Changed"/> to its default TRUE (aud-a25) - an init property left
    /// out of an initializer keeps its default. Like <see cref="PermissionResult.WithServicedNote"/>,
    /// this names every property; MigrationResultRewrapTests sets each one and checks it survives,
    /// so a field the model gains later is held to the same rule. With <see cref="WithDetail"/>, the
    /// module's only copies of a result.
    /// </remarks>
    internal static PermissionResult WithProtectionOutcome(PermissionResult result, IReadOnlyList<string> excludedTargets, string? servicedSummary, IReadOnlyList<string>? unverifiedTargets = null)
        => new()
        {
            Success = result.Success,
            Message = result.Success && excludedTargets.Count > 0
                ? $"{result.Message} NOTE: {ExclusionSummary(excludedTargets, unverifiedTargets)}"
                : result.Message,
            Detail = result.Detail,
            ExcludedTargets = excludedTargets,
            UnverifiedTargets = unverifiedTargets,
            AppliedRights = result.AppliedRights,
            UnconfirmedRights = result.UnconfirmedRights,
            UnchangedRights = result.UnchangedRights,
            Changed = result.Changed,
            SendAsSides = result.SendAsSides,
            WrittenGrantee = result.WrittenGrantee,
            ServicedNote = servicedSummary,
            RefusedBeforeWrite = result.RefusedBeforeWrite,
            RecheckRefusal = result.RecheckRefusal,
        };

    // aud-a23p. How many exclusions of each kind, for every site that names them - the NOTE, the Detail, the page's banners
    // and its notification. A target whose protection check did not answer (UnverifiedTargets) is not known to be protected
    // and is never called a protected principal; they all were. When every exclusion is protected the words are as before.
    internal static string ExclusionSummary(IReadOnlyList<string> excluded, IReadOnlyList<string>? unverified)
    {
        var notVerified = excluded.Count(entry => unverified?.Contains(entry) == true);
        var servicerUnread = excluded.Count(entry => unverified?.Contains(entry) != true && IsServicerUnreadable(entry));
        var protectedCount = excluded.Count - notVerified - servicerUnread;
        if (servicerUnread > 0)
        {
            // A protected mailbox whose servicer entry could not be read is its own kind, counted apart.
            const string unread = "protected principal(s) whose servicer entry could not be read";
            if (servicerUnread == excluded.Count)
                return $"{servicerUnread} {unread} were excluded, NOT migrated.";
            var kinds = new List<string>();
            if (protectedCount > 0) kinds.Add($"{protectedCount} protected principal(s)");
            kinds.Add($"{servicerUnread} {unread}");
            if (notVerified > 0) kinds.Add($"{notVerified} that could not be verified as unprotected");
            return $"{excluded.Count} target(s) were excluded and NOT migrated: {string.Join(", ", kinds)}.";
        }

        if (notVerified == 0)
            return $"{excluded.Count} protected principal(s) were excluded and NOT migrated.";
        if (protectedCount == 0)
            return $"{notVerified} target(s) could not be verified as unprotected and were excluded, NOT migrated.";
        return $"{excluded.Count} target(s) were excluded and NOT migrated: {protectedCount} protected principal(s) and {notVerified} that could not be verified as unprotected.";
    }

    // aud-a23p. What to do with each kind: escalate a protected one; check an unverified one again once its check can
    // answer. Only protected exclusions: the page's sentence as before.
    internal static string ExclusionAdvice(IReadOnlyList<string> excluded, IReadOnlyList<string>? unverified)
    {
        const string escalate = "Migrating a protected principal is not permitted in this tool. Escalate to an administrator outside this tool if migration is required.";
        const string recheck = "A target whose protection check could not answer is excluded until it can be verified as unprotected; check it again once the protection check is available.";
        const string servicer = "A protected mailbox whose servicer entry could not be read is excluded because whether you may migrate it is not known, not because it may be unprotected; check it again once the servicer entry can be read.";
        var notVerified = excluded.Count(entry => unverified?.Contains(entry) == true);
        var servicerUnread = excluded.Count(entry => unverified?.Contains(entry) != true && IsServicerUnreadable(entry));
        if (servicerUnread > 0)
        {
            var advice = new List<string>();
            if (excluded.Count - notVerified - servicerUnread > 0) advice.Add(escalate);
            advice.Add(servicer);
            if (notVerified > 0) advice.Add(recheck);
            return string.Join(" ", advice);
        }

        return notVerified == 0 ? escalate : notVerified == excluded.Count ? recheck : $"{escalate} {recheck}";
    }

    /// <summary>
    /// The same result with <see cref="PermissionResult.Detail"/> replaced and every other field
    /// carried. The Migration page notes a failed audit write this way on the result it shows.
    /// </summary>
    /// <remarks>
    /// Audit finding aud-a23c: the page's four failed-audit catches rebuilt the result field by
    /// field and dropped AppliedRights and Changed, and two of them ServicedNote and ExcludedTargets
    /// as well. See <see cref="WithProtectionOutcome"/>.
    /// </remarks>
    internal static PermissionResult WithDetail(PermissionResult result, string? detail)
        => new()
        {
            Success = result.Success,
            Message = result.Message,
            Detail = detail,
            ExcludedTargets = result.ExcludedTargets,
            UnverifiedTargets = result.UnverifiedTargets,
            AppliedRights = result.AppliedRights,
            UnconfirmedRights = result.UnconfirmedRights,
            UnchangedRights = result.UnchangedRights,
            Changed = result.Changed,
            SendAsSides = result.SendAsSides,
            WrittenGrantee = result.WrittenGrantee,
            ServicedNote = result.ServicedNote,
            RefusedBeforeWrite = result.RefusedBeforeWrite,
            RecheckRefusal = result.RecheckRefusal,
        };

    // kd-36. How many of a denied run's names its row carries. A denial can cover the page's largest selection - thousands of
    // mailboxes after a section-access change - and the row carried every name, one JSONL line that the Admin Event Log joins
    // into one detail string. The row keeps the first of them, the run's own count and whether more were left out.
    internal const int DeniedTargetsRecorded = 50;

    // aud-a23q. A failed authorization on a single action or a create: the bulk executors' "_Denied" row - action, target,
    // Failed, ticket, "<policy> authorization denied" - with mutationAttempted false (the aud-a28 refusal convention), and the
    // text the page shows and ends the activity with. It returned in silence: no banner, no row, an activity that read
    // "Nothing was done.". A failed audit write is logged and swallowed, as the bulk executors' is, so it cannot take the
    // denial's place. Static, with the page's services passed in.
    // kd-17: a bulk run's denial passes the names it would have acted on as targets, and
    // the row carries them - its target being the run's scope ("2 batch(es)"), which names none of them. kd-36: the first
    // DeniedTargetsRecorded of them, with targetCount and targetsTruncated.
    internal static string RecordDenial(AuditService audit, ILogger logger, string actor, string ipAddress,
        string auditAction, string description, string target, string ticket, string policy, IReadOnlyList<string>? targets = null)
    {
        try
        {
            var extra = SelfGrantRefusalRecord.RefusalExtra(WriteRefusal.AuthorizationStep); // refusedAt and mutationAttempted, as the shared refusal's row
            if (targets is not null)
            {
                extra["targetCount"] = targets.Count;
                extra["targets"] = targets.Take(DeniedTargetsRecorded).ToArray();
                extra["targetsTruncated"] = targets.Count > DeniedTargetsRecorded;
            }
            audit.LogMigrationAction(actor, ipAddress, $"{auditAction}_Denied", target, false, ticket,
                errorDetail: $"{policy} authorization denied",
                extra: extra);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write audit for {Action} denial", auditAction);
        }

        return $"Not authorized to {description}; nothing was done.";
    }

    /// <summary>
    /// A refusal of a batch or mailbox action's authorization ask - a check that could not be made, or a refusal found
    /// at the re-check immediately before the write - recorded by what refused, as every such refusal is: the
    /// "_Denied" row, its target and targets as <see cref="RecordDenial"/> names them, <c>errorDetail</c>
    /// <see cref="WriteRefusal.Recorded"/> and the refusal's own fields (<see cref="WriteRefusal.Extra"/>: where it was
    /// refused, nothing attempted, and whether it was found at the re-check). Returns what the operator is shown. Never
    /// throws: a failed audit write is logged.
    /// </summary>
    internal static string RecordRefusal(AuditService audit, ILogger logger, string actor, string ipAddress,
        string auditAction, string target, string ticket, WriteRefusal refusal, IReadOnlyList<string>? targets = null)
    {
        try
        {
            var extra = refusal.Extra();
            if (targets is not null)
            {
                extra["targetCount"] = targets.Count;
                extra["targets"] = targets.Take(DeniedTargetsRecorded).ToArray();
                extra["targetsTruncated"] = targets.Count > DeniedTargetsRecorded;
            }
            audit.LogMigrationAction(actor, ipAddress, $"{auditAction}_Denied", target, false, ticket,
                errorDetail: refusal.Recorded,
                extra: extra);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write audit for {Action} authorization refusal", auditAction);
        }

        return refusal.Message;
    }

    /// <summary>
    /// What a batch or mailbox action needs of its operator: the MigrationManage permission, refused in the words and
    /// with the row a denial has (<see cref="RecordDenial"/>), asked afresh at every ask. A new one for every click.
    /// </summary>
    /// <param name="description">What the action is, as the denial names it: "StopMigrationUser on alice@contoso.test".</param>
    internal static WritePermission ManagePermission(Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider authState,
        Microsoft.AspNetCore.Authorization.IAuthorizationService authorization,
        ExchangeAdminWeb.Authorization.CircuitRevocation revocation, ILogger logger, string description) =>
        new WritePermission(authState, authorization, revocation, logger, MigrationActionWrite)
            .Requiring("MigrationManage", $"Not authorized to {description}; nothing was done.", "MigrationManage authorization denied");

    /// <summary>
    /// What a create needs of its operator: the MigrationCreate permission, refused in the words and with the row a denial
    /// has (<see cref="RecordDenial"/>), asked afresh at every ask. A new one for every click.
    /// </summary>
    internal static WritePermission CreatePermission(Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider authState,
        Microsoft.AspNetCore.Authorization.IAuthorizationService authorization,
        ExchangeAdminWeb.Authorization.CircuitRevocation revocation, ILogger logger) =>
        new WritePermission(authState, authorization, revocation, logger, MigrationCreateWrite)
            .Requiring("MigrationCreate", "Not authorized to create a migration batch; nothing was done.", "MigrationCreate authorization denied");

    private const string MigrationCreateWrite = "a migration batch create";

    /// <summary>
    /// A create names a batch, not a principal: each mailbox in it is checked by the protected-principal partition, and a
    /// serviced one's grant is a requirement of the create's permission.
    /// </summary>
    internal static readonly TargetProtection CreateTarget = TargetProtection.NotAPrincipal(
        "a migration batch; each mailbox in it is checked before the create, and a serviced one's grant is asked again with the permission");

    // A serviced protected mailbox's grant, decided again of the operator as read at this ask, from the servicer entry as it
    // stands now. The note of the grant that holds is kept for the record; one that no longer holds refuses the create's
    // write, and an entry that cannot be read is a check that could not be made.
    private WriteRefusal? ServicedMailboxRecheck(ClaimsPrincipal operatorNow, string mailbox, IReadOnlyList<string> rules,
        System.Collections.Concurrent.ConcurrentDictionary<string, string> notesNow)
    {
        var (note, couldNotBeRead) = ProtectedPrincipalServicing.Servicing(_servicers, operatorNow, ServicerModuleId, rules, qualifier: mailbox);
        if (note is not null)
        {
            notesNow[mailbox] = note;
            return null;
        }

        return couldNotBeRead
            ? ProtectedPrincipalServicing.ServicerUnreadableRefusal
            : new WriteRefusal($"{mailbox}: {ProtectedMailboxRefusal} Nothing was written.", WriteRefusal.ProtectedPrincipalStep,
                $"Protected principal ({mailbox}) - the servicer grant no longer holds");
    }

    /// <summary>
    /// Why a create stopped after its batch was made, as the partial create's reason (<see cref="CreateShortfall"/>):
    /// the refusal of the operator's permission at the next write, in the words a run stopped part-way gives.
    /// </summary>
    internal static string CreateStoppedBy(WriteRefusal refusal) =>
        $"your permission to create migration batches could no longer be confirmed "
        + $"({(refusal.CouldNotBeMade ? AuthorizationRecheck.Unreadable.TrimEnd('.') : refusal.Recorded.TrimEnd('.'))}), so it was not sent";

    /// <summary>What one row of a bulk batch or mailbox run came to, each counted apart in its summary.</summary>
    internal enum RunRowOutcome
    {
        /// <summary>Exchange accepted the write.</summary>
        Done,

        /// <summary>An approval the operator's permission stopped after some of its writes (<see cref="ApprovalStoppedPartWay"/>).</summary>
        PartWay,

        /// <summary>A write whose answer was lost: whether it took effect is not known.</summary>
        NotConfirmed,

        /// <summary>The write failed: Exchange refused it, or a check before it did.</summary>
        Refused,

        /// <summary>The app withheld the write and nothing was sent (<see cref="PermissionResult.RefusedBeforeWrite"/>).</summary>
        NotSent,
    }

    /// <summary>
    /// Whether a migration action's write landed or may have: accepted, an approval stopped or failed after some of its
    /// writes, or not confirmed. What it leaves cached of the batch - its stored reports - is stale.
    /// </summary>
    internal static bool MayHaveWritten(PermissionResult result) =>
        result.Success || result is ApprovalStoppedPartWay || result.Unconfirmed || result.AppliedRights is { Count: > 0 };

    /// <summary>What a row's result came to (<see cref="RunRowOutcome"/>).</summary>
    internal static RunRowOutcome OutcomeOfRow(PermissionResult result) =>
        result.Success ? RunRowOutcome.Done
        : result is ApprovalStoppedPartWay ? RunRowOutcome.PartWay
        : result.Unconfirmed ? RunRowOutcome.NotConfirmed
        : result.RefusedBeforeWrite is not null ? RunRowOutcome.NotSent
        : RunRowOutcome.Refused;

    /// <summary>
    /// The counts of a bulk run's summary, each outcome apart: "<paramref name="verb"/> N", then those stopped part-way,
    /// not confirmed, refused and not attempted, each only when there are any.
    /// </summary>
    internal static List<string> RunCounts(string verb, IReadOnlyCollection<RunRowOutcome> rows, int notAttempted)
    {
        int Count(RunRowOutcome kind) => rows.Count(row => row == kind);
        var parts = new List<string> { $"{verb} {Count(RunRowOutcome.Done)}" };
        if (Count(RunRowOutcome.PartWay) is > 0 and var partWay) parts.Add($"{partWay} stopped part-way");
        if (Count(RunRowOutcome.NotConfirmed) is > 0 and var unknown) parts.Add($"{unknown} not confirmed");
        if (Count(RunRowOutcome.Refused) is > 0 and var refused) parts.Add($"{refused} refused");
        if (notAttempted + Count(RunRowOutcome.NotSent) is > 0 and var unsent) parts.Add($"{unsent} not attempted");
        return parts;
    }

    /// <summary>
    /// The rows of a bulk run's administrators' mail: what succeeded, and each other outcome counted apart, as the
    /// summary counts them (<see cref="RunCounts"/>).
    /// </summary>
    internal static Dictionary<string, string> RunMailRows(string unit, IReadOnlyCollection<RunRowOutcome> rows, int notAttempted)
    {
        int Count(RunRowOutcome kind) => rows.Count(row => row == kind);
        var mail = new Dictionary<string, string> { ["Succeeded"] = $"{Count(RunRowOutcome.Done)} {unit}" };
        if (Count(RunRowOutcome.PartWay) is > 0 and var partWay) mail["Stopped part-way"] = $"{partWay} {unit}";
        if (Count(RunRowOutcome.NotConfirmed) is > 0 and var unknown) mail["Not confirmed"] = $"{unknown} {unit}";
        if (Count(RunRowOutcome.Refused) is > 0 and var refused) mail["Refused"] = $"{refused} {unit}";
        if (notAttempted + Count(RunRowOutcome.NotSent) is > 0 and var unsent) mail["Not attempted"] = $"{unsent} {unit}";
        return mail;
    }

    /// <summary>
    /// The audit fields of a run's row that was not a plain outcome: a write withheld is recorded as not attempted, where it
    /// was withheld; a write not confirmed is filed Undetermined (<see cref="RunRowFiledAs"/>). Null for every other row.
    /// </summary>
    internal static Dictionary<string, object?>? RunRowExtra(PermissionResult result) =>
        OutcomeOfRow(result) == RunRowOutcome.NotSent
            ? SelfGrantRefusalRecord.RefusalExtra(result.RefusedBeforeWrite!)
            : null;

    /// <summary>What a run's row is filed under: Undetermined for a write not confirmed; otherwise by its success.</summary>
    internal static AuditResult? RunRowFiledAs(PermissionResult result) =>
        OutcomeOfRow(result) == RunRowOutcome.NotConfirmed ? AuditResult.Undetermined : null;

    /// <summary>
    /// The row of a run's mailbox or batch whose own write the operator's permission refused at its command: said of that
    /// mailbox or batch, never of the selection - the selection-wide "nothing was done" is the refusal before the first
    /// write, which the banner gives.
    /// </summary>
    internal static string RowRefusal(WriteRefusal refusal, string auditAction, string row) =>
        refusal.CouldNotBeMade
            ? $"{AuthorizationRecheck.Unreadable.TrimEnd('.')}, so {auditAction} on {row} was not sent."
            : $"Not authorized to {auditAction} on {row}; it was not sent.";

    /// <summary>The row of a batch or mailbox a run did not attempt, once the operator's permission refused at an earlier one.</summary>
    internal const string NotAttemptedAfterRefusal = "Not attempted - the run stopped when your permission could no longer be confirmed.";

    /// <summary>
    /// What a bulk batch or mailbox run says when the operator's permission refused one of its writes
    /// (<see cref="BulkOutcomeSummary.RunUntilRefusedAsync"/>): when <paramref name="sentNothing"/> - refused at the first
    /// write - the refusal itself; after an earlier write, that it stopped part-way and why - "Authorization could not be
    /// re-checked" for a check that could not be made - then <paramref name="counts"/>, what was done and what was not
    /// attempted. Never "nothing was done" for a run that may have written. <paramref name="counts"/> as it is for a run
    /// that was not stopped.
    /// </summary>
    internal static string StoppedPartWay(WriteRefusal? stoppedBy, bool sentNothing, string counts) => stoppedBy switch
    {
        null => counts,
        _ when sentNothing => stoppedBy.Message,
        _ => $"Stopped part-way: your permission to manage migrations could no longer be confirmed "
            + $"({(stoppedBy.CouldNotBeMade ? AuthorizationRecheck.Unreadable.TrimEnd('.') : stoppedBy.Recorded.TrimEnd('.'))}). {counts}",
    };

    /// <summary>A migration user or batch action names no principal the protected-principal check covers.</summary>
    internal static readonly TargetProtection ActionTarget = TargetProtection.NotAPrincipal(
        "a migration batch or migration user, not a directory principal; each mailbox is checked when its batch is created");

    /// <summary>
    /// A staged batch or mailbox action refused by the ticket gate, recorded as <see cref="RecordDenial"/> records an
    /// authorization denial: the "_Denied" row, its target and targets as that row names them, nothing attempted, and
    /// the step that refused (refusedAt TicketValidation). <paramref name="reason"/> is the gate's refusal.
    /// Returns what the operator is shown. Never throws: a failed audit write is logged.
    /// </summary>
    internal static string RecordTicketRefusal(AuditService audit, ILogger logger, string actor, string ipAddress,
        string auditAction, string target, string ticket, string reason, IReadOnlyList<string>? targets = null)
    {
        var refusal = reason.Trim().TrimEnd('.');
        try
        {
            var extra = SelfGrantRefusalRecord.RefusalExtra(SelfGrantRefusalRecord.TicketRefusalStep);
            if (targets is not null)
            {
                extra["targetCount"] = targets.Count;
                extra["targets"] = targets.Take(DeniedTargetsRecorded).ToArray();
                extra["targetsTruncated"] = targets.Count > DeniedTargetsRecorded;
            }
            audit.LogMigrationAction(actor, ipAddress, $"{auditAction}_Denied", target, false, ticket,
                errorDetail: refusal,
                extra: extra);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write audit for {Action} ticket refusal", auditAction);
        }

        return $"{refusal}; nothing was done.";
    }

    // aud-a23q. Why a create's guard stopped it, in the guard's own order: no check yet; a check that is not Eligible (or no
    // eligible row); no ticket. It returned with nothing shown. Not audited: nothing was attempted (the bulk executors'
    // "nothing to do" rule). NotNullWhen tells the page's null analysis what its inline test did: past the guard, the check
    // is there.
    internal static bool RefusesSingleCreate([NotNullWhen(false)] MigrationEligibilityResult? check, string ticket, [NotNullWhen(true)] out string? refusal)
    {
        refusal = check is null ? "No eligibility check has been run for this mailbox; nothing was created."
            : check.Status != MigrationStatus.Eligible ? $"{check.EmailAddress}'s eligibility check reads {check.Status}, and only an eligible mailbox can be migrated; nothing was created."
            : TicketGate.Problem(ticket) is { } missing ? $"{missing}; nothing was created."
            : null;
        return refusal is not null;
    }

    internal static bool RefusesBulkCreate([NotNullWhen(false)] MigrationBatchResult? check, string ticket, [NotNullWhen(true)] out string? refusal)
    {
        refusal = check is null ? "No eligibility check of a file has been run; nothing was created."
            : check.EligibleUsers == 0 ? "No mailbox in the checked file is eligible; nothing was created."
            : TicketGate.Problem(ticket) is { } missing ? $"{missing}; nothing was created."
            : null;
        return refusal is not null;
    }

    // aud-a55. Why a bulk executor stopped before its first row: the list it acts on is not loaded. It returned with nothing
    // shown and an activity that read "Nothing was done.". Not audited - nothing was attempted (the executors' own "nothing to
    // do" rule). The aud-a23q refusal helpers' shape.
    internal static bool RefusesWithNoListLoaded([NotNullWhen(false)] object? loaded, string list, [NotNullWhen(true)] out string? refusal)
    {
        refusal = loaded is null ? $"No {list} list is loaded; nothing was done." : null;
        return refusal is not null;
    }

    public async Task<MigrationBatchList> GetMigrationBatchesAsync()
    {
        return await RunPooledQueryAsync((ps, tracker) =>
        {
            var batches = new List<MigrationBatchInfo>();
            var unreadable = new List<UnreadableMigrationBatch>();

            try
            {
                // Get all migration batches. aud-a23g: Stop, not Ignore. Under Ignore a failed call came back
                // as no rows - an error the cmdlet wrote, and even a throw, which Ignore runs straight past - and
                // the page said there were no batches. Under Stop both throw, into the catch below.
                // InvokeOptional rather than Invoke: it fails on an exception, where Invoke also fails on
                // HadErrors alone, which an error a nested command suppresses sets with nothing thrown.
                ps.AddCommand("Get-MigrationBatch")
                  .AddParameter("ErrorAction", "Stop");

                var batchResults = InvokeOptional(ps, tracker);

                foreach (var batchObj in batchResults)
                {
                    // aud-a23f. Outside the try, so a row that throws is listed with its identity as far as
                    // it was read.
                    string? batchNameVal = null;
                    try
                    {
                        batchNameVal = batchObj.Properties["Identity"]?.Value?.ToString();
                        // aud-a23f. Every batch action names its target by this, so a row without one is
                        // listed as unreadable. It used to become a batch named "Unknown", which an action
                        // could then be aimed at.
                        if (string.IsNullOrWhiteSpace(batchNameVal))
                        {
                            _logger.LogWarning("Get-MigrationBatch returned a row with no Identity; it is listed as unreadable");
                            unreadable.Add(new UnreadableMigrationBatch(null, "a row with no Identity"));
                            continue;
                        }

                        // aud-a23f. The text fields stay ToString(): every value has a text, so their one
                        // failure is the row throwing, which the catch below lists.
                        var status = batchObj.Properties["Status"]?.Value?.ToString() ?? "Unknown";
                        // aud-a23f. Each count through ReportedCount.Read, not Convert.ToInt32, which threw on
                        // a value it could not convert and lost the whole batch: one this app cannot read is
                        // the marker in its own field. Absent is still 0.
                        var totalCount = ReportedCount.Read(batchObj.Properties["TotalCount"]?.Value) ?? ReportedCount.Of(0);
                        // No fallback to SyncedItemCount: that counts ITEMS and TotalCount
                        // counts MAILBOXES, so the fallback would render an item count over a
                        // mailbox total and read as a nonsense fraction. Absent means 0 here.
                        var syncedCount = ReportedCount.Read(batchObj.Properties["SyncedCount"]?.Value) ?? ReportedCount.Of(0);
                        var finalizedCount = ReportedCount.Read(batchObj.Properties["FinalizedCount"]?.Value ?? batchObj.Properties["FinalizedItemCount"]?.Value) ?? ReportedCount.Of(0);
                        var failedCount = ReportedCount.Read(batchObj.Properties["FailedCount"]?.Value ?? batchObj.Properties["FailedItemCount"]?.Value) ?? ReportedCount.Of(0);
                        // aud-a23d. Every time through the one reader, not `as DateTime?`: any other
                        // type came back as null and the batch showed no start, no completion, no
                        // schedule - as if none were set. Which types the Exchange Online module hands
                        // back is an unverified assumption; one this app cannot read is kept and named.
                        // aud-a23e: an absent creation time is null - none - not MinValue, which the page
                        // showed as the year 0001 and sorted first.
                        var createdDateTime = ReportedTime.Read(batchObj.Properties["CreationDateTime"]?.Value);
                        var startDateTime = ReportedTime.Read(batchObj.Properties["StartDateTime"]?.Value);
                        var completedDateTime = ReportedTime.Read(batchObj.Properties["CompletionDateTime"]?.Value);
                        var targetEndpoint = batchObj.Properties["TargetEndpoint"]?.Value?.ToString();
                        // aud-a23f. Convert.ToBoolean threw on a wrapped value or other text and lost the
                        // batch, for a flag no page reads.
                        var autoStartVal = ReadFlag(batchObj.Properties["AutoStart"]?.Value);
                        // S8. The VALUE, not a boolean derived from its presence. A batch told to
                        // complete now and a batch scheduled for 22:00 both have a non-null
                        // CompleteAfter, and collapsing them here is what made queue item 12
                        // impossible to represent. MigrationBatchInfo derives AutoComplete from
                        // this, so the flag and the time cannot disagree.
                        var completeAfterVal = ReportedTime.Read(batchObj.Properties["CompleteAfter"]?.Value);

                        // Determine direction based on endpoint (hybrid = ToOnPrem, null/cloud = ToCloud)
                        var direction = targetEndpoint?.Contains("hybrid", StringComparison.OrdinalIgnoreCase) == true
                            ? MigrationDirection.ToOnPrem
                            : MigrationDirection.ToCloud;

                        batches.Add(new MigrationBatchInfo
                        {
                            BatchName = batchNameVal,
                            Status = status,
                            CreatedDateTime = createdDateTime,
                            StartDateTime = startDateTime,
                            CompletedDateTime = completedDateTime,
                            TotalCount = totalCount,
                            PendingCount = ReportedCount.Read(batchObj.Properties["PendingCount"]?.Value) ?? ReportedCount.Of(0),
                            WorkflowStage = batchObj.Properties["WorkflowStage"]?.Value?.ToString(),
                            SyncedCount = syncedCount,
                            FinalizedCount = finalizedCount,
                            FailedCount = failedCount,
                            TargetEndpoint = targetEndpoint,
                            AutoStart = autoStartVal,
                            CompleteAfter = completeAfterVal,
                            Direction = direction
                        });
                    }
                    catch (Exception ex) when (!IsCancellation(ex))
                    {
                        // aud-a23f. A row whose reading throws anyway - a property whose getter throws, which
                        // a deserialized row has none of - is listed, not dropped: logging alone left the page
                        // showing the other batches as if they were all there were. aud-a23g: a cancellation is
                        // not such a row. Listed as one, it made the rest of a cancelled load look like a list.
                        _logger.LogWarning(ex, "Could not read the migration batch row {Identity}; it is listed as unreadable",
                            batchNameVal ?? "(no identity)");
                        unreadable.Add(batchNameVal is null
                            ? new UnreadableMigrationBatch(null, $"a row whose Identity could not be read: {ex.Message}")
                            : new UnreadableMigrationBatch(batchNameVal, ex.Message));
                    }
                }

                return new MigrationBatchList(batches, unreadable);
            }
            catch (Exception ex) when (!IsCancellation(ex))
            {
                // aud-a23g. A failed call is a failure, not an empty list, which the page showed as "No
                // migration batches found". Returned rather than thrown: the tracker still holds what
                // InvokeOptional classified, so the pool discards a dead session and retries a precheck
                // failure once, as when the empty list came back.
                _logger.LogError(ex, "Failed to retrieve migration batches");
                return MigrationBatchList.Failed(ResolveFailure(ex).primary);
            }
        }, allowRetry: true);
    }

    // aud-a23f. A flag as reported: false when nothing was, a bool as itself (wrappers unwrapped), text only
    // when it is True or False. Anything else is null, not false, which would be a guess.
    private static bool? ReadFlag(object? reported) => ReportedTime.Unwrap(reported) switch
    {
        null => false,
        bool flag => flag,
        string text when bool.TryParse(text, out var parsed) => parsed,
        _ => null,
    };

    public async Task<MigrationMailboxList> GetMigrationBatchUsersAsync(string batchName)
    {
        return await RunPooledQueryAsync((ps, tracker) =>
        {
            var users = new List<MigrationUserInfo>();
            var unreadable = new List<UnreadableMigrationMailbox>();

            try
            {
                // Piping a batch binds its Identity as a USER identity. Select the batch
                // explicitly, and fetch every row so the page can filter/page the whole set.
                ps.AddCommand("Get-MigrationUser")
                  .AddParameter("BatchId", batchName)
                  .AddParameter("ResultSize", "Unlimited")
                  .AddParameter("ErrorAction", "Stop");

                var userResults = Invoke(ps, tracker);

                foreach (var userObj in userResults)
                {
                    // aud-a23i. Outside the try, so a row that throws is listed with its identity as far as it was read.
                    string? email = null;
                    try
                    {
                        email = userObj.Properties["Identity"]?.Value?.ToString();
                        // aud-a23i. Every mailbox action names its target by this, so a row without one is listed as
                        // unreadable. It used to become a mailbox named "Unknown", which a tick box and an action could reach.
                        if (string.IsNullOrWhiteSpace(email))
                        {
                            _logger.LogWarning("Get-MigrationUser returned a row with no Identity in batch {BatchName}; it is listed as unreadable", batchName);
                            unreadable.Add(new UnreadableMigrationMailbox(null, "a row with no Identity"));
                            continue;
                        }

                        var userStatus = userObj.Properties["Status"]?.Value?.ToString() ?? "Unknown";
                        var errorSummary = userObj.Properties["ErrorSummary"]?.Value?.ToString();
                        // aud-a23d. Through the one reader: `as DateTime?` showed any other type as "-",
                        // a mailbox that never synced.
                        var lastSyncDateTime = ReportedTime.Read(userObj.Properties["LastSyncTime"]?.Value);
                        // aud-a23g. Both counts through ReportedCount.Read, not Convert.ToInt64, which threw on a value
                        // it could not convert and lost the whole mailbox list: one this app cannot read is the marker
                        // in its own cell, and the list loads. Absent is still 0.
                        var itemsSynced = ReportedCount.Read(userObj.Properties["ItemsSynced"]?.Value) ?? ReportedCount.Of(0);
                        var itemsSkipped = ReportedCount.Read(userObj.Properties["ItemsSkipped"]?.Value) ?? ReportedCount.Of(0);

                        users.Add(new MigrationUserInfo
                        {
                            EmailAddress = email,
                            Status = userStatus,
                            ErrorSummary = errorSummary,
                            LastSyncDateTime = lastSyncDateTime,
                            ItemsSynced = itemsSynced,
                            ItemsSkipped = itemsSkipped
                        });
                    }
                    catch (Exception ex) when (!IsCancellation(ex))
                    {
                        // aud-a23i. A row whose reading throws is listed, not the end of the list: the throw used to reach the
                        // outer catch and lose every mailbox. A cancellation is not such a row (aud-a23g's rule), so it escapes.
                        _logger.LogWarning(ex, "Could not read the migration user row {Identity} in batch {BatchName}; it is listed as unreadable",
                            email ?? "(no identity)", batchName);
                        unreadable.Add(email is null
                            ? new UnreadableMigrationMailbox(null, $"a row whose Identity could not be read: {ex.Message}")
                            : new UnreadableMigrationMailbox(email, ex.Message));
                    }
                }

                return new MigrationMailboxList(users, unreadable);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to retrieve migration users for batch {BatchName}", batchName);
                throw;
            }
        }, allowRetry: true);
    }

    /// <param name="authority">Everything the write was allowed on, asked again before the command is sent (<see cref="RunRecheckedAsync"/>).</param>
    public Task<PermissionResult> CompleteMigrationBatchAsync(string batchName, WriteAuthority? authority)
    {
        var submission = new PermissionWriteSubmission(); // kd-33: a throw before the write command is sent says so (aud-a76)
        return RunRecheckedAsync(authority, (recheck, sent) => submission.TrackAsync(() => RunAsync((ps, tracker) =>
        {
            ps.AddCommand("Complete-MigrationBatch")
              .AddParameter("Identity", batchName)
              .AddParameter("Confirm", false)
              .AddParameter("ErrorAction", "Stop");
            submission.Submitting(); // kd-33: the write command is invoked next
            SendAction(ps, tracker, sent);
        }, () => ($"Migration batch '{batchName}' completion initiated.", (string?)null), allowRetry: true, beforeFirstCommand: recheck)));
    }

    /// <summary>
    /// Schedules <paramref name="batchName"/> to finalise at <paramref name="completeAfterUtc"/>,
    /// or cancels an existing schedule when it is null.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>S8, and the reason queue item 12 could not be built before it.</b> This codebase used
    /// <c>CompleteAfter</c> in two incompatible ways. Four call sites pass a time already in the
    /// PAST - <c>AddHours(-1)</c>, <c>AddDays(-1)</c>, <c>UtcNow</c> - as the idiom for "finalise
    /// at the first opportunity", and the batch reader turned any non-null value into a boolean.
    /// So "complete now" and "complete at 22:00" were the same thing to this app, and a real
    /// schedule had nowhere to live.
    /// </para>
    /// <para>
    /// This method is the only one that writes a FUTURE CompleteAfter, and it refuses a past one
    /// rather than silently performing an immediate completion. An operator who mistypes a date
    /// and gets an instant cutover instead of an error is the failure that matters here - the
    /// mailboxes move, and nothing undoes that. Use
    /// <see cref="CompleteMigrationBatchAsync(string, WriteAuthority?)"/> to complete now, deliberately.
    /// </para>
    /// </remarks>
    /// <param name="authority">Everything the write was allowed on, asked again before the command is sent (<see cref="RunRecheckedAsync"/>).</param>
    public Task<PermissionResult> ScheduleMigrationBatchCompletionAsync(
        string batchName, DateTime? completeAfterUtc, WriteAuthority? authority)
    {
        if (completeAfterUtc is { } when && when.ToUniversalTime() <= UtcNow())
        {
            return Task.FromResult(PermissionResult.Fail(
                "That time has already passed. To finalise the batch now, use Complete instead - "
                + "scheduling refuses a past time rather than cutting the mailboxes over "
                + "immediately."));
        }

        return ScheduleUnlessPassedAsync(batchName, completeAfterUtc, authority);
    }

    /// <summary>
    /// What a schedule whose time passed while it waited for its ask, its connection or a retry is told: nothing was sent,
    /// since Exchange takes a past CompleteAfter as "complete at the first opportunity".
    /// </summary>
    internal const string ScheduleTimePassedBeforeSent =
        "That time passed before the schedule could be sent, so nothing was sent. Pick a later time, or use Complete to finalise the batch now.";

    /// <summary>The step a schedule withheld because its time had passed is recorded as refused at.</summary>
    internal const string ScheduleTimeStep = "ScheduleTime";

    private async Task<PermissionResult> ScheduleUnlessPassedAsync(string batchName, DateTime? completeAfterUtc, WriteAuthority? authority)
    {
        var passed = false;
        var submission = new PermissionWriteSubmission(); // kd-33: a throw before the write command is sent says so (aud-a76)
        var result = await RunRecheckedAsync(authority, (recheck, sent) => submission.TrackAsync(() => RunAsync((ps, tracker) =>
        {
            var command = ps.AddCommand("Set-MigrationBatch")
                            .AddParameter("Identity", batchName)
                            .AddParameter("ErrorAction", "Stop");

            if (completeAfterUtc is { } scheduled)
            {
                command.AddParameter("CompleteAfter", scheduled.ToUniversalTime());
            }
            else
            {
                // Cancelling a schedule, not setting one to "now". $null is what clears the
                // property; passing a past date here would finalise the batch, which is the
                // opposite of what "cancel the schedule" means.
                command.AddParameter("CompleteAfter", null);
            }

            // On each attempt, after the ask and immediately before the command: a time that passed meanwhile is not sent.
            if (completeAfterUtc is { } due && due.ToUniversalTime() <= UtcNow())
            {
                ps.Commands.Clear();
                passed = true;
                return;
            }

            passed = false;
            submission.Submitting(); // kd-33: the write command is invoked next
            SendAction(ps, tracker, sent);
        }, () => completeAfterUtc is { } at
            ? ($"Migration batch '{batchName}' will complete after {at.ToUniversalTime():yyyy-MM-dd HH:mm} UTC.", (string?)null)
            : ($"Scheduled completion cleared for migration batch '{batchName}'.", (string?)null),
        allowRetry: true, beforeFirstCommand: recheck)));

        return passed && result.RecheckRefusal is null
            ? new PermissionResult { Success = false, Message = ScheduleTimePassedBeforeSent, RefusedBeforeWrite = ScheduleTimeStep }
            : result;
    }

    /// <summary>What a single migration action is, as the re-check's log lines name it.</summary>
    private const string MigrationActionWrite = "a migration action";

    /// <summary>
    /// One pooled migration write with its authorization re-check: the operator's permission is asked with the pooled
    /// connection held, as the last thing awaited before the command is built and sent, and again on the pool's retry
    /// (<see cref="CommandRecheck"/>). A refusal sent nothing on that attempt, and the pool runs a write again only after
    /// an error that shows its command never ran, so a refusal is the outcome: <see cref="PermissionResult.Refused"/>.
    /// Every other outcome is the write's own, as it was.
    /// </summary>
    /// <param name="authority">Everything the write was allowed on, from the page. REQUIRED: none handed over refuses.</param>
    /// <remarks>
    /// A command whose answer was lost (<see cref="SendAction"/>) is "not confirmed", never a failure: it may have taken
    /// effect (<see cref="NotConfirmed"/>).
    /// </remarks>
    private async Task<PermissionResult> RunRecheckedAsync(WriteAuthority? authority, Func<CommandRecheck, ActionSend, Task<PermissionResult>> run)
    {
        var recheck = new CommandRecheck(authority, _logger, MigrationActionWrite);
        var sent = new ActionSend();
        var result = await run(recheck, sent);
        return recheck.Refusal is { } refusal ? PermissionResult.Refused(refusal)
            : sent.AnswerLost is { } lost && !result.Success ? NotConfirmed(result, lost)
            : result;
    }

    /// <summary>What became of a migration action's command when it failed: why its answer was lost, or null when it was not.</summary>
    internal sealed class ActionSend
    {
        private string? _answerLost;

        public string? AnswerLost
        {
            get => Volatile.Read(ref _answerLost);
            set => Volatile.Write(ref _answerLost, value);
        }
    }

    // One migration action's command: Invoke, as before, noting on sent when its failure shows its answer never came back
    // (FailureReading.AnswerLost) - a command that may have taken effect. Every other failure is the command's failure.
    private static void SendAction(PowerShell ps, ConnectionErrorTracker tracker, ActionSend sent)
    {
        sent.AnswerLost = null;
        try
        {
            Invoke(ps, tracker);
        }
        catch (Exception ex)
        {
            if (ReadFailure(ex, tracker) == FailureReading.AnswerLost)
                sent.AnswerLost = ResolveFailure(ex).primary.Trim().TrimEnd('.');
            throw;
        }
    }

    /// <summary>What a not-confirmed action carries as its unconfirmed right: its command.</summary>
    internal const string ActionNotConfirmed = "the command";

    /// <summary>
    /// A migration action whose command's answer was lost: not confirmed - whether it took effect is not known - with that
    /// said, and carried as unconfirmed so it is counted, recorded and mailed as that, never as refused.
    /// </summary>
    internal static PermissionResult NotConfirmed(PermissionResult failed, string why) => new()
    {
        Success = false,
        Message = $"Not confirmed: {AnswerNotReceived} ({why}), so whether it took effect is not known. Check it in Migration Status before trying again.",
        Detail = failed.Detail,
        UnconfirmedRights = [ActionNotConfirmed],
    };

    /// <param name="authority">Everything the write was allowed on, asked again before the command is sent (<see cref="RunRecheckedAsync"/>).</param>
    public Task<PermissionResult> CompleteMigrationUserAsync(string emailAddress, WriteAuthority? authority)
    {
        var submission = new PermissionWriteSubmission(); // kd-33: a throw before the write command is sent says so (aud-a76)
        return RunRecheckedAsync(authority, (recheck, sent) => submission.TrackAsync(() => RunAsync((ps, tracker) =>
        {
            ps.AddCommand("Set-MigrationUser")
              .AddParameter("Identity", emailAddress)
              // "Complete now" for one mailbox, using the same past-time idiom. Not a schedule.
              .AddParameter("CompleteAfter", DateTime.UtcNow)
              .AddParameter("Confirm", false)
              .AddParameter("ErrorAction", "Stop");
            submission.Submitting(); // kd-33: the write command is invoked next
            SendAction(ps, tracker, sent);
        }, () => ($"Migration completion initiated for {emailAddress}.", (string?)null), allowRetry: true, beforeFirstCommand: recheck)));
    }

    /// <param name="authority">
    /// Everything the writes were allowed on, asked again immediately before EACH of the approval's writes, on the thread
    /// that issues it (<see cref="ExchangeServiceBase.RefusalAtTheCommand"/>). A refusal before the first sends nothing and
    /// is <see cref="PermissionResult.Refused"/>; one after an earlier write is <see cref="ApprovalStoppedPartWay"/>.
    /// </param>
    public async Task<PermissionResult> ApproveMigrationUserAsync(string emailAddress, WriteAuthority? authority)
    {
        // Mirrors ApproveMigrationUser.ps1: approve skipped items, set complete, resume move request.
        // NOT retry-eligible: multiple writes incl. non-idempotent Resume-MoveRequest (retry-safety
        // audit). A dead session discards and fails as before; the operator re-runs manually.
        string? batchOutcome = null;
        var recheck = new CommandRecheck(authority, _logger, MigrationActionWrite);
        var applied = new List<string>();
        var notAttempted = new List<string>();
        var sent = new ActionSend();
        var submission = new PermissionWriteSubmission(); // kd-33: a throw before the write command is sent says so (aud-a76)
        var result = await submission.TrackAsync(() => RunAsync((ps, tracker) =>
        {
            var pastDate = DateTime.Now.AddDays(-1);

            // aud-a23h. The batch steps below act on a batch named for the mailbox - the name a single-user batch gets by
            // default. A mailbox in a batch of many has none, which -ErrorAction Ignore hid by swallowing every failure of
            // those steps; under Stop each would fail. So whether the batch exists is read first, before any write, and a
            // read that fails, or answers with more than one batch, changes nothing.
            ps.AddCommand("Get-MigrationBatch")
              .AddParameter("Identity", emailAddress)
              .AddParameter("ErrorAction", "Stop");
            Collection<PSObject> ownBatch;
            try
            {
                ownBatch = ReadUnlessNotFound(ps, tracker);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Could not tell whether {emailAddress} is in a migration batch of its own: {ResolveFailure(ex).primary.TrimEnd('.')}. Nothing was changed.", ex);
            }

            if (ownBatch.Count > 1)
            {
                throw new InvalidOperationException(
                    $"Exchange returned {ownBatch.Count} migration batches for {emailAddress}. Nothing was changed.");
            }

            // aud-a23h. Every write under Stop through ApproveStep: one that fails is the row's failure, naming its step and
            // the steps already applied, where under Ignore the batch steps could not fail and "initiated completion" was
            // reported whether or not Complete-MigrationBatch ran.
            var hasOwnBatch = ownBatch.Count == 1;
            // aud-a23n. And the batch's own state, before any write: a batch the approval cannot complete from is refused
            // here, naming its state. It used to pass this read and fail at Complete-MigrationBatch after Set-MigrationUser
            // and Set-MigrationBatch -CompleteAfter had already written.
            // aud-a55. A mailbox in a batch of many has no batch named for it, so there is no batch state to read, and it
            // used to be approved with nothing read at all: a stale page or a second operator could run Set-MigrationUser
            // -CompleteAfter, Set-MoveRequest and Resume-MoveRequest from a state that no longer allows them. Its own status
            // is read instead, before any write, and judged by the Approve action's rule.
            if (hasOwnBatch)
                RefuseUnlessApprovable(emailAddress, ownBatch[0].Properties["Status"]?.Value?.ToString());
            else
                RefuseUnlessAwaitingApproval(ps, tracker, emailAddress);

            // The approval's writes, in the order they are sent. Each one asks the operator's permission again immediately
            // before it, on this thread: a refusal sends that write and none after it.
            var steps = new List<(string Step, Action Add)>
            {
                ("Set-MigrationUser -ApproveSkippedItems", () => ps.AddCommand("Set-MigrationUser")
                    .AddParameter("Identity", emailAddress)
                    .AddParameter("ApproveSkippedItems", true)
                    .AddParameter("ErrorAction", "Stop")),
                ("Set-MigrationUser -CompleteAfter", () => ps.AddCommand("Set-MigrationUser")
                    .AddParameter("Identity", emailAddress)
                    .AddParameter("CompleteAfter", pastDate)
                    .AddParameter("ErrorAction", "Stop")),
            };

            if (hasOwnBatch)
            {
                steps.Add(("Set-MigrationBatch -ApproveSkippedItems", () => ps.AddCommand("Set-MigrationBatch")
                    .AddParameter("Identity", emailAddress)
                    .AddParameter("ApproveSkippedItems", true)
                    .AddParameter("ErrorAction", "Stop")));
                steps.Add(("Set-MigrationBatch -CompleteAfter", () => ps.AddCommand("Set-MigrationBatch")
                    .AddParameter("Identity", emailAddress)
                    .AddParameter("CompleteAfter", pastDate)
                    .AddParameter("ErrorAction", "Stop")));
            }

            steps.Add(("Set-MoveRequest -SkippedItemApprovalTime", () => ps.AddCommand("Set-MoveRequest")
                .AddParameter("Identity", emailAddress)
                .AddParameter("SkippedItemApprovalTime", pastDate)
                .AddParameter("ErrorAction", "Stop")));
            steps.Add(("Resume-MoveRequest", () => ps.AddCommand("Resume-MoveRequest")
                .AddParameter("Identity", emailAddress)
                .AddParameter("ErrorAction", "Stop")));

            if (hasOwnBatch)
            {
                steps.Add(("Complete-MigrationBatch", () => ps.AddCommand("Complete-MigrationBatch")
                    .AddParameter("Identity", emailAddress)
                    .AddParameter("Confirm", false)
                    .AddParameter("ErrorAction", "Stop")));
            }

            foreach (var (step, add) in steps)
            {
                if (RefusalAtTheCommand(recheck) is not null)
                {
                    notAttempted.AddRange(steps.Skip(applied.Count).Select(s => s.Step));
                    return; // this write and every one after it are not sent; nothing more is read
                }

                add();
                if (applied.Count == 0)
                    submission.Submitting(); // kd-33: the first write command is invoked next, after the reads
                ApproveStep(ps, tracker, step, emailAddress, applied, sent);
            }

            // aud-a23h. Which of the two happened is the Detail: completing a batch and completing only this mailbox are
            // different outcomes, and the message alone would claim the first for both.
            batchOutcome = hasOwnBatch
                ? DescribeCompletionReadBack(ps, tracker, emailAddress)
                : $"{emailAddress} is not in a migration batch of its own, so no batch was completed; only this mailbox was told to complete.";
        }, () => ($"Approved skipped items and initiated completion for {emailAddress}.", batchOutcome)));

        // A step whose answer was lost: not confirmed, as a single action's lost answer is (NotConfirmed).
        // One that failed after some of its writes carries them (AppliedRights): what it wrote stands.
        if (recheck.Refusal is not { } refusal)
            return !result.Success && (sent.AnswerLost is not null || applied.Count > 0)
                ? new PermissionResult
                {
                    Success = false,
                    Message = result.Message,
                    Detail = result.Detail,
                    AppliedRights = applied.Count > 0 ? applied.ToList() : null,
                    UnconfirmedRights = sent.AnswerLost is not null ? [ActionNotConfirmed] : null,
                }
                : result;

        // Refused before the first write: nothing was sent. After one: what was applied stands, and is said with what was not.
        return applied.Count == 0
            ? PermissionResult.Refused(refusal)
            : ApprovalStoppedPartWay.Of(emailAddress, refusal, applied, notAttempted);
    }

    /// <summary>
    /// An approval the operator's permission refused after at least one of its writes was made: failed, and saying which
    /// steps were applied and which were not attempted, in the words of a step that failed part-way
    /// (<see cref="ApproveStep"/>). Not <see cref="PermissionResult.RecheckRefusal"/>, which says nothing was sent: it is
    /// recorded and mailed as the half-applied approval it is. <see cref="StoppedBy"/> stops a run over several mailboxes.
    /// </summary>
    public sealed class ApprovalStoppedPartWay : PermissionResult
    {
        /// <summary>The refusal of the operator's permission that stopped the approval.</summary>
        public required WriteRefusal StoppedBy { get; init; }

        internal static ApprovalStoppedPartWay Of(string emailAddress, WriteRefusal refusal, IReadOnlyList<string> applied, IReadOnlyList<string> notAttempted) => new()
        {
            Success = false,
            Message = $"The approval of {emailAddress} stopped part-way: your permission to manage migrations could no longer be confirmed "
                + $"({(refusal.CouldNotBeMade ? AuthorizationRecheck.Unreadable.TrimEnd('.') : refusal.Recorded.TrimEnd('.'))}). "
                + $"Already applied: {string.Join(", ", applied)}. Not attempted: {string.Join(", ", notAttempted)}.",
            StoppedBy = refusal,
        };
    }

    // aud-a23h. One write of the approval. Invoke, as every other Migration write: it fails on HadErrors too, and a write
    // PowerShell flagged is not one to report as done. The failure names the step, in the cmdlet's own words, and what
    // the steps before it had already applied, so the operator knows the state the row was left in.
    // A step whose answer was lost is said as not confirmed, and noted on sent (SendAction).
    private static void ApproveStep(PowerShell ps, ConnectionErrorTracker tracker, string step, string emailAddress, List<string> applied, ActionSend sent)
    {
        try
        {
            SendAction(ps, tracker, sent);
        }
        catch (Exception ex)
        {
            var before = applied.Count == 0
                ? "Nothing was changed before it."
                : $"Already applied: {string.Join(", ", applied)}.";
            throw new InvalidOperationException(sent.AnswerLost is { } lost
                ? $"{step} for {emailAddress} is not confirmed: {AnswerNotReceived} ({lost}), so whether it took effect is not known. {before}"
                : $"{step} failed for {emailAddress}: {ResolveFailure(ex).primary.TrimEnd('.')}. {before}", ex);
        }

        applied.Add(step);
    }

    // aud-a23n. Throws, before the first write, for a batch that reports no status - which state it is in is not known - or
    // one the approval does not complete; RunAsync makes that the row's failure, and "Nothing was changed." is true.
    // Completed is its own outcome: the migration has finished, which is not a fault, so it is said as such rather than as
    // a refused state.
    //
    // aud-a23r. Every other status is refused unless the batch Complete action completes a batch from it -
    // MigrationBatchActionPlanner.Applies(Complete, ...), the rule's one owner (Synced; owner ruling 2026-09-25: accepting an
    // unanticipated status is the harmful direction), called here, not copied. aud-a23n refused a list of six, so a state the
    // list did not name - Syncing, SyncedWithErrors, Corrupted, anything Exchange adds - ran Set-MigrationUser,
    // Set-MigrationBatch -CompleteAfter, Set-MoveRequest and Resume-MoveRequest before Complete-MigrationBatch refused it:
    // writes left behind a reported failure (Known Failure Class 1). Not split into "approve the mailbox, leave the batch":
    // for the one mailbox of a batch named for it, telling it to complete and resuming its move is that batch's cutover by
    // another route, which is what the rule refuses.
    private static void RefuseUnlessApprovable(string emailAddress, string? reportedStatus)
    {
        var status = reportedStatus?.Trim();
        if (string.IsNullOrEmpty(status))
        {
            throw new InvalidOperationException(
                $"{emailAddress} was not approved: its migration batch {emailAddress} reports no status, so whether it can be completed is not known. Nothing was changed.");
        }

        if (string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{emailAddress} was not approved: its migration batch {emailAddress} is already {status}, so its migration has finished and there is nothing left to approve. Nothing was changed.");
        }

        // Sweep-f item 24. A status that says the batch holds errors (SyncedWithErrors, CompletedWithErrors) is refused in
        // those words, with what to do, where it read only as "not a status the Complete action completes from". The rule is
        // unchanged: Exchange documents Complete-MigrationBatch from SyncedWithErrors too, but the planner keeps Complete to
        // exactly Synced (owner ruling 2026-09-25, "a migration batch with errors is not completable"; aud-a23r), and widening
        // it is the owner's question, not this fix's.
        if (!MigrationBatchActionPlanner.Applies(MigrationBatchAction.Complete, status)
            && status.EndsWith("WithErrors", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(WithErrorsRefusal(emailAddress, status));
        }

        if (!MigrationBatchActionPlanner.Applies(MigrationBatchAction.Complete, status))
        {
            throw new InvalidOperationException(
                $"{emailAddress} was not approved: approving it completes its migration batch {emailAddress}, which is {status} - not a status the batch Complete action completes a batch from. Nothing was changed.");
        }
    }

    /// <summary>
    /// Sweep-f item 24. The approval's refusal for its own batch at a status that says it holds errors: the fact, that
    /// approving completes the batch and a batch with errors is not completed, and what to do first.
    /// </summary>
    internal static string WithErrorsRefusal(string emailAddress, string status) =>
        $"{emailAddress} was not approved: its migration batch {emailAddress} is {status}, so the batch holds errors. Approving it completes the batch, and a batch with errors is not completed here: fix or remove the errors its mailbox report names, then approve again. Nothing was changed.";

    // aud-a55. Throws, before the first write, unless Exchange reports the migration user at a status the Approve action
    // approves a mailbox from: MigrationUserActionPlanner.Applies(Approve, ...), the rule's one owner (NeedsApproval) and the
    // call the page's Approve button and mailbox bar make - called here, not copied. The status is read as the page's mailbox
    // list reads it (Get-MigrationUser's Status). A read that fails, no migration user (Exchange's not-found, by structure
    // or by its sentence - kd-89), several, or no status are each refused in their own words; RunAsync makes the refusal
    // the row's failure, so "Nothing was changed." is true. ASSUMPTION, unverified (no live call): Get-MigrationUser
    // -Identity reports the Status the list reads through -BatchId; if not, an approval the page offers is refused naming
    // what Exchange said - visible and fail closed, never a write from a state nobody checked.
    private static void RefuseUnlessAwaitingApproval(PowerShell ps, ConnectionErrorTracker tracker, string emailAddress)
    {
        ps.AddCommand("Get-MigrationUser")
          .AddParameter("Identity", emailAddress)
          .AddParameter("ErrorAction", "Stop");
        Collection<PSObject> users;
        try
        {
            users = ReadUnlessNotFound(ps, tracker);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not read the migration status of {emailAddress}: {ResolveFailure(ex).primary.TrimEnd('.')}. Nothing was changed.", ex);
        }

        if (users.Count == 0)
        {
            throw new InvalidOperationException(
                $"{emailAddress} was not approved: Exchange has no migration user {emailAddress}, so there is nothing to approve. Nothing was changed.");
        }

        if (users.Count > 1)
        {
            throw new InvalidOperationException(
                $"Exchange returned {users.Count} migration users for {emailAddress}. Nothing was changed.");
        }

        var status = users[0].Properties["Status"]?.Value?.ToString()?.Trim();
        if (string.IsNullOrEmpty(status))
        {
            throw new InvalidOperationException(
                $"{emailAddress} was not approved: its migration user reports no status, so whether it is awaiting approval is not known. Nothing was changed.");
        }

        if (!MigrationUserActionPlanner.Applies(MigrationUserAction.Approve, status))
        {
            throw new InvalidOperationException(
                $"{emailAddress} was not approved: its migration status is {status} - not a status the Approve action approves a mailbox from. Nothing was changed.");
        }
    }

    // aud-a23n. The read-back after an accepted Complete-MigrationBatch, as the Detail of a SUCCESSFUL approval. An accepted
    // completion is the completion: reporting the approval failed because a read-back could not confirm it invites a second
    // run of writes already made (Known Failure Class 1). It used to require CompleteAfter (or CompleteAfterUTC) to still be
    // set, so a cmdlet that clears or stops returning it once a completion is accepted turned the irreversible write into a
    // reported failure. Nothing here interprets a status: the Detail says what the read-back showed - the status as
    // reported, and whether a completion time is set - or that the state since was not confirmed, and why. Never throws.
    private static string DescribeCompletionReadBack(PowerShell ps, ConnectionErrorTracker tracker, string batchName)
    {
        var accepted = $"Exchange accepted Complete-MigrationBatch for its migration batch {batchName}";
        ps.AddCommand("Get-MigrationBatch")
          .AddParameter("Identity", batchName)
          .AddParameter("ErrorAction", "Stop");
        Collection<PSObject> read;
        try
        {
            read = InvokeOptional(ps, tracker);
        }
        catch (Exception ex)
        {
            return $"{accepted}; reading the batch back failed ({ResolveFailure(ex).primary.TrimEnd('.')}), so its state since was not confirmed.";
        }

        if (read.Count != 1)
            return $"{accepted}; reading the batch back returned {read.Count} batches, so its state since was not confirmed.";

        var status = read[0].Properties["Status"]?.Value?.ToString()?.Trim();
        var reports = string.IsNullOrEmpty(status) ? "no status" : $"status {status}";
        var scheduled = (read[0].Properties["CompleteAfter"]?.Value ?? read[0].Properties["CompleteAfterUTC"]?.Value) is not null;
        return scheduled
            ? $"{accepted}; read back, the batch reports {reports} with a completion time set."
            : $"{accepted}; read back, the batch reports {reports} and no completion time, so the read-back did not confirm the schedule.";
    }

    /// <param name="authority">Everything the write was allowed on, asked again before the command is sent (<see cref="RunRecheckedAsync"/>).</param>
    public Task<PermissionResult> StopMigrationUserAsync(string emailAddress, WriteAuthority? authority)
    {
        var submission = new PermissionWriteSubmission(); // kd-33: a throw before the write command is sent says so (aud-a76)
        return RunRecheckedAsync(authority, (recheck, sent) => submission.TrackAsync(() => RunAsync((ps, tracker) =>
        {
            ps.AddCommand("Stop-MigrationUser")
              .AddParameter("Identity", emailAddress)
              .AddParameter("Confirm", false)
              .AddParameter("ErrorAction", "Stop");
            submission.Submitting(); // kd-33: the write command is invoked next
            SendAction(ps, tracker, sent);
        }, () => ($"Migration stopped for {emailAddress}.", (string?)null), allowRetry: true, beforeFirstCommand: recheck)));
    }

    /// <param name="authority">Everything the write was allowed on, asked again before the command is sent (<see cref="RunRecheckedAsync"/>).</param>
    public Task<PermissionResult> ResumeMigrationUserAsync(string emailAddress, WriteAuthority? authority)
    {
        var submission = new PermissionWriteSubmission(); // kd-33: a throw before the write command is sent says so (aud-a76)
        return RunRecheckedAsync(authority, (recheck, sent) => submission.TrackAsync(() => RunAsync((ps, tracker) =>
        {
            ps.AddCommand("Start-MigrationUser")
              .AddParameter("Identity", emailAddress)
              .AddParameter("Confirm", false)
              .AddParameter("ErrorAction", "Stop");
            submission.Submitting(); // kd-33: the write command is invoked next
            SendAction(ps, tracker, sent);
        }, () => ($"Migration resumed for {emailAddress}.", (string?)null), allowRetry: true, beforeFirstCommand: recheck)));
    }

    /// <param name="authority">Everything the write was allowed on, asked again before the command is sent (<see cref="RunRecheckedAsync"/>).</param>
    public Task<PermissionResult> RemoveMigrationUserAsync(string emailAddress, WriteAuthority? authority)
    {
        var submission = new PermissionWriteSubmission(); // kd-33: a throw before the write command is sent says so (aud-a76)
        return RunRecheckedAsync(authority, (recheck, sent) => submission.TrackAsync(() => RunAsync((ps, tracker) =>
        {
            ps.AddCommand("Remove-MigrationUser")
              .AddParameter("Identity", emailAddress)
              .AddParameter("Confirm", false)
              .AddParameter("ErrorAction", "Stop");
            submission.Submitting(); // kd-33: the write command is invoked next
            SendAction(ps, tracker, sent);
        }, () => ($"Migration user {emailAddress} removed.", (string?)null), allowRetry: true, beforeFirstCommand: recheck)));
    }

    // These three cmdlets return when Exchange ACCEPTS the request, not when the work is done: the
    // batch then sits at Removing / Stopping / Starting for anything from seconds to minutes. The
    // messages say "queued" for that reason - reporting "removed" over a row the operator can still
    // see on screen reads as a broken app, and it was.
    /// <param name="authority">Everything the write was allowed on, asked again before the command is sent (<see cref="RunRecheckedAsync"/>).</param>
    public Task<PermissionResult> RemoveMigrationBatchAsync(string batchName, WriteAuthority? authority)
    {
        var submission = new PermissionWriteSubmission(); // kd-33: a throw before the write command is sent says so (aud-a76)
        return RunRecheckedAsync(authority, (recheck, sent) => submission.TrackAsync(() => RunAsync((ps, tracker) =>
        {
            ps.AddCommand("Remove-MigrationBatch")
              .AddParameter("Identity", batchName)
              .AddParameter("Confirm", false)
              .AddParameter("ErrorAction", "Stop");
            submission.Submitting(); // kd-33: the write command is invoked next
            SendAction(ps, tracker, sent);
        }, () => ($"Migration batch '{batchName}' queued for removal.", (string?)null), allowRetry: true, beforeFirstCommand: recheck)));
    }

    /// <param name="authority">Everything the write was allowed on, asked again before the command is sent (<see cref="RunRecheckedAsync"/>).</param>
    public Task<PermissionResult> StopMigrationBatchAsync(string batchName, WriteAuthority? authority)
    {
        var submission = new PermissionWriteSubmission(); // kd-33: a throw before the write command is sent says so (aud-a76)
        return RunRecheckedAsync(authority, (recheck, sent) => submission.TrackAsync(() => RunAsync((ps, tracker) =>
        {
            ps.AddCommand("Stop-MigrationBatch")
              .AddParameter("Identity", batchName)
              .AddParameter("Confirm", false)
              .AddParameter("ErrorAction", "Stop");
            submission.Submitting(); // kd-33: the write command is invoked next
            SendAction(ps, tracker, sent);
        }, () => ($"Migration batch '{batchName}' queued to stop.", (string?)null), allowRetry: true, beforeFirstCommand: recheck)));
    }

    /// <param name="authority">Everything the write was allowed on, asked again before the command is sent (<see cref="RunRecheckedAsync"/>).</param>
    public Task<PermissionResult> StartMigrationBatchAsync(string batchName, WriteAuthority? authority)
    {
        var submission = new PermissionWriteSubmission(); // kd-33: a throw before the write command is sent says so (aud-a76)
        return RunRecheckedAsync(authority, (recheck, sent) => submission.TrackAsync(() => RunAsync((ps, tracker) =>
        {
            ps.AddCommand("Start-MigrationBatch")
              .AddParameter("Identity", batchName)
              .AddParameter("Confirm", false)
              .AddParameter("ErrorAction", "Stop");
            submission.Submitting(); // kd-33: the write command is invoked next
            SendAction(ps, tracker, sent);
        }, () => ($"Migration batch '{batchName}' queued to start.", (string?)null), allowRetry: true, beforeFirstCommand: recheck)));
    }

    // aud-a23k. A size that could not be read used to be 0 - the read failing, no row, a size that did not parse, and any
    // failure of the archive read at all - which the page showed as an empty mailbox or no size. Each is a marker now (the
    // ReportedCount idea, for a size). Exchange's not-found for the archive is no archive, read from the error's structure
    // or its sentence (aud-a23h's IsNotFound, kd-89). ASSUMPTION, unverified (no live call): Get-MailboxStatistics
    // -Archive reports a mailbox with no archive in one of those shapes; if not, such a mailbox shows "Archive: could not
    // be read (...)" - visible, and no decision reads it. Neither read's catch takes a cancellation (aud-a23g's rule); one
    // escapes to the caller.
    private async Task<MailboxSizes> GetCloudMailboxSizeAsync(string emailAddress)
    {
        return await RunPooledQueryAsync((ps, tracker) =>
        {
            double mailboxGB = 0;
            string? mailboxUnreadable;
            try
            {
                ps.AddCommand("Get-MailboxStatistics")
                  .AddParameter("Identity", emailAddress)
                  .AddParameter("ErrorAction", "Stop");
                (mailboxGB, mailboxUnreadable) = ReadSize(Invoke(ps, tracker), "Exchange returned no mailbox statistics");
            }
            catch (Exception ex) when (!IsCancellation(ex))
            {
                mailboxUnreadable = $"Get-MailboxStatistics failed: {ResolveFailure(ex).primary.TrimEnd('.')}";
            }

            double archiveGB = 0;
            string? archiveUnreadable = null;
            try
            {
                ps.AddCommand("Get-MailboxStatistics")
                  .AddParameter("Identity", emailAddress)
                  .AddParameter("Archive")
                  .AddParameter("ErrorAction", "Stop");
                // aud-a55. Only Exchange's own not-found, by structure or by its sentence about this mailbox (kd-89), is
                // no archive (the IsNotFound catch below). An answer with no row and no error is ReadSize's marker:
                // through ReadUnlessNotFound both came back as no rows, and both were no archive.
                (archiveGB, archiveUnreadable) = ReadSize(InvokeOptional(ps, tracker), "Exchange returned no archive statistics");
            }
            catch (Exception ex) when (IsNotFound(ex, emailAddress)) // kd-89: about the mailbox asked for
            {
                _logger.LogInformation("No archive mailbox found for {Email}", emailAddress);
            }
            catch (Exception ex) when (!IsCancellation(ex))
            {
                archiveUnreadable = $"Get-MailboxStatistics -Archive failed: {ResolveFailure(ex).primary.TrimEnd('.')}";
            }

            return new MailboxSizes(mailboxGB, mailboxUnreadable, archiveGB, archiveUnreadable);
        }, allowRetry: true);
    }

    // aud-a23k. The report, or why there is none - never failure text where the report goes. A failed fetch came back as
    // "Error retrieving report: ...", which the page stored and showed as the report, its activity succeeded, and the bulk
    // export stored as the mailbox's report on a Succeeded row; no statistics row was a null report the page then stored.
    public async Task<MigrationUserReport> GetMigrationUserReportAsync(string emailAddress)
    {
        return await RunPooledQueryAsync((ps, tracker) =>
        {
            try
            {
                ps.AddCommand("Get-MigrationUserStatistics")
                  .AddParameter("Identity", emailAddress)
                  .AddParameter("IncludeReport", true)
                  .AddParameter("ErrorAction", "Stop");

                var results = Invoke(ps, tracker);
                var stats = results.FirstOrDefault();
                if (stats is null)
                    return MigrationUserReport.Failed($"Exchange returned no migration statistics for {emailAddress}");

                var sb = new StringBuilder();

                var error = stats.Properties["Error"]?.Value?.ToString();
                if (!string.IsNullOrWhiteSpace(error))
                    sb.AppendLine($"Error: {error}");

                var errorSummary = stats.Properties["ErrorSummary"]?.Value?.ToString();
                if (!string.IsNullOrWhiteSpace(errorSummary))
                    sb.AppendLine($"Error Summary: {errorSummary}");

                var status = stats.Properties["Status"]?.Value?.ToString();
                sb.AppendLine($"Status: {status}");

                var skippedItemCount = stats.Properties["SkippedItemCount"]?.Value;
                sb.AppendLine($"Skipped Items: {skippedItemCount}");

                var syncedItemCount = stats.Properties["SyncedItemCount"]?.Value;
                sb.AppendLine($"Synced Items: {syncedItemCount}");

                var report = stats.Properties["Report"]?.Value;
                if (report is not null)
                {
                    sb.AppendLine();
                    sb.AppendLine("--- Move Report ---");
                    sb.AppendLine(report.ToString());
                }

                return MigrationUserReport.Of(sb.ToString());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get migration report for {Email}", emailAddress);
                // aud-a23l. In the cmdlet's own words (ResolveFailure): an error written under Stop read "The running
                // command stopped because the preference variable ..." in front of them.
                return MigrationUserReport.Failed(ResolveFailure(ex).primary);
            }
        }, allowRetry: true);
    }

    public async Task<MigrationUserSearchResult> FindMigrationUserBatchAsync(string searchTerm)
    {
        return await RunPooledQueryAsync((ps, tracker) =>
        {
            try
            {
                ps.AddCommand("Get-MigrationUser")
                  .AddParameter("ResultSize", "Unlimited")
                  .AddParameter("ErrorAction", "Stop");

                var results = Invoke(ps, tracker);

                var users = new List<(string Email, string? BatchId)>();
                foreach (var user in results)
                {
                    var email = user.Properties["Identity"]?.Value?.ToString();
                    var batchId = user.Properties["BatchId"]?.Value?.ToString();
                    if (email != null)
                        users.Add((email, batchId));
                }

                return MatchMigrationUser(searchTerm, users);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to search migration users for {Term}", searchTerm);
                // aud-a23l. In the cmdlet's own words (ResolveFailure): it read "Search failed: The running command stopped
                // because the preference variable ..." for an error written under Stop.
                return MigrationUserSearchResult.Failed(ResolveFailure(ex).primary);
            }
        }, allowRetry: true);
    }

    public static MigrationUserSearchResult MatchMigrationUser(
        string searchTerm, List<(string Email, string? BatchId)> users)
    {
        var term = searchTerm.Trim();

        var exact = users.FirstOrDefault(u =>
            u.Email.Equals(term, StringComparison.OrdinalIgnoreCase));

        if (exact.Email != null)
        {
            if (string.IsNullOrEmpty(exact.BatchId))
                return MigrationUserSearchResult.NotFound();
            return MigrationUserSearchResult.Found(exact.BatchId, exact.Email);
        }

        var partials = users
            .Where(u => u.Email.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (partials.Count == 0)
            return MigrationUserSearchResult.NotFound();

        if (partials.Count == 1)
        {
            var match = partials[0];
            if (string.IsNullOrEmpty(match.BatchId))
                return MigrationUserSearchResult.NotFound();
            return MigrationUserSearchResult.Found(match.BatchId, match.Email);
        }

        return MigrationUserSearchResult.Ambiguous(partials.Count);
    }
}
