using System.Management.Automation;
using ExchangeAdminWeb.Models;

namespace ExchangeAdminWeb.Services;

public class DelegationReportService : ExchangeServiceBase
{
    internal const string ModuleId = "DelegationReport";

    /// <summary>What the page says, where the on-premises Send As entries would be, when the module has no on-premises connection.</summary>
    internal const string OnPremNotConfiguredNote =
        "On-premises Send As entries are not shown because this module's on-premises Exchange connection is not configured.";

    /// <summary>What the page says when the on-premises Send As entries could not be read, and why.</summary>
    internal static string OnPremUnreadableNote(string why) =>
        $"On-premises Send As entries could not be read: {why.Trim().TrimEnd('.')}.";

    private readonly Func<string, Task<(OnPremGrantee? Settled, ResolvedRecipient? Recipient)>> _lookUpMailbox;
    private readonly Func<string, ResolvedRecipient, Task<OnPremGrantee>> _bindMailboxAccount;

    public DelegationReportService(ExoConnectionPool exoPool, DelineaService delineaService, ILogger<DelegationReportService> logger, IConfiguration config,
        ModuleCredentialService moduleCredentials, OperationTraceService operationTrace, PermissionValidator validator)
        : this(exoPool, delineaService, logger, config, moduleCredentials, operationTrace,
            validator.LookUpGranteeForOnPremAsync, validator.BindSyncedRecipientOnPremAsync)
    { }

    /// <param name="lookUpMailbox">
    /// Whether the mailbox has an on-premises account at all, as Exchange Online answers it and nothing else is asked
    /// (<see cref="PermissionValidator.LookUpGranteeForOnPremAsync"/>): settled - none, or a lookup that could not be
    /// made - or the directory-synced recipient.
    /// </param>
    /// <param name="bindMailboxAccount">
    /// That recipient's on-premises account, bound as Mailbox Permissions binds the account of a person a right names: the
    /// one object holding the on-premises SID Microsoft Graph reports for it
    /// (<see cref="PermissionValidator.BindSyncedRecipientOnPremAsync"/>).
    /// </param>
    internal DelegationReportService(ExoConnectionPool exoPool, DelineaService delineaService, ILogger<DelegationReportService> logger, IConfiguration config,
        ModuleCredentialService? moduleCredentials, OperationTraceService? operationTrace,
        Func<string, Task<(OnPremGrantee? Settled, ResolvedRecipient? Recipient)>> lookUpMailbox,
        Func<string, ResolvedRecipient, Task<OnPremGrantee>> bindMailboxAccount)
        : base(exoPool, delineaService, logger, config["OnPremExchange:ServerUri"] ?? "", moduleCredentials, ModuleId, operationTrace)
    {
        _lookUpMailbox = lookUpMailbox;
        _bindMailboxAccount = bindMailboxAccount;
    }

    public async Task<DelegationReportResult> GetMailboxDelegationAsync(string emailAddress)
    {
        // Who the mailbox is, asked once. A mailbox with an on-premises account is read in Exchange Online by the mailbox
        // GUID of the very recipient its on-premises account is bound from, so both Send As columns describe one mailbox
        // even if the address typed moves to another between the reads.
        var mailbox = await LookUpMailboxAsync(emailAddress);
        var cloudIdentity = mailbox.Recipient?.ExchangeGuid is { } mailboxGuid ? mailboxGuid.ToString("D") : emailAddress;

        var result = await ReadExchangeOnlineAsync(emailAddress, cloudIdentity);
        if (result.Error is null)
            await ReadOnPremSendAsAsync(result, emailAddress, mailbox);
        return result;
    }

    /// <summary>Whether the mailbox has an on-premises account, as Exchange Online answers it, or why it could not be asked.</summary>
    private readonly record struct MailboxLookup(OnPremGrantee? Settled, ResolvedRecipient? Recipient, string? Failure);

