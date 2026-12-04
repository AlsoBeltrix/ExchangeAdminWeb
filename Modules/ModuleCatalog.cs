using ExchangeAdminWeb.Authorization;
using Microsoft.AspNetCore.Authorization;

namespace ExchangeAdminWeb.Modules;

public sealed class ModuleCatalog
{
    private readonly IReadOnlyList<AdminModuleDescriptor> _modules;
    private readonly Dictionary<string, AdminModuleDescriptor> _byId;
    private readonly Dictionary<string, AdminModuleDescriptor> _byRoute;
    private readonly Dictionary<string, AdminModuleDescriptor> _byPolicyAlias;

    public ModuleCatalog()
    {
        var modules = RegisterAll().Select(WithPlatformSecretIds).ToList(); // PlatformCutover
        Validate(modules);

        _modules = modules;
        _byId = modules.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        _byRoute = modules.ToDictionary(m => m.Route, StringComparer.OrdinalIgnoreCase);

        _byPolicyAlias = new Dictionary<string, AdminModuleDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in modules)
        {
            _byPolicyAlias.TryAdd(m.MainPermission.PolicyAlias, m);
            foreach (var gp in m.GranularPermissions)
                _byPolicyAlias.TryAdd(gp.PolicyAlias, m);
        }
    }

    /// <summary>
    /// PlatformCutover: the key a secret-ID setting's Delinea Platform counterpart is stored under - the setting's own key
    /// with "Platform" in front (DelineaSecretId -> PlatformDelineaSecretId). One rule for every secret-ID setting.
    /// </summary>
    public static string PlatformSecretIdKey(string key) => "Platform" + key;

    /// <summary>PlatformCutover: what the label of a secret-ID field's Platform counterpart adds to the field's own label.</summary>
    public const string PlatformLabelSuffix = " (Delinea Platform)";

    // PlatformCutover: beside each module secret-ID field, its optional Delinea Platform counterpart. Added here, once,
    // for every module, so that removing it after the cutover is removing this method and its one call.
    private static AdminModuleDescriptor WithPlatformSecretIds(AdminModuleDescriptor module)
    {
        if (!module.ConfigFields.Any(IsSecretIdField))
            return module;

        var fields = new List<ModuleConfigField>();
        foreach (var field in module.ConfigFields)
        {
            fields.Add(field);
            if (IsSecretIdField(field))
            {
                fields.Add(new ModuleConfigField(
                    PlatformSecretIdKey(field.Key),
                    field.Label + PlatformLabelSuffix,
                    "Used in place of the ID above only while this instance is on the Delinea Platform; this field will be removed after the cutover.",
                    Required: false));
            }
        }

        return module with { ConfigFields = fields };
    }

    internal static bool IsSecretIdField(ModuleConfigField field) => // PlatformCutover
        field.Key is "DelineaSecretId" or "GraphDelineaSecretId";

    public IReadOnlyList<AdminModuleDescriptor> GetAll() => _modules;
    // Display order is alphabetical by display name, case-insensitive and culture-independent.
    // OrdinalIgnoreCase is deliberate over a culture-sensitive comparison: it gives the same
    // order on every host and locale, which a hand-maintained integer used to guarantee by
    // accident. No display name begins with a digit or punctuation today.
    public IReadOnlyList<AdminModuleDescriptor> GetOrdered() =>
        _modules.OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    public AdminModuleDescriptor? GetById(string id) => _byId.GetValueOrDefault(id);
    public AdminModuleDescriptor? GetByRoute(string route) => _byRoute.GetValueOrDefault(route);
    public AdminModuleDescriptor? GetByPolicyAlias(string alias) => _byPolicyAlias.GetValueOrDefault(alias);

    /// <summary>
    /// Policy aliases no permission asks any more whose stored group rows are left in the configuration database as they
    /// are, for a version that still asks them: no gate reads them, they are no grant, and nothing rewrites them.
    /// </summary>
    public static readonly IReadOnlySet<string> RetiredPolicyAliases =
        new HashSet<string>(["MailboxPermissionsOnPrem", "CalendarPermissionsOnPrem"], StringComparer.OrdinalIgnoreCase);

    private static readonly Lazy<List<AdminModuleDescriptor>> Declared = new(RegisterAll);

    /// <summary>
    /// The default a module declares for one of its settings: what the setting reads as while it is unset, for the editor
    /// and for the code that reads it alike. Throws for a module or a setting the catalog does not declare.
    /// </summary>
    public static string DefaultValue(string moduleId, string key) =>
        Declared.Value.Single(m => m.Id == moduleId).ConfigFields.Single(f => f.Key == key).DefaultValue;

    /// <summary>
    /// The character a module's list setting is split and joined at, as its field declares it; null for a setting that holds
    /// one value. Throws for a module or a setting the catalog does not declare.
    /// </summary>
    public static char? ListSeparator(string moduleId, string key) =>
        Declared.Value.Single(m => m.Id == moduleId).ConfigFields.Single(f => f.Key == key).ListSeparator;

    /// <summary><see cref="DefaultValue"/> for a setting that holds a whole number.</summary>
    public static int DefaultInt(string moduleId, string key) =>
        int.Parse(DefaultValue(moduleId, key), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary><see cref="DefaultValue"/> for a setting that is on or off.</summary>
    public static bool DefaultBool(string moduleId, string key) => bool.Parse(DefaultValue(moduleId, key));

    public IReadOnlyList<string> GetConfigurablePolicyAliases()
    {
        var result = new List<string>();
        // Same ordering rule as GetOrdered(), so the two stay consistent; each module's main
        // alias still comes immediately before its own granular aliases.
        foreach (var m in _modules
            .Where(m => !m.IsSystemModule && !m.IsConfigOnly)
            .OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(m.MainPermission.PolicyAlias);
            foreach (var gp in m.GranularPermissions)
                result.Add(gp.PolicyAlias);
        }
        return result;
    }

    public void ConfigureAuthorizationPolicies(
        AuthorizationOptions options,
        string[] adminGroups)
    {
        // Fallback policy for endpoints that declare NO authorization metadata.
        // True deny-by-default: an undeclared endpoint (a future health check, download,
        // or minimal API added without an [Authorize] attribute) is blocked for EVERY
        // user until it declares its own catalog-backed policy - not merely opened to any
        // authenticated user, and not gated on the app-wide Security:AllowedGroups list, which
        // the Constitution forbids as a base gate. An endpoint that needs access must declare
        // its own policy.
        //
        // The Blazor component + SignalR hub endpoints are exempt because
        // MapRazorComponents<App>().RequireAuthorization() (Program.cs) stamps the default
        // policy onto them, so this fallback never applies to them. Static assets are
        // served by UseStaticFiles() before UseAuthorization() and never reach this check.
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .RequireAssertion(_ => false)
            .Build();

        var registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var module in _modules.Where(m => m.IsSystemModule))
        {
            var alias = module.MainPermission.PolicyAlias;
            if (!registered.Add(alias)) continue;

            options.AddPolicy(alias, policy => policy
                .RequireAuthenticatedUser()
                .AddRequirements(new GroupAuthorizationRequirement(adminGroups, alias)));
        }

        foreach (var module in _modules.Where(m => !m.IsSystemModule))
        {
            var mainAlias = module.MainPermission.PolicyAlias;
            if (registered.Add(mainAlias))
            {
                options.AddPolicy(mainAlias, policy => policy
                    .RequireAuthenticatedUser()
                    .AddRequirements(new GroupAuthorizationRequirement(mainAlias, dynamic: true)));
            }

            foreach (var gp in module.GranularPermissions)
            {
                if (!registered.Add(gp.PolicyAlias)) continue;

                options.AddPolicy(gp.PolicyAlias, policy => policy
                    .RequireAuthenticatedUser()
                    .AddRequirements(new GroupAuthorizationRequirement(mainAlias, dynamic: true))
                    .AddRequirements(new GroupAuthorizationRequirement(gp.PolicyAlias, dynamic: true)));
            }
        }
    }

    private static List<AdminModuleDescriptor> RegisterAll() =>
    [
        new()
        {
            Id = "ExchangeOnline",
            DisplayName = "Exchange Online",
            Description = "Exchange Online PowerShell connection, required by every Exchange-dependent module.",
            Route = "exchange-online-config",
            IconCss = "bi bi-cloud-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = false,
            IsSystemModule = false,
            IsConfigOnly = true,
            Version = "1.0.7",
            MainPermission = new(
                "Access",
                "ExchangeOnline",
                "Nothing on its own - no page or code checks this permission; the Exchange Online connection settings page is reached through Admin Settings access instead."),
            ConfigFields = [
                new("AppId", "App Registration ID (GUID)", "Azure AD app registration for EXO PowerShell"),
                new("Organization", "Organization", "e.g. contoso.onmicrosoft.com"),
                new("CertificateSubject", "Certificate Subject", "e.g. CN=EXO-Automation", DefaultValue: "CN=EXO-Automation")
            ]
        },
        new()
        {
            Id = "MailboxPermissions",
            DisplayName = "Mailbox Permissions",
            Description = "Grant or revoke Full Access and Send As permissions on Exchange Online and on-premises mailboxes.",
            Route = "mailbox-permissions",
            IconCss = "bi bi-person-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = true,
            IsSystemModule = false,
            Version = "1.9.15",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "MailboxPermissions",
                "Open the module, look up a mailbox, and grant or revoke Full Access and Send As on it, whether it lives in Exchange Online or on the on-premises Exchange servers, including both halves of Send As on a synced mailbox.",
                FailClosed: true),
            ConfigFields = [
                new("DelineaSecretId", "On-Prem Exchange Delinea Secret ID", "Secret Server ID of the on-prem Exchange credential, used for on-premises mailboxes and for the on-premises half of Send As on a synced cloud mailbox", Required: false),
                new("PreventSelfGrant", "Prevent Self-Grant", "Block users from granting permissions to themselves - applies to all permission operations but a grant to a calendar's built-in Default or Anonymous entry", Required: false, DefaultValue: "true", FieldType: ConfigFieldType.Boolean)
            ]
        },
        new()
        {
            Id = "CalendarPermissions",
            DisplayName = "Calendar",
            Description = "Set or remove calendar sharing permissions on Exchange Online and on-premises mailboxes.",
            Route = "calendar-permissions",
            IconCss = "bi bi-calendar-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = true,
            IsSystemModule = false,
            Version = "1.5.15",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "CalendarPermissions",
                "Open the module and set or remove calendar sharing permissions on a mailbox, whether it lives in Exchange Online or on the on-premises Exchange servers.",
                FailClosed: true),
            ConfigFields = [
                new("DelineaSecretId", "On-Prem Exchange Delinea Secret ID", "Secret Server ID for the on-prem Exchange credential used by calendar permission operations", Required: false)
            ]
        },
        new()
        {
            Id = "Migration",
            DisplayName = "Exchange Migration",
            Description = "Check migration eligibility and create migration batches for Exchange Online and on-premises mailboxes.",
            Route = "migration",
            IconCss = "bi bi-arrow-left-right-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = true,
            IsSystemModule = false,
            Version = "1.27.32",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "MigrationCheck",
                "Open the module, test whether a mailbox is eligible to migrate, and read the migration batch list; no batch is created or changed.",
                FailClosed: true),
            GranularPermissions = [
                new("Create", "MigrationCreate",
                    "Create migration batches for eligible mailboxes, singly or from a bulk list, which starts real mailbox moves.",
                    FailClosed: true),
                new("Manage", "MigrationManage",
                    "Complete, stop, resume and delete existing migration batches, singly or in bulk; deleting a batch cancels the moves in it.",
                    FailClosed: true)
            ],
            ConfigFields = [
                new("HybridEndpoint", "Hybrid Endpoint", "Migration endpoint name", DefaultValue: "hybrid1"),
                new("CloudTargetDeliveryDomain", "Cloud Target Domain", "e.g. contoso.mail.onmicrosoft.com"),
                new("OnPremTargetDeliveryDomain", "On-Prem Target Domain", "e.g. contoso.com"),
                new("OnPremTargetDatabases", "On-Prem Target Databases", "Comma-separated target mailbox databases; each move-back batch spreads its mailboxes across all of them."),
                new("DelineaSecretId", "On-Prem Exchange Delinea Secret ID", "Secret Server ID for the on-prem Exchange credential used by migration eligibility checks", Required: false),
                new("CloudQuotaGB", "Cloud Quota (GB)", "Max size for cloud migration, applied to the primary mailbox and the archive separately (their combined size is not checked).", DefaultValue: "99"),
                new("ExcludedADGroups", "Excluded AD Groups", "Comma-separated groups whose direct members are excluded from cloud migration, each as Get-ADGroup -Identity takes it (sAMAccountName, SID or objectGUID - not a distinguished name).", Required: false,
                    FieldType: ConfigFieldType.AdGroup, ListSeparator: ',')
            ]
        },
        new()
        {
            Id = "DelegationReport",
            DisplayName = "Delegation Report",
            Description = "View current mailbox delegation assignments including Full Access, Send As, and Calendar permissions.",
            Route = "delegation-report",
            IconCss = "bi bi-people-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = true,
            IsSystemModule = false,
            Version = "1.1.6",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "DelegationReport",
                "Open the module and read who holds Full Access, Send As and calendar rights on any mailbox; read-only, nothing is changed."),
            ConfigFields = [
                new("DelineaSecretId", "On-Prem Exchange Delinea Secret ID", "Secret Server ID of the on-prem Exchange credential, used to read the on-premises Send As entries of a mailbox that has an on-premises account", Required: false)
            ]
        },
        new()
        {
            Id = "MessageTrace",
            DisplayName = "Message Analysis",
            Description = "Analyze message headers and trace delivery through Exchange Online and on-premises transport logs.",
            Route = "message-analysis",
            IconCss = "bi bi-envelope-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = true,
            IsSystemModule = false,
            Version = "1.9.11",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "MessageTrace",
                "Open the module and analyse message headers pasted in or uploaded as a file; the analysis runs in the app and reads nothing from Exchange. Searching message traces needs Trace Search below as well.",
                FailClosed: true,
                DisplayName: "Header Analysis"),
            GranularPermissions = [
                new("Search", "MessageTraceSearch",
                    "Search message traces: read any user's senders, recipients, subjects, delivery status and IP addresses across Exchange Online and the on-premises transport logs, each message's delivery trail, and every operator's detail exports. Works only for members who also hold Header Analysis above.",
                    FailClosed: true,
                    DisplayName: "Trace Search",
                    RequiredByJobs: true)
            ],
            ConfigFields = [
                new("DelineaSecretId", "On-Prem Exchange Delinea Secret ID", "Secret Server ID for the on-prem Exchange credential used by message tracking", Required: false)
            ]
        },
        new()
        {
            Id = "RecipientLookup",
            DisplayName = "Recipient Lookup",
            Description = "Look up mailbox details including size, quotas, archive status, and recipient type.",
            Route = "recipient-lookup",
            IconCss = "bi bi-search-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = true,
            IsSystemModule = false,
            Version = "1.8.4",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "RecipientLookup",
                "Open the module and read mailbox details such as size, quotas, archive state and recipient type; read-only."),
            ConfigFields = [
                new("DelineaSecretId", "On-Prem Exchange Delinea Secret ID", "Secret Server ID for the on-prem Exchange credential used by recipient lookup", Required: false)
            ]
        },
        new()
        {
            Id = "OutOfOffice",
            DisplayName = "Out of Office",
            Description = "View or configure automatic reply (out of office) settings for Exchange Online and on-premises mailboxes.",
            Route = "out-of-office",
            IconCss = "bi bi-clock-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = true,
            IsSystemModule = false,
            Version = "1.2.13",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "OutOfOffice",
                "Open the module and read or change any mailbox's automatic reply state, schedule and reply text, whether the mailbox lives in Exchange Online or on the on-premises Exchange servers.",
                FailClosed: true),
            ConfigFields = [
                new("DelineaSecretId", "On-Prem Exchange Delinea Secret ID", "Secret Server ID of the on-prem Exchange credential used to read and set auto-replies on on-premises mailboxes; until it is set, an on-premises mailbox is refused.", Required: false)
            ]
        },
        new()
        {
            Id = "BlockedSenders",
            DisplayName = "Blocked Senders",
            Description = "View and unblock Exchange Online blocked senders (accounts blocked from sending mail for outbound spam).",
            Route = "blocked-senders",
            IconCss = "bi bi-envelope-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.5.20",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "BlockedSenders",
                "Open the module and read which accounts Exchange Online has blocked from sending mail for outbound spam; read-only on its own.",
                FailClosed: true),
            GranularPermissions = [
                new("Unblock", "BlockedSendersUnblock",
                    "Unblock a listed account, restoring its ability to send mail before the outbound spam that blocked it has necessarily been dealt with.",
                    FailClosed: true)
            ]
        },
        new()
        {
            Id = "GroupManagement",
            DisplayName = "AD Group Management",
            Description = "Search, view membership, and manage on-premises Active Directory groups.",
            Route = "group-management",
            IconCss = "bi bi-people-fill-nav-menu",
            Category = ModuleCategories.DirectoryAndGroups,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "2.16.21",
            MainPermission = new(
                "Access",
                "GroupManagement",
                "Open the module and search on-premises Active Directory groups across the forest and read their membership; read-only on its own.",
                FailClosed: true),
            GranularPermissions = [
                new("OnPrem", "GroupManagementOnPrem",
                    "Add and remove members on any on-premises Active Directory group found here - the only permission in this module that writes to the directory.",
                    FailClosed: true)
            ],
            ConfigFields = [
                new("DelineaSecretId", "On-Prem AD Delinea Secret ID", "Secret Server ID for the AD credential used by group membership operations", Required: false)
            ]
        },
        new()
        {
            Id = "M365GroupManagement",
            DisplayName = "M365 Group Management",
            Description = "Create, modify, and delete Microsoft 365 groups and manage their members and owners via Graph API.",
            Route = "m365-group-management",
            IconCss = "bi bi-people-fill-nav-menu",
            Category = ModuleCategories.DirectoryAndGroups,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.9.15",
            MainPermission = new(
                "Access",
                "M365GroupManagement",
                "Open the module and create, rename, delete Microsoft 365 groups and change their members and owners through Graph; deleting a group is the destructive action here.",
                FailClosed: true),
            ConfigFields = [
                new("GraphDelineaSecretId", "Graph App Delinea Secret ID", "Secret Server secret with fields: Tenant ID, Application ID, Client Secret (requires Group.ReadWrite.All, and User.Read.All to resolve a typed UPN or address - a guest's address or an alias, by mail or proxy address - to its object id)")
            ]
        },
        new()
        {
            Id = "Comms10k",
            DisplayName = "Comms-10k",
            Description = "Manage the broadcast distribution list for company-wide communications.",
            Route = "comms-10k",
            IconCss = "bi bi-people-fill-nav-menu",
            Category = ModuleCategories.DirectoryAndGroups,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.4.38",
            MainPermission = new(
                "Access",
                "Comms10k",
                "Open the module and replace the entire membership of the company-wide broadcast distribution list from an uploaded CSV; anyone absent from the file is removed.",
                FailClosed: true),
            ConfigFields = [
                new("DelineaSecretId", "AD Delinea Secret ID", "Secret Server ID for the AD credential used by Comms-10k operations")
            ]
        },
        new()
        {
            Id = "SelfServiceGroups",
            DisplayName = "Self-Service Groups",
            Description = "View and manage membership of the on-premises Active Directory groups you own and are permitted to update.",
            Route = "self-service-groups",
            IconCss = "bi bi-people-fill-nav-menu",
            Category = ModuleCategories.DirectoryAndGroups,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.14.16",
            MainPermission = new(
                "Access",
                "SelfServiceGroups",
                "Open the module and add or remove members on only those on-premises Active Directory groups the signed-in operator already owns or has directory write rights to.",
                FailClosed: true),
            ConfigFields = [
                new("DelineaSecretId", "On-Prem AD Delinea Secret ID", "Secret Server ID for the AD credential used to read group ownership/ACLs and write membership")
            ]
        },
        new()
        {
            Id = "MfaReset",
            DisplayName = "MFA Reset",
            Description = "Reset multi-factor authentication methods for users, forcing re-registration at next sign-in.",
            Route = "mfa-reset",
            IconCss = "bi bi-person-fill-nav-menu",
            Category = ModuleCategories.IdentityAndAccess,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.6.23",
            MainPermission = new(
                "Access",
                "MfaReset",
                "Open the module and clear a user's registered multi-factor authentication methods, which locks them out of sign-in until they re-register.",
                FailClosed: true),
            ConfigFields = [
                new("GraphDelineaSecretId", "Graph App Delinea Secret ID", "Secret Server secret containing Tenant ID, Application ID, and Client Secret fields")
            ]
        },
        new()
        {
            Id = "CloudPasswordReset",
            DisplayName = "Cloud Password Reset",
            Description = "Reset the password of a cloud-only Entra ID account and email it to the account's owner.",
            Route = "cloud-password-reset",
            IconCss = "bi bi-person-fill-nav-menu",
            Category = ModuleCategories.IdentityAndAccess,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.2.18",
            MainPermission = new(
                "Access",
                "CloudPasswordReset",
                "Open the module and reset the password of a cloud-only Entra ID account, admin-role accounts included; the new password is emailed to the account's owner, never shown to the operator.",
                FailClosed: true),
            GranularPermissions = [
                new("Reveal", "CloudPasswordResetReveal",
                    "Also see the new password on screen when the module finds no owner mailbox - the only way an operator can learn one, so grant it to as few people as possible.",
                    FailClosed: true)
            ],
            ConfigFields = [
                new("GraphDelineaSecretId", "Graph App Delinea Secret ID", "Secret Server secret containing Tenant ID, Application ID, and Client Secret fields"),
                new("ValidateTickets", "Validate ServiceNow tickets", "On: a ticket must validate through ServiceNow before a reset runs; off: any non-blank ticket is accepted.", Required: false, DefaultValue: "false", FieldType: ConfigFieldType.Boolean),
                // docs/CloudPasswordResetEmployeeId-Plan.md 4.3. Off by default; the endings have no default, because they
                // are a fact about one deployment and this repo names none (Architectural Invariant 7). The keys are
                // CloudPasswordResetService's FillMissingEmployeeIdKey and OwnerNameEndingsKey; a catalog test holds them equal.
                new("FillMissingEmployeeId", "Fill in a missing employee ID", "On: an account with no employee ID is matched to its owner by name (the part before the @, less an ending below), and the reset shows that person, saves their employee ID on the account and emails them the password. Anyone who can reset passwords here can trigger that save.", Required: false, DefaultValue: "false", FieldType: ConfigFieldType.Boolean),
                new("OwnerNameEndings", "Cloud admin account name endings", "Comma-separated endings your cloud admin account names add to their owner's logon name (the longest match is removed before the lookup); blank if they add none.", Required: false)
            ]
        },
        new()
        {
            Id = "AccountLockoutRemediation",
            DisplayName = "Account Lockout Remediation",
            Description = "Identify account lockout source machines and log selected accounts off from implicated or scoped domain computers.",
            Route = "account-lockout-remediation",
            IconCss = "bi bi-person-fill-nav-menu",
            Category = ModuleCategories.IdentityAndAccess,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.3.15",
            MainPermission = new(
                "Access",
                "AccountLockoutRemediation",
                "Open the module and read domain controller lockout events to find which machines are locking an account out; investigation only, nothing is changed.",
                FailClosed: true),
            GranularPermissions = [
                new("Logoff", "AccountLockoutRemediationLogoff",
                    "Log the account off the implicated or scoped computers over WinRM, ending its live sessions there along with any unsaved work in them.",
                    FailClosed: true)
            ],
            ConfigFields = [
                new("DelineaSecretId", "AD Delinea Secret ID", "Secret Server ID for the AD credential used to read lockout events, query computer sessions, and log off target sessions"),
                new("DefaultThrottleLimit", "Default Throttle Limit", "Default WinRM fan-out throttle limit. Valid range: 1-256.", Required: false, DefaultValue: "32"),
                new("MaxSweepTargets", "Maximum Sweep Targets", "Maximum computers allowed in a scoped sweep; 0 for no module limit.", Required: false, DefaultValue: "10000")
            ]
        },
        new()
        {
            Id = "ConferenceRooms",
            DisplayName = "Conference Rooms",
            Description = "Configure room lists, metadata, booking policies, calendar permissions, and room type templates for Exchange conference rooms.",
            Route = "conference-rooms",
            IconCss = "bi bi-calendar-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "2.22.19",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "ConferenceRooms",
                "Open the module and change room metadata, room lists, booking policies, calendar permissions and room-type templates, which decides who may book each room.",
                FailClosed: true),
            ConfigFields = [
                new("DelineaSecretId", "AD Delinea Secret ID", "Secret Server ID for the on-premises account that writes a synced room's AD attributes (City/State/Country, room type tag, room-list membership) and, through on-premises Exchange, its mail tip"),
                new("DefaultArbiterGroup", "Default Arbiter Group", "Default group with editor permissions on room calendars (e.g. room-admins@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ExecConfCoordinatorsGroup", "Exec Conf Coordinators Group", "Group for executive conference coordinators (e.g. exec-coordinators@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ConfExecAdminsGroup", "Conf Exec Admins Group", "Executive conference admins group (e.g. exec-admins@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ConfExecVPsGroup", "Conf Exec VPs Group", "Executive VP booking group (e.g. exec-vps@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ConfAdminsGroup", "Conf Admins Group", "General conference admins group for restricted rooms (e.g. conf-admins@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ConfCEOGroup", "CEO Room Group", "Group for CEO room booking (e.g. ceo-room@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ConfExceptionGroup", "Exception Room Group", "Group for exception room booking (e.g. exception-room@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ADGTAdminsGroup", "ADGT Meeting Room Admins", "ADGT site-specific admins group (e.g. adgt-admins@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("RestrictedMailTip", "Restricted Room MailTip", "Mail tip given to Restricted rooms outside the ADGT site; leave it blank and those rooms get no mail tip.", Required: false),
                new("ExecMailTip", "Executive Room MailTip", "Mail tip given to Executive rooms; leave it blank and Executive rooms get no mail tip.", Required: false),
                new("RestrictedContactEmail", "Restricted Contact Email", "Contact email shown in restricted room responses (e.g. conf-admins@example.com)"),
                new("ExecContactEmail", "Exec Contact Email", "Contact email shown in exec room responses (e.g. exec-admins@example.com)"),
                new("ADGTContactEmail", "ADGT Contact Email", "Contact email for ADGT restricted rooms (e.g. adgt-admins@example.com)")
            ]
        },
        new()
        {
            Id = "NamedLocations",
            DisplayName = "Named Locations",
            Description = "Manage Entra ID Conditional Access named locations (IP ranges and country/region lists).",
            Route = "named-locations",
            IconCss = "bi bi-geo-alt-fill-nav-menu",
            Category = ModuleCategories.IdentityAndAccess,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.6.18",
            MainPermission = new(
                "Access",
                "NamedLocations",
                "Open the module and create, edit or delete the Conditional Access named locations - the IP ranges and countries tenant sign-in policies are evaluated against.",
                FailClosed: true),
            ConfigFields = [
                new("GraphDelineaSecretId", "Graph App Delinea Secret ID", "Secret Server secret containing Tenant ID, Application ID, and Client Secret fields (requires Policy.ReadWrite.ConditionalAccess)")
            ]
        },
        new()
        {
            Id = "EmergencyDisable",
            DisplayName = "Emergency Disable",
            Description = "Rapidly disable a compromised user account across on-prem AD and Entra ID with session revocation.",
            Route = "emergency-disable",
            IconCss = "bi bi-person-fill-nav-menu",
            Category = ModuleCategories.IdentityAndAccess,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.9.5",
            MainPermission = new(
                "Access",
                "EmergencyDisable",
                "Open the module and disable a user in on-premises AD and Entra ID, reset their password and revoke their sign-in sessions in one run, and sign a disabled user out again.",
                FailClosed: true),
            GranularPermissions = [],
            ConfigFields = [
                new("DelineaSecretId", "AD Delinea Secret ID", "Secret Server ID for the AD credential with account disable and password reset permissions"),
                new("GraphDelineaSecretId", "Graph Delinea Secret ID", "Secret Server secret containing Tenant ID, Application ID, and Client Secret fields"),
                new("NotifySecurityTeam", "Security Team Email", "Email address(es) for immediate notification on disable actions, comma- or semicolon-separated. The administrators (Email:AdminNotificationEmail) are notified as well; blank notifies the administrators only"),
                // Optional on purpose. Required: true would flip IsModuleConfigured to false for
                // every existing install (Services/ModuleConfigService.cs). Blank means the
                // lockdown step is unavailable, not that a disable fails.
                new("LockdownOuDn", "Lockdown OU",
                    "OU a disabled account is moved into, outside the delegation that allows routine re-enablement; blank makes the lockdown step unavailable.",
                    Required: false, FieldType: ConfigFieldType.OU)
            ]
        },
        new()
        {
            Id = "TrueLastLogon",
            DisplayName = "True Last Logon",
            Description = "When one person really last logged on, asked of every domain controller and of the cloud sign-in logs together, with how far the answer can be trusted.",
            Route = "true-last-logon",
            // The one nav-menu icon class that actually fits this module. Unlike the reused
            // gear above, bi-clock-fill-nav-menu already exists in NavMenu.razor.css, so the
            // package validator's icon check passes without adding CSS.
            IconCss = "bi bi-clock-fill-nav-menu",
            Category = ModuleCategories.IdentityAndAccess,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.0.6",
            // One permission, no granular tier: the module reads and mutates nothing anywhere.
            // Classified NON-ALERTING under the Constitution's notification rule - it exposes
            // logon timestamps already visible in AD and Entra, and it is an account-hygiene
            // lookup rather than a security-response surface, so the audit record is sufficient
            // and no administrator alert is sent.
            MainPermission = new(
                "Access",
                "TrueLastLogon",
                "Open the module and look up when one account last logged on, exposing logon timestamps, the recording domain controller and sign-in detail (IP address, application, conditional-access result); read-only.",
                FailClosed: true),
            GranularPermissions = [],
            ConfigFields = [
                new("GraphDelineaSecretId", "Graph App Delinea Secret ID",
                    "Secret Server secret (Tenant ID, Application ID, Client Secret) of an app holding both AuditLog.Read.All and User.Read.All (User.ReadBasic.All is not enough); unset, the cloud half reports itself not checked.")
            ]
        },
        new()
        {
            Id = "RiskyUsers",
            DisplayName = "Risky Users",
            Description = "Review Microsoft Entra ID Protection risky users and their risk history.",
            Route = "risky-users",
            IconCss = "bi bi-person-fill-nav-menu",
            Category = ModuleCategories.IdentityAndAccess,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.6.20",
            MainPermission = new(
                "Access",
                "RiskyUsers",
                "Open the module and read which users Entra ID Protection considers risky, with their risk level, state and detection history; read-only.",
                FailClosed: true),
            GranularPermissions = [
                new("Remediate", "RiskyUsersRemediate",
                    "Dismiss a user's risk, or mark them confirmed safe or confirmed compromised, changing the risk state that Conditional Access policies are evaluated against.",
                    FailClosed: true)
            ],
            ConfigFields = [
                new("GraphDelineaSecretId", "Graph App Delinea Secret ID", "Secret Server secret (Tenant ID, Application ID, Client Secret) of an app holding IdentityRiskyUser.Read.All, plus IdentityRiskyUser.ReadWrite.All for remediation; needs Microsoft Entra ID P2."),
                new("MaxTotalRows", "Maximum Total Rows", "Most risky users one query fetches across all pages (default 10000); past it, the list shows what it got and says it is partial.", Required: false, DefaultValue: "10000")
            ]
        },
        new()
        {
            Id = "DhcpAuthorization",
            DisplayName = "DHCP Authorization",
            Description = "Authorize and deauthorize DHCP servers in Active Directory, with Enterprise Admin credentials from Secret Server.",
            Route = "dhcp-authorization",
            IconCss = "bi bi-gear-fill-nav-menu",
            Category = ModuleCategories.Infrastructure,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.9.17",
            MainPermission = new(
                "Access",
                "DhcpAuthorization",
                "Open the module and authorize or deauthorize DHCP servers in Active Directory; deauthorizing a live server stops it issuing address leases.",
                FailClosed: true),
            ConfigFields = [
                new("DelineaSecretId", "Enterprise Admin Delinea Secret ID", "Secret Server ID for the Enterprise Admin credential used for DHCP operations")
            ]
        },
        new()
        {
            Id = "BitLockerRecovery",
            DisplayName = "BitLocker Recovery",
            Description = "Look up BitLocker recovery keys, including keys for machines removed from Active Directory.",
            Route = "bitlocker-recovery",
            // Reused deliberately: a padlock would read better, but no shield or lock class
            // exists in the host CSS today and the package validator rejects an icon class it
            // cannot find. Adding one is a separate change.
            IconCss = "bi bi-gear-fill-nav-menu",
            Category = ModuleCategories.Infrastructure,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.3.10",
            // Fail-closed: a recovery key decrypts an entire disk.
            MainPermission = new(
                "Access",
                "BitLockerRecovery",
                "Open the module and search for and reveal BitLocker recovery keys, each of which decrypts a whole disk; a ticket is required and every search and reveal is audited.",
                FailClosed: true),
            ConfigFields = [
                new(
                    "ArchiveDatabasePath",
                    "Archive Database Path",
                    "Full local path (not UNC) to the BitLocker recovery key SQLite database the scheduled export writes."),
                new(
                    "DelineaSecretId",
                    "AD Reader Delinea Secret ID",
                    "Secret Server secret for the AD account allowed to read msFVE-RecoveryPassword; needed only for the live AD fallback.",
                    Required: false),
                new(
                    "ActiveDirectorySearchBase",
                    "Active Directory Search Base",
                    "Optional DN limiting live BitLocker recovery searches to one AD subtree.",
                    Required: false, FieldType: ConfigFieldType.SearchBase),
                new(
                    "ActiveDirectoryServer",
                    "Active Directory Server",
                    "Optional domain controller used for live BitLocker recovery searches.",
                    Required: false),
                new(
                    "SearchResultLimit",
                    "Search Result Limit",
                    "Maximum rows returned by one search, capped at 500.",
                    Required: false,
                    DefaultValue: "50"),
                new(
                    "ValidateTickets",
                    "Validate Tickets Against ServiceNow",
                    "A ticket is always required; on, it must also validate against ServiceNow, and every search is refused while the ServiceNow integration is not enabled.",
                    Required: false,
                    DefaultValue: "false",
                    FieldType: ConfigFieldType.Boolean)
            ]
        },
        new()
        {
            Id = "DefenderEndpointDevices",
            DisplayName = "Defender for Endpoint Devices",
            Description = "List and export Microsoft Defender for Endpoint devices, including devices discovered on the network that can be onboarded but are not.",
            Route = "defender-endpoint-devices",
            // Reused deliberately, same reason as IntuneDevices below and BitLockerRecovery above:
            // no device or shield icon class exists in wwwroot/app.css today and
            // tools/validate-module-package.ps1 rejects an icon class it cannot find. Adding one is
            // a separate change.
            IconCss = "bi bi-gear-fill-nav-menu",
            Category = ModuleCategories.Infrastructure,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.6.26",
            // One permission, no granular tier: the module reads and exports and mutates nothing.
            MainPermission = new(
                "Access",
                "DefenderEndpointDevices",
                "Open the module and view or export the Defender for Endpoint device inventory, including network-discovered devices that are not onboarded, with their IP and MAC addresses; read-only.",
                FailClosed: true),
            GranularPermissions = [],
            ConfigFields = [
                new("GraphDelineaSecretId", "Graph App Delinea Secret ID",
                    "Secret Server secret (Tenant ID, Application ID, Client Secret) of an app holding both Machine.Read.All on WindowsDefenderATP and ThreatHunting.Read.All on Microsoft Graph."),
                new("MaxDevices", "Maximum Devices",
                    "Most devices one run holds (default 100000); past it the report is refused rather than returned partial, so raise it or narrow the filters.",
                    Required: false, DefaultValue: "100000"),
                new("IncludeDiscoverySources", "Include Discovery Sources",
                    "Run the advanced hunting query behind the discovery sources, device type, vendor and model columns; turn off if the app registration lacks ThreatHunting.Read.All.",
                    Required: false, DefaultValue: "true", FieldType: ConfigFieldType.Boolean)
            ]
        },
        new()
        {
            Id = "IntuneDevices",
            DisplayName = "Intune Devices",
            Description = "Search Intune managed devices, view device detail, and delete, retire or wipe a device.",
            Route = "intune-devices",
            // Reused deliberately, same reason as BitLockerRecovery above: no device/laptop icon
            // class exists in wwwroot/app.css today and the package validator rejects an icon
            // class it cannot find. Adding one is a separate change.
            IconCss = "bi bi-gear-fill-nav-menu",
            Category = ModuleCategories.Infrastructure,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.6.20",
            // Fail-closed throughout: device inventory is not address-book data (docs/IntuneDeviceManagement-Plan.md).
            MainPermission = new(
                "Access",
                "IntuneDevices",
                "Open the module, search Intune managed devices and view device detail; required before any other Intune Devices permission has effect.",
                FailClosed: true),
            GranularPermissions = [
                new("Delete", "IntuneDevicesDelete",
                    "Delete a device's Intune record; company data stays on the device until it next checks in, and its Entra ID object is untouched.",
                    FailClosed: true),
                new("Privileged", "IntuneDevicesPrivileged",
                    "Retire (remove company data and management) or Wipe (factory reset) a device - the destructive tier.",
                    FailClosed: true),
                new("EntraDelete", "IntuneDevicesEntraDelete",
                    "Also remove the device's Entra ID directory object, via the checkbox beside each action.",
                    FailClosed: true)
            ],
            ConfigFields = [
                new("GraphDelineaSecretId", "Graph App Delinea Secret ID",
                    "Secret Server secret containing Tenant ID, Application ID, and Client Secret fields"),
                new("SearchResultLimit", "Search Result Limit",
                    "Devices returned per search. Defaults to 50, capped at 500.",
                    Required: false, DefaultValue: "50")
                // Deliberately NO notification or Entra-removal default fields (owner ruling
                // 2026-09-02, .agents/decisions.md): whether to email the affected user, and whether
                // to also remove the Entra ID device object, are decisions the operator running the
                // action makes at that moment - not deployment-wide settings. The checkboxes on the
                // page carry fixed starting states from IntuneDeviceService instead.
            ]
        },
        new()
        {
            Id = "ServiceHealth",
            DisplayName = "Service Health",
            Description = "Microsoft 365 service status and open service incidents, read from the Microsoft Graph service announcements API.",
            Route = "service-health",
            // Reused deliberately, same reason as IntuneDevices above: no status/heartbeat icon
            // class exists in wwwroot/app.css today and the package validator rejects an icon
            // class it cannot find. Adding one is a separate change.
            IconCss = "bi bi-gear-fill-nav-menu",
            Category = ModuleCategories.Infrastructure,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.3.8",
            // One permission, no granular tier: the module reads and renders, and mutates
            // nothing (docs/ServiceHealth-Plan.md).
            MainPermission = new(
                "Access",
                "ServiceHealth",
                "Open the module and view current Microsoft 365 service status and the tenant's open incidents; read-only.",
                FailClosed: true),
            GranularPermissions = [],
            ConfigFields = [
                new("GraphDelineaSecretId", "Graph App Delinea Secret ID",
                    "Secret Server secret containing Tenant ID, Application ID, and Client Secret fields (the app registration needs ServiceHealth.Read.All)")
            ]
        },
        new()
        {
            Id = "LicensingUpdates",
            DisplayName = "Licensing Updates",
            Description = "Bulk update Exchange licensing SKU assignments (extensionAttribute11) via CSV upload.",
            Route = "licensing-updates",
            IconCss = "bi bi-list-nested-nav-menu",
            Category = ModuleCategories.IdentityAndAccess,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.1.24",
            MainPermission = new(
                "Access",
                "LicensingUpdates",
                "Open the module and bulk-write the Exchange licensing value (extensionAttribute11) onto every user named in an uploaded CSV, in one run.",
                FailClosed: true),
            GranularPermissions = [],
            ConfigFields = [
                new("DelineaSecretId", "AD Delinea Secret ID", "Secret Server ID for the AD credential used to write extensionAttribute11"),
                new("AllowedLicenseTypes", "Allowed License Types", "Comma-separated valid license values", Required: false, DefaultValue: "E5,EOP2+SOP2,F3,F3+EOP1")
            ]
        },
        new()
        {
            Id = "ADAttributeEditor",
            DisplayName = "AD Attribute Editor",
            Description = "View and edit allowlisted Active Directory attributes for on-premises user accounts.",
            Route = "ad-attribute-editor",
            IconCss = "bi bi-person-fill-nav-menu",
            Category = ModuleCategories.DirectoryAndGroups,
            EnabledByDefault = false,
            IsSystemModule = false,
            Version = "1.7.31",
            MainPermission = new(
                "Access",
                "ADAttributeEditor",
                "Open the module and look up an on-premises user; no attribute can be edited until one of the level permissions below is also granted.",
                FailClosed: true),
            GranularPermissions = [
                new("Level1", "ADAttributeEditorLevel1",
                    "Edit the allowlisted attributes marked level 1 on this module's Editable Attributes tab - the least sensitive tier.",
                    FailClosed: true),
                new("Level2", "ADAttributeEditorLevel2",
                    "Edit the allowlisted attributes marked level 1 or level 2; the levels are cumulative, so this includes everything level 1 allows.",
                    FailClosed: true),
                new("Level3", "ADAttributeEditorLevel3",
                    "Edit every allowlisted attribute at any level - the widest directory write this module offers.",
                    FailClosed: true)
            ],
            ConfigFields = [
                new("DelineaSecretId", "AD Delinea Secret ID", "Secret Server ID for the AD credential used by attribute read/write operations"),
                new("DefaultSearchBase", "Allowed Search Bases", "Optional semicolon-separated OU DNs that limit which users can be edited (e.g. OU=Users,DC=ad,DC=contoso,DC=com;OU=Contractors,DC=ad,DC=contoso,DC=com)", Required: false,
                    FieldType: ConfigFieldType.SearchBase, ListSeparator: ';')
            ]
        },
        new()
        {
            Id = "AdminSettings",
            DisplayName = "Admin Settings",
            Description = "Configure which AD groups have access to each application section.",
            Route = "admin-settings",
            IconCss = "bi bi-gear-fill-nav-menu",
            Category = ModuleCategories.Administration,
            EnabledByDefault = true,
            IsSystemModule = true,
            Version = "1.3.6",
            MainPermission = new(
                "Access",
                "AdminSettings",
                "Nothing on its own - this page answers to the Security:AdminGroups setting in configuration, not to groups listed here.")
        },
        new()
        {
            Id = "AdminEventLog",
            DisplayName = "Event Log",
            Description = "View audit trail of all actions performed through this application.",
            Route = "admin-event-log",
            IconCss = "bi bi-gear-fill-nav-menu",
            Category = ModuleCategories.Administration,
            EnabledByDefault = true,
            IsSystemModule = false,
            Version = "1.5.17",
            MainPermission = new(
                "Access",
                "EventLog",
                "Read the audit trail of every action any operator has taken in any module, including targets, tickets and outcomes from modules the reader cannot otherwise open.",
                FailClosed: true),
            GranularPermissions = [
                new("Undo", "UndoAuditedActions",
                    "Reverse an audited action from the log, which writes the previous value back to the live target; the undo is itself audited.",
                    FailClosed: true)
            ],
            ConfigFields = [
                new("UsageTelemetryEnabled", "Record anonymous usage", "Records which modules are opened and which actions run, with no user, IP or target; off stops new rows and hides the Home page disclosure.", Required: false, DefaultValue: "true", FieldType: ConfigFieldType.Boolean)
            ]
        },
        new()
        {
            Id = "AdminBulkJobs",
            DisplayName = "Bulk Jobs",
            Description = "View, cancel and remove background bulk jobs across every module.",
            Route = "admin-bulk-jobs",
            IconCss = "bi bi-list-nested-nav-menu",
            Category = ModuleCategories.Administration,
            EnabledByDefault = true,
            IsSystemModule = false,
            Version = "1.2.6",
            // FailClosed: this page aggregates EVERY module's jobs - submitters, tickets, targets
            // and per-row outcomes across section-access boundaries. That aggregation is exactly
            // what those boundaries exist to prevent leaking, so a failure to evaluate the policy
            // must deny. Same reasoning as AdminEventLog.
            MainPermission = new(
                "Access",
                "AdminBulkJobs",
                "Open the module and read, cancel or remove background bulk jobs from every module, including their submitters, tickets, targets and per-row outcomes.",
                FailClosed: true)
        }
    ];

    private static void Validate(List<AdminModuleDescriptor> modules)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var policyAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byId = new Dictionary<string, AdminModuleDescriptor>(StringComparer.OrdinalIgnoreCase);

        foreach (var m in modules)
        {
            if (!ids.Add(m.Id))
                throw new InvalidOperationException($"Duplicate module ID: '{m.Id}'");
            if (!routes.Add(m.Route))
                throw new InvalidOperationException($"Duplicate module route: '{m.Route}'");

            if (!policyAliases.Add(m.MainPermission.PolicyAlias) && !m.IsSystemModule)
                throw new InvalidOperationException($"Duplicate policy alias: '{m.MainPermission.PolicyAlias}' in module '{m.Id}'");

            foreach (var gp in m.GranularPermissions)
            {
                if (!policyAliases.Add(gp.PolicyAlias))
                    throw new InvalidOperationException($"Duplicate policy alias: '{gp.PolicyAlias}' in module '{m.Id}'");
            }

            byId[m.Id] = m;
        }

        // Validate dependency references
        foreach (var m in modules)
        {
            if (m.DependsOn == null) continue;

            if (string.Equals(m.DependsOn, m.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Module '{m.Id}' has a self-dependency.");

            if (!byId.ContainsKey(m.DependsOn))
                throw new InvalidOperationException($"Module '{m.Id}' depends on unknown module '{m.DependsOn}'.");

            // Detect cycles: walk the DependsOn chain
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { m.Id };
            var current = m.DependsOn;
            while (current != null)
            {
                if (!visited.Add(current))
                    throw new InvalidOperationException($"Dependency cycle detected involving module '{m.Id}'.");
                current = byId.TryGetValue(current, out var parent) ? parent.DependsOn : null;
            }
        }
    }
}