    private async Task<MailboxLookup> LookUpMailboxAsync(string emailAddress)
    {
        try
        {
            var (settled, recipient) = await _lookUpMailbox(emailAddress);
            return new MailboxLookup(settled, recipient, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Whether {Email} has an on-premises account could not be read", emailAddress);
            return new MailboxLookup(null, null,
                $"the mailbox's on-premises account could not be identified ({ex.Message.Split(Environment.NewLine)[0].Trim().TrimEnd('.')})");
        }
    }

    /// <summary>
    /// The on-premises half of the Send As section, for a mailbox that has an on-premises account: its entries, read under
    /// this module's own on-premises credential and bound to the account's objectGUID - or why they are not shown. A
    /// mailbox Exchange Online reports as having no on-premises account opens nothing and says nothing. Never throws.
    /// </summary>
    /// <remarks>
    /// In this order, each step only once the one before it allows it: whether the mailbox has an on-premises account at
    /// all (Exchange Online alone is asked); this module's on-premises configuration, from one read that also says whether
    /// it could be read - not configured, and nothing more is contacted; the account's binding, which reads Microsoft Graph
    /// and the directory under the shared directory-read credentials; then the session. A step that could not be made says
    /// "could not be read" and why, never "not configured".
    /// </remarks>
    private async Task ReadOnPremSendAsAsync(DelegationReportResult result, string emailAddress, MailboxLookup mailbox)
    {
        void Unreadable(string why)
        {
            result.OnPremSendAs = OnPremSendAsState.Unreadable;
            result.OnPremSendAsNote = OnPremUnreadableNote(why);
            _logger.LogWarning("Could not read the on-premises Send As entries of {Email}: {Why}", emailAddress, why);
        }

        void NotConfigured()
        {
            result.OnPremSendAs = OnPremSendAsState.NotConfigured;
            result.OnPremSendAsNote = OnPremNotConfiguredNote;
        }

        static string FirstLine(Exception ex) => ex.Message.Split(Environment.NewLine)[0].Trim().TrimEnd('.');

        if (mailbox.Failure is { } failure)
        {
            Unreadable(failure);
            return;
        }

        var (settled, recipient, _) = mailbox;
        if (settled is { CloudOnly: true })
            return;
        if (settled is not null || recipient is null)
        {
            Unreadable(settled?.Problem ?? "the mailbox's on-premises account could not be identified");
            return;
        }

        if (string.IsNullOrWhiteSpace(_onPremServerUri))
        {
            NotConfigured();
            return;
        }

        ModuleCredentialFailure configuration;
        try
        {
            configuration = _moduleCredentials?.ReadSecretId(_moduleId).Failure ?? ModuleCredentialFailure.ConfigUnreadable;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The configuration of {Module} could not be read", _moduleId);
            configuration = ModuleCredentialFailure.ConfigUnreadable;
        }

        if (configuration == ModuleCredentialFailure.SecretIdNotSet)
        {
            NotConfigured();
            return;
        }
        if (configuration != ModuleCredentialFailure.None)
        {
            Unreadable("the module's configuration could not be read");
            return;
        }

        OnPremGrantee account;
        try
        {
            account = await _bindMailboxAccount(emailAddress, recipient);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The on-premises account of {Email} could not be bound", emailAddress);
            Unreadable($"the mailbox's on-premises account could not be identified ({FirstLine(ex)})");
            return;
        }

        if (string.IsNullOrWhiteSpace(account.DirectoryObjectGuid))
        {
            Unreadable(account.Problem ?? "the mailbox's on-premises account could not be identified");
            return;
        }

        var mailboxAccount = account.DirectoryObjectGuid;
        try
        {
            var read = await OnPremThrottledAsync(async () =>
            {
                // Fetched once the slot is held, not before a wait that can last minutes: the credential Module Config
                // names now is the one the session opens under.
                ModuleCredentialLookup lookup;
                try
                {
                    lookup = _moduleCredentials is null
                        ? new ModuleCredentialLookup(null, ModuleCredentialFailure.ConfigUnreadable)
                        : await _moduleCredentials.LookupCredentialsAsync(_moduleId, "Delegation Report on-premises Send As read");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "The on-premises credential of {Module} could not be retrieved", _moduleId);
                    return OnPremRead.CouldNotBeRead(OnPremCredentialsUnavailable);
                }

                if (lookup.Failure == ModuleCredentialFailure.SecretIdNotSet)
                    return OnPremRead.NotConfigured;
                if (lookup.Credentials is not { } creds)
                {
                    return OnPremRead.CouldNotBeRead(lookup.Failure == ModuleCredentialFailure.ConfigUnreadable
                        ? "the module's configuration could not be read"
                        : OnPremCredentialsUnavailable);
                }

                return OnPremRead.Entries(await ReadOnPremHoldersAsync(creds, mailboxAccount));
            });

            if (read.Why is { } why)
            {
                Unreadable(why);
                return;
            }
            if (read.Holders is not { } holders)
            {
                NotConfigured();
                return;
            }

            result.OnPremSendAsEntries = holders
                .Select(holder => new OnPremSendAsEntry { User = holder.User, Deny = holder.Deny, Inherited = holder.Inherited })
                .ToList();
            result.OnPremSendAs = OnPremSendAsState.Read;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The on-premises Send As read of {Email} failed", emailAddress);
            Unreadable(ResolveFailure(ex).primary.Split(Environment.NewLine)[0]);
        }
    }

    /// <summary>What the on-premises read came to once its slot was held: the entries, not configured, or why it could not be read.</summary>
    private readonly record struct OnPremRead(IReadOnlyList<MailboxPermissionService.OnPremSendAsHolder>? Holders, string? Why)
    {
        public static OnPremRead NotConfigured => new(null, null);

        public static OnPremRead CouldNotBeRead(string why) => new(null, why);

        public static OnPremRead Entries(IReadOnlyList<MailboxPermissionService.OnPremSendAsHolder> holders) => new(holders, null);
    }

    /// <summary>The on-premises throttle's slot, held for <paramref name="operation"/>. A test seam: a test stands in for the wait.</summary>
    internal virtual Task<T> OnPremThrottledAsync<T>(Func<Task<T>> operation) => ThrottledAsync(operation, _onPremThrottle);

    // The mailbox account's Send As entries, in a session opened under the credential given and closed after.
    private Task<IReadOnlyList<MailboxPermissionService.OnPremSendAsHolder>> ReadOnPremHoldersAsync(
        (string username, string password, string domain) creds, string mailboxAccount) =>
        Task.Run(() =>
            {
                using var runspace = OpenOnPremRunspace(CancellationToken.None);
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;

                try
                {
                    ConnectOnPrem(ps, creds.username, creds.password, creds.domain);
                    var session = ps.Runspace.SessionStateProxy.GetVariable("onpremSession");
                    return MailboxPermissionService.ReadOnPremSendAsHolders(ps, session, mailboxAccount);
                }
                finally
                {
                    RemoveOnPremSession(ps);
                }
            });

    /// <param name="emailAddress">The address typed: what the report is labelled and logged by.</param>
    /// <param name="identity">What Exchange Online is asked for: the mailbox GUID of a mailbox with an on-premises account, else the address.</param>
    private async Task<DelegationReportResult> ReadExchangeOnlineAsync(string emailAddress, string identity)
    {
        // Read-only: safe to retry on a dead pooled session.
        return await RunPooledQueryAsync((ps, tracker) =>
        {
            var result = new DelegationReportResult { EmailAddress = emailAddress };

            try
            {
                // Full Access
                ps.AddCommand("Get-MailboxPermission")
                  .AddParameter("Identity", identity)
                  .AddParameter("ErrorAction", "Stop");
                var perms = Invoke(ps, tracker);
                foreach (var perm in perms)
                {
                    var user = perm.Properties["User"]?.Value?.ToString();
                    var accessRights = perm.Properties["AccessRights"]?.Value?.ToString();
                    var isInherited = perm.Properties["IsInherited"]?.Value as bool? ?? true;
                    if (user != null && !isInherited && accessRights?.Contains("FullAccess") == true
                        && !user.Equals("NT AUTHORITY\\SELF", StringComparison.OrdinalIgnoreCase))
                    {
                        result.FullAccess.Add(new DelegationEntry { User = user });
                    }
                }

                // Send As
                ps.AddCommand("Get-RecipientPermission")
                  .AddParameter("Identity", identity)
                  .AddParameter("ErrorAction", "Stop");
                var recipPerms = Invoke(ps, tracker);
                foreach (var perm in recipPerms)
                {
                    var trustee = perm.Properties["Trustee"]?.Value?.ToString();
                    if (trustee != null && !trustee.Equals("NT AUTHORITY\\SELF", StringComparison.OrdinalIgnoreCase))
                    {
                        // Allow and Deny kept: an explicit Deny is listed as one, never as a holder.
                        result.SendAs.Add(new DelegationEntry
                        {
                            User = trustee,
                            AccessControlType = perm.Properties["AccessControlType"]?.Value?.ToString(),
                        });
                    }
                }

                // Calendar
                try
                {
                    var calendarPath = GetCalendarFolderName(ps, identity);
                    ps.AddCommand("Get-MailboxFolderPermission")
                      .AddParameter("Identity", calendarPath)
                      .AddParameter("ErrorAction", "Stop");
                    var calPerms = Invoke(ps, tracker);
                    foreach (var perm in calPerms)
                    {
                        var user = perm.Properties["User"]?.Value?.ToString();
                        var rights = perm.Properties["AccessRights"]?.Value?.ToString();

                        // Review of A18. A row missing either field used to be dropped in
                        // silence, so the section could be short while CalendarError stayed
                        // null - the same lie this finding is about, one row at a time.
                        if (user == null || rights == null)
                        {
                            result.CalendarError ??=
                                "At least one calendar permission could not be read and is missing from this list.";
                            _logger.LogWarning(
                                "Calendar permission row for {Email} had no User or AccessRights and was skipped", emailAddress);
                            continue;
                        }

                        if (!user.Equals("Default", StringComparison.OrdinalIgnoreCase)
                            && !user.Equals("Anonymous", StringComparison.OrdinalIgnoreCase))
                        {
                            result.Calendar.Add(new CalendarDelegationEntry { User = user, AccessRights = rights });
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Audit finding A18. This catch is deliberate - a mailbox with no calendar
                    // folder must not fail the whole report - but it used to swallow the reason
                    // entirely, leaving an empty list that renders as "No calendar delegates"
                    // and an audit row that says the report succeeded. An operator reading
                    // "none" cannot tell it from "we could not look".
                    result.CalendarError = ex.Message.Split(Environment.NewLine)[0];
                    _logger.LogWarning(ex, "Could not retrieve calendar permissions for {Email}", emailAddress);
                }
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                _logger.LogError(ex, "Error getting delegation report for {Email}", emailAddress);
            }

            return result;
        }, allowRetry: true);
    }
}
