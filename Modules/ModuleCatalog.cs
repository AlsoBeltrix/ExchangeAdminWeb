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

    private static readonly Lazy<List<AdminModuleDescriptor>> Declared = new(RegisterAll);

    /// <summary>
    /// The default a module declares for one of its settings: what the setting reads as while it is unset, for the editor
    /// and for the code that reads it alike. Throws for a module or a setting the catalog does not declare.
    /// </summary>
    public static string DefaultValue(string moduleId, string key) =>
        Declared.Value.Single(m => m.Id == moduleId).ConfigFields.Single(f => f.Key == key).DefaultValue;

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
            // 1.0.3: the connection save reports to the status frame, including the pooled
            // runspace drain (docs/ProgressCoverage-Plan.md S2).
            // 1.0.5: that drain runs off the circuit, so the page stays live while the pooled
            // connections are disconnected (aud-a67).
            // 1.0.6: both saves write the toggle and the connection fields as they stood at the click, read above
            // their yield (kd-72).
            // 1.0.7: help sweep - its settings' and permissions' help cut to one sentence each (help is behaviour: Constitution, Code Change Discipline).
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
            Description = "Grant or revoke Full Access and Send As permissions on Exchange Online mailboxes.",
            Route = "mailbox-permissions",
            IconCss = "bi bi-person-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = true,
            IsSystemModule = false,
            // 1.2.2: SubmitSingle's activity opens above the ticket validation and the
            // protected-target check instead of below them (docs/ProgressCoverage-Plan.md S3).
            // 1.2.3: the bulk result CSV export reports the file it builds and pushes, and
            // snapshots it, instead of running with the frame idle (same plan, S5).
            // 1.2.4: ExecuteOnPrem completes its progress activity from a local rather than from
            // the dismissible result field (review finding prog-7).
            // 1.3.0: a PARTIAL cloud change now notifies the affected user and the mailbox
            // owner of the rights that actually applied; the gate was overall success (aud-a23).
            // 1.4.0: every applied row of a BULK run notifies the trustee and the mailbox
            // owner; before, only the operator's administrators were told (aud-a24).
            // 1.5.0: aud-a70 - every row of a change in a guard of its own, a row not written said; refusals before the
            // write recorded; a right whose session failed once sent filed Undetermined and its administrators told so.
            // 1.6.0: a grant or revoke requires a ticket of its own, before ServiceNow, which passes
            // one while it is dormant; a refusal at the ticket or at the access re-check is audited before
            // the target is bound (kd-18, kd-40). Landed under the same version, unnoted at the time: a CSV run whose
            // administrator notification cannot be sent stands and says so in its own words (kd-38); kd-44's
            // could-not-be-confirmed notice to the user and owner (reversed in 1.6.2).
            // 1.6.1: a CSV run whose progress panel cannot be completed stands, the failure logged; the completion
            // threw out of the handler after every row was written (kd-39, the aud-a70 (9) guard on the bulk path).
            // 1.6.2: kd-44 reversed by owner ruling 2026-10-27 ("remove to affected target, keep to admin") - a change whose
            // outcome could not be confirmed tells the administrators alone again; kd-44's notice to the user and the mailbox
            // owner, single change and bulk row alike, is gone.
            // 1.6.3: an on-premises change passes the operator's cancel to its credential fetch, so a cancel during it stops
            // the change before it is sent - nothing written, filed Cancelled (kd-59).
            // 1.6.4: aud-a70 (6), owner ruling 2026-10-26 ("yes"): every grant is refused while the protected-principal
            // directory-read credential cannot be had - a grant to a person Exchange Online names as well as one to a group,
            // single change, on-premises re-check and bulk row alike - refused as incomplete naming the setting, nothing
            // written. A removal is not checked and goes ahead as before.
            // 1.6.5: the single Exchange Online change takes the operator's cancel (kd-81): a cancel made before the change
            // starts, or while it waits for a free Exchange Online connection, stops it before anything is sent - nothing
            // written, filed Cancelled, no one notified - where the change was made once a connection freed and filed and
            // notified as made. The location read before it takes the cancel at its on-premises credential fetch. A change
            // already sent runs to its end; the CSV run is unchanged.
            // 1.6.6: the location read's Exchange Online half takes the operator's cancel too (kd-58, CancellationDepth A2,
            // through the shared read): a cancel while it waits for a free Exchange Online connection, or before its read is
            // sent, ends the change at once - "Cancelled by the operator before the change was sent. Nothing was written." -
            // where it waited for a connection and read first. The leave prompt states what a cancel does and does not stop.
            // 1.6.7: and the location read's on-premises half (kd-58, CancellationDepth A3, through the shared read): a cancel
            // while it waits for the on-premises server, as its session opens, between connect attempts or between its two
            // reads ends the change there, nothing written. The on-premises change itself is unchanged until its own slice.
            // 1.6.8: the on-premises change takes the operator's cancel at every step before its first command (kd-58,
            // CancellationDepth A6): a cancel while it waits for the on-premises server, as its session opens, between connect
            // attempts or after the connect ends it there - "Cancelled by the operator before the change was sent. Nothing was
            // written.", filed Cancelled, no one notified - where it waited its turn, connected and was sent. And the single
            // Exchange Online change's own wait for a free connection takes it: a cancel there ends the change at once, nothing
            // read or sent. A command already sent runs to its end. The leave prompt says so for the on-premises change too.
            // 1.6.9: a synced target mailbox is checked as the one account holding the on-premises SID Graph reports for it
            // (docs/ProtectedPrincipalIdentifiers-Plan.md S3), read at a global catalog - a mailbox in another domain resolves,
            // and the mailbox-GUID refusals no longer appear; until the Graph Directory Read Credential is set it is refused.
            // 1.6.10: a grant to a group the operator is in is still refused, but the refusal (and its audit row) names the
            // group and how they are in it - directly, through nested groups, or through their primary group (sweep-c item 18).
            Version = "1.8.0",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "MailboxPermissions",
                "Open the module, look up a mailbox, and grant or revoke Full Access and Send As on Exchange Online mailboxes, including the on-premises half of Send As on a synced mailbox.",
                FailClosed: true),
            GranularPermissions = [
                new("OnPrem", "MailboxPermissionsOnPrem",
                    "Also grant or revoke those permissions when the mailbox lives on the on-premises Exchange servers; without it, on-premises targets are refused and the operator is told to escalate.",
                    FailClosed: true)
            ],
            ConfigFields = [
                new("DelineaSecretId", "On-Prem Exchange Delinea Secret ID", "Secret Server ID of the on-prem Exchange credential, used for on-premises mailboxes and for the on-premises half of Send As on a synced cloud mailbox", Required: false),
                new("PreventSelfGrant", "Prevent Self-Grant", "Block users from granting permissions to themselves - applies to all permission operations", Required: false, DefaultValue: "true", FieldType: ConfigFieldType.Boolean)
            ]
        },
        new()
        {
            Id = "CalendarPermissions",
            DisplayName = "Calendar",
            Description = "Set or remove calendar sharing permissions on Exchange Online mailboxes.",
            Route = "calendar-permissions",
            IconCss = "bi bi-calendar-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = true,
            IsSystemModule = false,
            // 1.2.2: SubmitSingle's activity opens above the ticket validation and the
            // protected-target check instead of below them (docs/ProgressCoverage-Plan.md S3).
            // 1.2.3: the bulk result CSV export reports the file it builds and pushes, and
            // snapshots it, instead of running with the frame idle (same plan, S5).
            // 1.2.4: ExecuteOnPrem completes its progress activity from a local rather than from
            // the dismissible result field (review finding prog-7).
            // 1.3.0: every applied row of a BULK run notifies the trustee and the calendar
            // owner; before, only the operator's administrators were told (aud-a24).
            // 1.3.1: a bulk calendar notice names the ACCESS, not the operator word for the
            // row - a removal said "Permission: Remove" (review of aud-a24).
            // 1.4.0: aud-a70 - as Mailbox Permissions 1.5.0, and an on-premises write Exchange refused is a failed result,
            // no longer "could not be confirmed".
            // Landed under 1.4.0, unnoted at the time: a grant or revoke requires a ticket of its own and a refusal at the
            // ticket or the access re-check is audited before the target is bound (kd-18, kd-40, as Mailbox 1.6.0); the
            // kd-38 notification guard; a cloud Set whose session drops mid-command is filed Undetermined, not Failed, the
            // Add fallback's preflight error no longer masking the unknown outcome (kd-43); kd-44's notice (reversed in 1.4.2).
            // 1.4.1: as Mailbox Permissions 1.6.1 - a CSV run whose progress panel cannot be completed stands (kd-39).
            // 1.4.2: as Mailbox Permissions 1.6.2 - kd-44 reversed by owner ruling 2026-10-27: a change whose outcome could not
            // be confirmed tells the administrators alone; the user and the calendar owner are no longer sent kd-44's notice.
            // 1.4.3: as Mailbox Permissions 1.6.3 - an on-premises change passes the operator's cancel to its credential fetch,
            // so a cancel during it stops the change before it is sent: nothing written, filed Cancelled (kd-59).
            // 1.4.4: as Mailbox Permissions 1.6.4 - aud-a70 (6), owner ruling 2026-10-26 ("yes"): every calendar grant is
            // refused while the protected-principal directory-read credential cannot be had, to a person Exchange Online names
            // as well as to a group, single change, on-premises re-check and bulk row alike - refused as incomplete naming the
            // setting, nothing written. A removal is not checked and goes ahead as before.
            // 1.4.5: as Mailbox Permissions 1.6.5 - the single Exchange Online change takes the operator's cancel (kd-81): a
            // cancel made before the change starts, or while it waits for a free Exchange Online connection, stops it before
            // anything is sent - nothing written, filed Cancelled, no one notified - where the calendar permission was set or
            // removed once a connection freed and filed and notified as made. The location read before it takes the cancel at
            // its on-premises credential fetch. A change already sent runs to its end, the Set's fallback Add included; the CSV
            // run is unchanged.
            // 1.4.6: as Mailbox Permissions 1.6.6 - the location read's Exchange Online half takes the operator's cancel too
            // (kd-58, CancellationDepth A2): a cancel while it waits for a connection, or before its read is sent, ends the
            // change at once, nothing written. The leave prompt states what a cancel does and does not stop.
            // 1.4.7: as Mailbox Permissions 1.6.7 - and the location read's on-premises half (kd-58, CancellationDepth A3): a
            // cancel while it waits for the on-premises server, as its session opens, between connect attempts or between its
            // reads ends the change there, nothing written. The on-premises change itself is unchanged until its own slice.
            // 1.4.8: as Mailbox Permissions 1.6.8 (kd-58, CancellationDepth A7) - the on-premises change takes the operator's
            // cancel at every step before its command: a cancel while it waits for the on-premises server, as its session opens,
            // between connect attempts or after the connect ends it there, nothing written, filed Cancelled, no one notified. And
            // the single Exchange Online change's own wait for a free connection takes it: a cancel there ends the change at
            // once, nothing read or sent - the removal's only until it claims its send, so a removal the pool runs again after
            // Exchange's pre-flight answer still runs. A command already sent runs to its end.
            // 1.4.9: as Mailbox Permissions 1.6.9 - the target mailbox is bound by its on-premises SID (ppi S3).
            // 1.4.10: as Mailbox Permissions 1.6.10 - a self-grant refusal for a group names the group and the path (sweep-c item 18).
            // 1.4.12: on-premises grants and removals send one command per Invoke-Command (the endpoint is no-language): the
            // folder read from the mailbox, then Set, then Add only on "no entry"; a language-mode refusal is not a dead
            // session (sweep-f item 23).
            // 1.4.13: the cloud Set falls back to Add on the no-entry error class (type, identifier, wordings), and any other refusal is said as the Set's or the Add's (sweep-f item 25).
            Version = "1.4.16",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "CalendarPermissions",
                "Open the module and set or remove calendar sharing permissions on Exchange Online mailboxes.",
                FailClosed: true),
            GranularPermissions = [
                new("OnPrem", "CalendarPermissionsOnPrem",
                    "Also set or remove calendar permissions when the mailbox lives on the on-premises Exchange servers; without it, on-premises targets are refused and the operator is told to escalate.",
                    FailClosed: true)
            ],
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
            // 1.8.1: the open migration report is cleared on every batch-user reload
            // 1.8.2: that close now happens after the reload lands, not before it, so a report
            // opened mid-reload cannot survive it (msr-1, docs/MigrationStaleReport-Plan.md).
            // 1.8.3: a failed search no longer leaves loadingBatchUsers set for the life of the
            // circuit (docs/MigrationButtonGating-Plan.md, prerequisite to the button gate).
            // 1.9.0: every control on the page is gated on one in-flight predicate, so a click is
            // never accepted unless it will definitively execute (docs/MigrationButtonGating-Plan.md).
            // 1.9.1: the search box and the staged-ticket box carry that predicate too, so Enter can
            // no longer reach a search or a destructive confirmation that the button beside it is
            // refusing (docs/ClickGatingAudit-Plan.md; a disabled input fires no keydown).
            // 1.10.0: the open batch is addressable as /migration?batch=<name>, so browser Back, a
            // refresh and a circuit reconnect restore it instead of collapsing the page
            // (docs/MigrationInterfaceRedesign-Plan.md S1).
            // 1.10.1: making the URL an entry point let two batch-user loads overlap, so the one
            // that lost the race could publish one batch opened over another batch's mailboxes.
            // A generation counter discards it (mir-1, openreview of S1).
            // 1.11.0: two panes. Batches left, the open batch's mailboxes right, each with its own
            // scroll region and the batch list paged 40 at a time, so opening a batch no longer
            // injects a second table into the first and no view renders the whole catalogue
            // (docs/MigrationInterfaceRedesign-Plan.md S2).
            // 1.12.0: one concept, selection. The open batch is derived from what is ticked rather
            // than held beside it, batch operations moved to a toolbar at the top of the batch pane
            // (Complete and Stop among them, back from the per-row buttons S2 removed), and a
            // multi-batch selection gets its own paged pane
            // (docs/MigrationInterfaceRedesign-Plan.md S3).
            // 1.13.0: the outcome preview. Before the ticket is typed, every ticked batch says
            // whether the staged action will run on it or skip it and why, Confirm carries the
            // eligible count, and the picked action is highlighted
            // (docs/MigrationInterfaceRedesign-Plan.md S4, R12).
            // 1.14.0: the mailbox table gets the filter, sort and paging it never had, both over
            // the whole set rather than the rendered page, so a 2000-mailbox batch no longer
            // renders 2000 rows over the circuit
            // (docs/MigrationInterfaceRedesign-Plan.md S5 step 1, R20, R21).
            //
            // 1.14.0 SHIPPED IN 2a0dd6a WITHOUT THIS LINE. The bump was made and then clobbered
            // before it was staged: two sessions share this working tree, and the other one
            // rewrote this file from its own copy between the edit and the commit. That commit's
            // message claims the bump it does not contain. Recorded rather than rewritten -
            // history rewrites need explicit authority, and the version is correct again below.
            //
            // 1.15.0: mailbox checkboxes, a mailbox action bar that reaches its own planner
            // exactly as the batch bar reaches its own, and ticked mailboxes pinned above an
            // OTHER MAILBOXES divider with their own pager, so a selection is never hidden by the
            // filter (S5 step 2b, R5a, R5b, R7, R10, R11, R12).
            // 1.16.0: the per-mailbox report is a dialog that KEEPS what it fetched. Dismissing it
            // and discarding it are now different operations, so closing no longer guarantees
            // another twenty-minute Get-MigrationUserStatistics, and the text has an Export button
            // (docs/MigrationInterfaceRedesign-Plan.md S6, R24, R24a, R24c, R24e).
            // 1.17.0: batch names can be filtered, which is a different control from the person
            // search that jumps to a mailbox in any batch; all three empty states say which one
            // applies; and the CSV button names the scope it exports
            // (docs/MigrationInterfaceRedesign-Plan.md S6, R26, R28, R29).
            // 1.18.0: a bulk action reports counts in the banner and the reason on the row that
            // refused. It used to join every refusal and every skip into one alert, which over
            // fifty batches is an error log in a banner (owner, 2026-09-28)
            // (docs/MigrationInterfaceRedesign-Plan.md S6, R25).
            // 1.18.1: "complete now" and "complete at T" stop being the same value. CompleteAfter
            // is read as the timestamp it is instead of a boolean, and scheduling refuses a past
            // time rather than cutting mailboxes over immediately
            // (docs/MigrationInterfaceRedesign-Plan.md S8).
            // 1.19.0: tick mailboxes and Export reports fetches each one in the background, then
            // Download reports zips what is held - one text file per report, with a manifest
            // naming any that expired rather than dropping them silently
            // (docs/MigrationInterfaceRedesign-Plan.md S7, R31).
            // 1.20.0: scheduled completion is reachable. S8 built the service method and stopped
            // there, so until now queue item 12 existed only in C# - which is exactly the
            // "buried" R13 forbids, and it survived every slice being marked done. The batch
            // action bar also became a single Actions menu: six labelled buttons could not fit on
            // one line, and the fifth already wrapped (owner, 2026-09-29, on a screenshot -
            // one line, uniform controls, and colour reserved for Delete)
            // (docs/MigrationInterfaceRedesign-Plan.md R13, queue items 12 and 14).
            // 1.20.1: a batch whose every mailbox was ticked rendered as empty. The pinned rows
            // (R5a) sit inside the table, and the empty state short-circuiting that table counted
            // only the UNPINNED rows - so select-all, or any one-mailbox batch, blanked the pane
            // and announced "No mailbox in this batch matches" with no filter set. It hid exactly
            // the rows the operator had selected, which is the R11 failure pinning exists to
            // prevent. Found on dev; a test had pinned the faulty condition and read as coverage.
            // 1.20.2: the batch-name filter hid ticked batches from the selection pane. R5
            // forbids pinning selected batches into the left list BECAUSE the right pane shows
            // them, so that pane is the only surface a ticked batch appears on - and it read the
            // filtered list. Four ticked, type in the filter, and the header still said "4
            // batches selected" over however many survived, with the rest still armed. Same
            // shape as 1.20.1, found by sweeping for it; the mailbox side had been written
            // correctly and the batch side had no equivalent test.
            // 1.20.3: R12 says both action bars are identical, and converting only the batch
            // bar to a menu broke that rule in the act of satisfying the owner. The mailbox bar
            // still had EIGHT controls in five colours and the same flex-wrap - the layout just
            // rejected on the other pane. Both are now one Actions (n) menu with one red item.
            // Nothing had ever checked the "identical" clause, which is how they came apart.
            // 1.20.4: the batch list had no Total column. R16 named Batch/Synced/Failed/Status
            // and the table was built to that list exactly - while the sort dropdown offered
            // "Total" and ordered by it, so the list could be sorted by a column that was not on
            // screen, and Synced and Failed were fractions with no denominator. Added to both
            // batch views; R16 amended. Owner caught it on a dev screenshot.
            // 1.20.5: migration direction shows on every batch row as an inline SVG inside the
            // name cell (owner, 2026-09-29: icons in the list, and do not clog the columns). No
            // seventh column, so the batch name keeps its width and R15 holds. Labelled with a
            // title and an aria-label, because an icon is where R17 is easiest to break.
            // 1.20.6: read-only operators saw every batch row one column left of its
            // heading. The header drew an unconditional spacer for the tick-box column while
            // the row only drew a tick box when canManage, so without MigrationManage the name
            // sat under the blank and Failed under a heading that was not rendered.
            // Pre-existing; invisible to everyone who built it, because they all had the
            // permission.
            // 1.20.7: the batch list gave its width to the wrong columns. Three fixed count
            // columns held single digits while a thirty-character address was cut to 115px.
            // Synced and Total are now one cell as the fraction they always were, the direction
            // icon has its own narrow track instead of being a passenger in the name cell, and
            // the name takes what is left (owner, 2026-09-29: "batch names are cutoff ... not
            // enough space where it is actually useful").
            // 1.20.8: the selection pane header lost a cell in 1.20.7. Moving the direction
            // icon into its own track added a cell to the ROWS of that pane and not to its header,
            // so every heading there sat one column left of its data - the same defect 1.20.6
            // fixed in the list beside it, reintroduced by the change that fixed it. The
            // alignment test now counts header cells against declared grid tracks for BOTH
            // batch grids instead of one.
            // 1.20.9: the HEADERS were setting the column widths. "SYNCED/TOTAL" is twelve
            // characters over data that reads "0/0" - nine wasted character widths taken from
            // the batch name. Short labels with the full name on hover, and the count tracks
            // shrink to fit the numbers rather than the headings (owner, 2026-09-29).
            // 1.21.0: both batch lists are HTML tables instead of CSS grids. The grid needed
            // a width for every column and the header had to supply a cell per track by hand -
            // which produced two header-shift defects and four wrong width guesses in a day.
            // A table sizes each column to its own widest cell across all rows, so there is no
            // width to get wrong and a header cannot misalign against its body. The mailbox
            // table beside it always worked this way and had none of those faults.
            // 1.21.1: the table refactor left the abbreviated Sync/Fail headers without their
            // dotted-underline hover affordance - the rule still named the deleted
            // mig-batch-head class. Found by the codex review, not by the gates: a dead CSS
            // selector compiles and breaks nothing visible except the thing it was doing.
            // 1.22.0: four defects the owner found on dev in one sitting.
            // - Get-MigrationUser -BatchId returned nothing for batches that had users, so the
            //   pane said "This batch contains no mailboxes" for a batch whose own record said
            //   it held one. Piped from Get-MigrationBatch instead, which is the form that
            //   works. THIS WAS THE REAL BUG behind the empty mailbox pane.
            // - That empty state now distinguishes an empty batch from the batch record and the
            //   user list DISAGREEING, instead of reporting the second as the first.
            // - Total and Synced are separate columns again with real headers. They were merged
            //   into "0/1" to save width under the old hardcoded grid; the owner then had to
            //   ask what 0/1 meant. A table column costs only its content, so the hack bought
            //   nothing once the grid was gone.
            // - The batch Actions menu now renders in the right pane too. R3 puts batch
            //   operations in the batch pane and R6 puts actions at the top of the thing they
            //   act on; with several batches ticked those are different panes, and the pane
            //   that LISTS the selection could not act on it.
            // Also: SyncedCount no longer falls back to SyncedItemCount - items and mailboxes
            // are different units and the fallback rendered an item count over a mailbox total.
            // 1.22.1: restore explicit BatchId mailbox loading, retrieve the complete set,
            // and report query failures instead of showing an empty batch. The 1.22.0 query
            // diagnosis above was disproven by same-credential live comparisons.
            // 1.22.2: distinguish never-started pending batches from genuinely empty batches.
            // 1.22.3: every row in the three lists that reorder carries an @key. Blazor diffs a
            // sibling list by position, so pinning a ticked mailbox above the OTHER MAILBOXES
            // divider handed its checkbox element to whichever row moved into that position, and
            // that row then drew as ticked when it was not. The Actions count and the ticked
            // pager were both right; only the boxes lied (owner, dev v1.22.1, 2026-09-30).
            // 1.22.4: the report dialog scrolls. The <pre> declared overflow/flex/min-height and
            // the report still ran off the bottom of the screen, because the <pre> is not a flex
            // child of .mig-modal - the Bootstrap .card-body between them is, and that is a
            // BLOCK, so those properties were inert (docs/AppLayoutAndScrolling-Plan.md, queue
            // item 21). The two-pane split also stops doing arithmetic on the chrome above it:
            // calc(100vh - 21rem) was a guess that was too small, so its pagers fell off the
            // bottom of the window (queue item 22).
            // 1.22.5: batch tick boxes stop dropping ticks (queue item 23, prod blocker). A
            // checkbox is toggled by the BROWSER before the server hears about it, so the
            // `if (IsBusy) return;` in ToggleBatchSelected discarded the tick while leaving it
            // drawn - the box read ticked, the right pane did not list the batch and the action
            // bar counted one fewer. The window opened in S3, when ticking down to one batch
            // started fetching that batch's mailboxes and so held IsBusy for a round trip.
            // 1.22.8: the report zip and the single-report export snapshot what they are
            // exporting. The progress yield added in 1.22.7 is a suspension point between the
            // guard and the work, and the report pane's Close button and the two mailbox tick
            // boxes are deliberately ungated, so a click landing in that window could null the
            // report under the encode (review finding prog-9).
            // 1.23.0: Remove completed (N) above the mailbox list. The capability already
            // existed and was buried: it needed every row ticked, an Actions menu, and a red
            // item called "Remove from batch" that reads as though it removes all of them. The
            // new control needs no selection - with nothing ticked it acts on every completed
            // mailbox the filter leaves in view, and ticking NARROWS it to the ticked ones
            // (owner ruling 2026-10-09). Its scope is SNAPSHOT when the action is staged and
            // re-planned from that snapshot at Confirm, so a filter typed while the ticket field
            // is open can never widen what it removes - the count in the label is a bound, which
            // is what makes this different from the standalone sweep the owner removed on
            // 2026-08-10 (docs/MigrationRemoveCompleted-Plan.md).
            // 1.25.0: a write whose action throws is audited - Failed when nothing was sent, Undetermined
            // when it may have been (kd-33); nine more catches give a failed sign-in in the error's own words
            // (kd-34); a search that opens another batch withdraws a row action staged on the last one (kd-35);
            // a denied bulk run's audit row carries its count and only its first fifty names (kd-36).
            // 1.26.0: both create refusals judge the ticket by the shared TicketPresence rule, so one
            // with nothing visible in it is refused as a blank one is (kd-45).
            // 1.26.1: both eligibility checks and both creates act on and record the address or file, direction,
            // ticket, batch name and auto choices submitted - read above their first await - and a second click
            // while the page is busy is ignored (kd-72).
            // 1.27.0: the excluded-group check finds the user by the typed address as UPN, mail or proxy address (one catalog
            // read), excludes a member of any group a name shared by several domains names, says so, and runs in a warm session
            // (sweep-c item 14).
            // 1.27.1: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal. Sweep-e item 41: the ticket is checked behind the button too (presence, then ServiceNow where enabled), and a refusal recorded.
            // 1.27.2: Approve's refusal for a batch of its own that holds errors (SyncedWithErrors, CompletedWithErrors) says so and what to do first; the rule (exactly Synced) is unchanged (sweep-f item 24).
            // 1.27.3: a reported time of Kind Local (what the remoting deserializer makes of a time with an offset) is shown as the instant it names; only one that names no zone reads "(time zone not reported)" (sweep-f item 26).
            // 1.27.4: help sweep - its settings' and permissions' help cut to one sentence each, and four two-sentence button tips
            // to one (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.27.11",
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
            // 1.1.2: a report is for the mailbox submitted - read once before the first await, the box bound on
            // input so Enter submits what it shows - and a second submit during a run is ignored (kd-72).
            Version = "1.1.2",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "DelegationReport",
                "Open the module and read who holds Full Access, Send As and calendar rights on any mailbox; read-only, nothing is changed.")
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
            // 1.5.0: searching message traces becomes its own Search grant, so opening the module
            // and analysing headers no longer carries the right to read other people's mail
            // (docs/MessageTracePermissionSplit-Plan.md, 2026-09-22). Declared only, for now:
            // nothing consults the new alias until the enforcement slice ships, and the owner
            // grants a group against it in between.
            // 1.5.1: both Access-tab descriptions said the split was live while nothing enforced
            // it, so the page told an administrator that the parent grant excluded trace search
            // when it did not (review finding mtps-1, 2026-09-22). They now state the unenforced
            // state; the enforcement slice replaces them with the final wording in the same
            // commit that makes the gates consult the alias.
            // 1.5.2: the Access tab headed both grants with the raw alias, so the distinction read
            // as "MessageTrace" versus "MessageTraceSearch" when what is being granted is header
            // analysis versus trace (owner ruling 2026-09-22). They now head as Header Analysis
            // and Trace Search, with the alias still beside each - it is the storage key and the
            // name in the denial log.
            // 1.5.5: the Downloadable Reports sub-page completes its activity below the browser
            // transfer instead of on the line after the disk read, so the frame no longer reads
            // finished while the whole export is still being pushed over the circuit.
            // 1.5.6: the first-paint operator-address lookup and the trace CSV export report
            // instead of running with the frame idle (docs/ProgressCoverage-Plan.md S5).
            // 1.5.7: the CSV export snapshots the result set and the date range. The progress
            // yield added in 1.5.6 let a trace started across it null the response under the
            // export loop, which threw (review finding prog-9).
            // 1.7.0: the Received list has a ceiling (it bypassed every cap in the model),
            // and a truncated routing path or header list now SAYS so - the earliest hop shown
            // is not necessarily the origin (lower-priority Wave 4 header bounds).
            // 1.8.0: a detail export's download requires a ticket by the shared TicketPresence rule,
            // so one with nothing visible in it no longer passes (kd-45).
            // 1.8.1: a live detail download the operator cancels is filed Cancelled, not Failed, in the
            // app's one phrase for a cancel, "Cancelled by the operator" (kd-57).
            // 1.8.2: the search and the delivery detail pass the operator's cancel to the on-premises credential
            // fetch, so a cancel during it stops the on-premises read; filed Cancelled (kd-59).
            // 1.8.3: a live detail download stops at the operator's cancel before the next message and pushes no CSV,
            // filed Cancelled; a cancellation that is not theirs - a browser call that timed out - is a failed download (kd-70).
            // 1.8.4: a trace audits the addresses and ticket it searched with, and header analysis, a delivery detail and
            // a live download the ticket at their click - each read before its await - and a second trace, analysis or
            // download during one is ignored (kd-72).
            // 1.8.5: a search wider than one cloud window looks at the operator's cancel between windows, so a cancel ends it
            // before the next window instead of after the last, filed Cancelled (kd-73).
            // 1.8.6: on the Downloadable Reports sub-page a second Download click during a download is ignored, so a
            // double click no longer reads, pushes and audits the export twice (kd-74).
            // 1.8.7: a search, a delivery detail and a detail download take the operator's cancel while they wait for a free
            // Exchange Online connection or for the on-premises server, as the on-premises session opens, at its connect and
            // between its reads (kd-58, CancellationDepth A10) - "Cancelled by the operator", filed Cancelled - where each
            // waited its turn and ran first. A read already sent finishes. The leave prompt says so.
            // 1.8.8: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal.
            // 1.8.9: help sweep - its settings' and permissions' help cut to one sentence each (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.8.16",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "MessageTrace",
                "Open the module, analyse message headers AND search message traces - NOT YET SPLIT: until Search below is enforced this also grants trace search, so do not grant it to anyone limited to header analysis.",
                FailClosed: true,
                DisplayName: "Header Analysis"),
            GranularPermissions = [
                new("Search", "MessageTraceSearch",
                    "Will grant message trace search (any user's senders, recipients, subjects, delivery status and IP addresses, and their exports) - NOT YET ENFORCED: today it gives and withholds nothing, so grant it now to the groups that should keep trace search.",
                    FailClosed: true,
                    DisplayName: "Trace Search")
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
            // 1.2.0: kd-37 - an operator cancel during the lookup stops it.
            // 1.2.1: kd-57 - that cancel is shown and filed as one: "Cancelled by the operator", result
            // Cancelled; it was a failed lookup in the framework's words, "The operation was canceled.".
            // 1.3.0: the type row names what the recipient is from Exchange's own answers on the side that holds it - an
            // on-premises mailbox reads "Mailbox", from on-premises Exchange's Get-Recipient - with Exchange's raw words in
            // small print beneath; Exchange Online's mailbox is read once, and on-premises is asked only about a mail user
            // not reported as cloud-only (docs/RecipientLookupAccuracy-Plan.md S1).
            // 1.3.1: "Unknown" is retired - a recipient with no mailbox (a list, contact, group, mail user) reads "Not
            // applicable", saying why, and one the two sides do not settle "Could not be determined"; every mailbox row says
            // "Not applicable", "Not read ..." or "Could not be read" where it stated an absence it never read, and Total Size
            // is a sum only when both sizes were read (S2).
            // 1.3.2: Primary Email is the recipient's primary address, with what was typed beside it when it was anything else,
            // and every later read asks about that address, not the typed text (S3).
            // 1.3.3: Created says "(Exchange Online's copy)" for a recipient Exchange reports as synced from on-premises: the
            // date is that of Exchange Online's copy, not of the account (S4). The description's quotas stay; E1 shows them.
            // 1.4.0: directory facts from the recipient row already read - synced from on-premises or not, the Entra object ID,
            // alias, hidden from the address book, where a mail user's, contact's or guest's mail goes, last changed (E2).
            // 1.5.0: a cloud mailbox's quotas beside its size - warning, prohibit send, prohibit send and receive, the share of
            // the send quota used - and its archive's beside the archive size, from the mailbox row already read (E1): the
            // description's promise of quotas, true at last.
            // 1.6.0: a cloud mailbox's settings from the rows already read - archive status, whether forwarding keeps a copy,
            // send-on-behalf delegates, account disabled, and the last real user activity beside Last Logon (E3). Holds are not
            // read or shown.
            // 1.7.0: the lookup's audit row also keeps resolvedAddress, the primary address it found, so a search of the log by
            // that address finds lookups typed by alias or by another address; target stays what was typed (E8).
            // 1.8.0: a "Show all details" switch, off by default: every email address rather than the first 20, and every
            // property each read returned, holds left out (E7).
            // 1.8.1: the Exchange Online read takes the operator's cancel (kd-58, CancellationDepth A2): a cancel while it waits
            // for a free Exchange Online connection, or between its reads, ends the lookup there - "Cancelled by the operator"
            // - where it ran every read first; a read already sent finishes first. The leave prompt states what a cancel does
            // and does not stop.
            // 1.8.2: the on-premises reads take the operator's cancel too (kd-58, CancellationDepth A3): a cancel while a read
            // waits for the on-premises server (up to two minutes), as its session opens, between connect attempts or between
            // its reads ends the lookup there - "Cancelled by the operator" - where it waited and connected first; a read
            // already sent finishes first.
            // 1.8.3: a reported time of Kind Local (what the remoting deserializer makes of a time with an offset) is shown as the instant it names; only one that names no zone reads "(time zone not reported)" (sweep-f item 26).
            Version = "1.8.3",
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
            Description = "View or configure automatic reply (out of office) settings for Exchange Online mailboxes.",
            Route = "out-of-office",
            IconCss = "bi bi-clock-fill-nav-menu",
            Category = ModuleCategories.Exchange,
            EnabledByDefault = true,
            IsSystemModule = false,
            // 1.1.1: setting or clearing an auto-reply now reports to the status frame. The whole
            // chain - the protected-principal resolve, the authorization re-check, the read of the
            // current state, the live mailbox write and both notification emails - ran with the
            // bar reading Idle, on a page whose Check Status tab reported correctly.
            // 1.1.4: as Mailbox Permissions 1.6.9 - its protection check (ValidateTargetMailboxAsync) binds a synced mailbox
            // by its on-premises SID (ppi S3).
            // 1.1.5: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal. Sweep-e item 41: the ticket is checked behind the button too (presence, then ServiceNow where enabled), and a refusal recorded.
            // 1.1.6: Check Status - a reported time of Kind Local (what the remoting deserializer makes of a time with an offset) is shown as the instant it names; only one that names no zone reads "(time zone not reported)" (sweep-f item 26).
            Version = "1.1.10",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "OutOfOffice",
                "Open the module and read or change any mailbox's automatic reply state, schedule and reply text.",
                FailClosed: true)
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
            // 1.1.0: unblock now gates the TARGET through the protected-principal check. The module
            // previously re-checked only the operator, so a protected principal could be unblocked.
            // 1.4.0: CSV export of the blocked-sender list (docs/ModuleCsvExport-Plan.md).
            // 1.4.3: the unblock write reports to the status frame (the operator-reported gap,
            // docs/ProgressCoverage-Plan.md S2).
            // 1.5.0: the unblock is bounded (five minutes) and stops waiting when the operator leaves
            // the page; one that was sent but not confirmed says so and is audited Undetermined, and
            // one abandoned before it was sent says nothing was changed and is never sent (kd-6). A
            // failed unblock by an authorised servicer keeps the servicer note on its audit row (kd-10).
            // 1.5.1: an unblock the operator cancels before it was sent is filed Cancelled, not Failed,
            // and says so in the app's phrase for a cancel - nothing was changed (kd-57). One cancelled
            // after it was sent stays Undetermined.
            // 1.5.2: an unblock acts on and records the address, ticket and reason confirmed - read above its
            // yield - and a second click during one is ignored (kd-72).
            // 1.5.3: an unblock cancelled during the checks before it starts nothing, and a cancel made before the
            // Exchange Online call claims the send stops that call from sending - each filed Cancelled, nothing changed
            // (kd-76). A cancel after the send still leaves the outcome Undetermined.
            // 1.5.4: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal. Sweep-e item 41: the ticket is checked behind the button too (presence, then ServiceNow where enabled), and a refusal recorded.
            Version = "1.5.7",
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
            // 2.3.1: the member listing reads the group's member attribute and resolves each
            // member in its own domain - Get-ADGroupMember faulted wholesale on a cross-domain
            // nested member (ADWS GetADGroupMemberFault, found validating nesting on dev).
            // 2.4.0: both write paths protection-check the TARGET GROUP on a full snapshot,
            // with a servicer override (docs/ProtectedGroupWriteTarget-Plan.md).
            // 2.5.0: group search queries the forest global catalog instead of the credential's
            // home domain only, and results show which domain each group lives in.
            // 2.6.0: protected target groups answer at first query - a non-servicer is refused
            // at selection and never sees members; servicers see a Protected badge. The
            // write-path gates stay as the backstop.
            // 2.7.0: a target group named only by sam/name/mail is resolved through the forest
            // global catalog and re-read in its own domain (a foreign-domain group could not be
            // written to at all), and the membership pre-check/read-back asks the group's own
            // domain for its forward member link instead of the member's local back-link.
            // 2.8.0: add and remove write the group's member attribute directly - the
            // Add-/Remove-ADGroupMember form made the cmdlet resolve the MEMBER on the group's
            // DC, which cannot see a member from another forest domain.
            // 2.9.0: bulk remove - a checkbox per member, select-all, one confirmed batch that
            // runs each member through the same per-member handler as the single Remove
            // (per-row authorization, protection, read-back, audit), a per-row outcome table,
            // and one batch summary audit and email (docs/GroupBulkActions-Plan.md S2).
            // 2.10.0: bulk add via paste list - every line resolved against the forest in one
            // batched query per chunk (user or group), a resolution table, and "Add resolved"
            // running each line through the same per-member handler as the single Add
            // (docs/GroupBulkActions-Plan.md S3).
            // 2.10.1: the bulk-remove confirmation is compact - buttons on the heading line, names
            // inline (owner, 2026-09-04).
            // 2.11.0: every control on the page now consults one busy predicate
            // (docs/ClickGatingAudit-Plan.md Revision 1, tier 1 page 6). Selecting a group is part
            // of it for the first time - the protection check owned no in-flight flag at all - and
            // Load Members no longer reads the selection back after its await, which used to tear
            // the circuit down if the operator closed the panel or picked another group mid-load.
            // 2.12.0: a membership change now emails the group's managedBy manager a
            // summary - one message per operation, never one per member (aud-a25).
            // 2.13.0: a group search refused for want of the module's AD credential says why -
            // the secret ID unset, Delinea returning none for the ID that is set, or the module's
            // configuration unreadable - instead of always sending the operator to the ID (aud-a2y).
            // 2.14.0: the four membership writes refuse a blank ticket themselves, before
            // ServiceNow, which passes one while it is dormant (kd-18).
            // 2.15.0: presence is the shared TicketPresence rule, which also refuses a ticket made
            // only of control characters (kd-24).
            // 2.16.0: nor a ticket with nothing visible in it, or a zero-width or bidi character anywhere
            // - the shared TicketPresence rule (kd-48).
            // 2.16.1: the manager notice reaches the manager - objectClass is read as the string the AD
            // module returns, not as characters - and a group with no manager files no Failed row (kd-92).
            // 2.16.3: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal.
            Version = "2.16.12",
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
            // 1.8.0: a ticket made only of control characters is no ticket - the shared
            // TicketPresence rule (kd-24).
            // 1.9.0: nor a ticket with nothing visible in it, or a zero-width or bidi character anywhere
            // - the shared TicketPresence rule (kd-48).
            // 1.9.2: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal.
            Version = "1.9.9",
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
            // 1.3.0: the module works at its real size (docs/Comms10kBulkResolveScale-Plan.md).
            // Landing across that plan's four slices; the version is set once, on S1.
            // - S1: address resolution asks the directory ONE question per 500 addresses instead
            //   of one per CSV row. At 5,279 addresses the old loop issued 5,279 sequential
            //   queries and ADWS invalidated the enumeration context partway through, which is
            //   the error the owner hit. A query error now aborts the whole resolution rather
            //   than reading as "these 500 were not found" - the write removes everyone absent
            //   from the resolved list, so that reading unsubscribes real people.
            //   S2: Preview and Download CSV stop throwing on the real group. They called
            //   Get-ADGroupMember, which expands every member into a full object and is bound
            //   by the ADWS MaxGroupOrMemberEntries cap (default 5000) - below the size this
            //   module exists to manage. Now the raw `member` attribute, unioned with
            //   primary-group members (lst-2: the linked attribute omits them and
            //   Get-ADGroupMember included them, so the swap alone would silently shorten the
            //   list). Detail resolves in batches; a DN that does not resolve falls back to its
            //   CN and still produces a row, because an unresolved member is still a member.
            //   S3: the principal-protection check is gone - no member check and no write-target
            //   check (owner ruling 2026-09-30, .agents/decisions.md, carried by the
            //   Constitution as a named scoped exception). It cost a runspace and an AD-module
            //   import per member, which at ten thousand members was the module's dominant cost
            //   and blocked its intended use. The replace now resolves the configured group name
            //   to its distinguished name and objectGUID once and binds every operation to that,
            //   so a rename between operations cannot retarget the write.
            //   S4: the write is clear-then-fill with a read-back, because the directory refuses
            //   a single-operation swap at this size. It gives up atomicity - the list is empty
            //   and then partial for about eight seconds - so the module reports five distinct
            //   outcomes instead of a bool, derived only from what the read-back observes, and
            //   says plainly when the list is incomplete or when it could not be confirmed.
            //   Not serialised (owner ruling 2026-09-30): two concurrent replaces can
            //   interleave and leave the list holding neither file; each run's read-back
            //   reports that rather than claiming success. Transient audit faults retry per
            //   operation, never per run.
            // 1.3.2: ValidateEmails' activity opens above the try instead of below the optional
            // ticket check (docs/ProgressCoverage-Plan.md S3).
            // 1.3.3: the three silent reads report - the member preview, the full export, and
            // the CSV upload parse (docs/ProgressCoverage-Plan.md S5).
            // 1.4.15: refused submissions report the captured current actor in both channels (C2 P2).
            // 1.4.14: capture current submission authorization and re-check at each write dispatch (C2).
            // 1.4.7: repeated directory rows are indexed by address and distinct ObjectGUID (C10).
            // 1.4.6: the target and all group operations bind to the fixed ObjectGUID (C1).
            // 1.4.5: failed PowerShell commands are discarded before retry or read-back (C9).
            // 1.4.4: a duplicate row is reported when the address it duplicates did NOT resolve.
            // The "a duplicate is not an error" rule held only when the first one resolved.
            // 1.4.3: the errors CSV is reachable from EVERY state with rejections - a mixed file
            // before Validate, and a validation that failed, could both record and not report.
            // 1.4.2: a file with no usable rows still offers the errors CSV. It parses to nothing,
            // so there is no validate step and the download used to live inside the result.
            // 1.4.1: rows the upload parse rejects - blanks and non-addresses - reach the errors
            // CSV too. They never saw the resolver, so a report built only from it omitted them.
            // 1.4.0: every rejected address is reported with the reason it was rejected, and the
            // whole set is downloadable as a CSV. The banner previewed ten and then a literal
            // "...", so on a ten-thousand-row upload an operator who lost people could see ten
            // addresses and had no way to obtain the rest - the stakeholder's "requiring us to
            // manually identify the affected users". Owner ruling 2026-10-12: an address with no
            // exact match is not a match, so the fix is reporting, NOT widening the lookup keys.
            // 1.4.22: help sweep - the job-delete tip cut from two sentences to one (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.4.29",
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
            // v1.1.1: fixed the DACL eligibility read (Get-Acl AD:\ returned an empty .Access here,
            // excluding every group; now reads Get-ADGroup -Properties nTSecurityDescriptor).
            // v1.2.0: member listing (current members shown per group, per-user Remove) + the member
            // add box uses the shared AD user typeahead.
            IconCss = "bi bi-people-fill-nav-menu",
            Category = ModuleCategories.DirectoryAndGroups,
            EnabledByDefault = false,
            IsSystemModule = false,
            // 1.4.1: same member-attribute listing fix as GroupManagement 2.3.1 - the
            // Get-ADGroupMember read faulted on a cross-domain nested member.
            // 1.5.0: the shared executor protection-checks the TARGET GROUP after eligibility;
            // a protected group is not a self-service object (pgwt AC4).
            // 1.6.0: 1.5.0's target gate removed (owner ruling 2026-08-31, .agents/decisions.md):
            // owners always edit owned groups here; eligibility already means native AD write
            // rights, so the app-side refusal was inconvenience, not security.
            // 1.7.0: removing a cross-domain nested group works - the listed row's DN rides with
            // its GUID so the member resolves in its OWN domain (it was refused with "could not
            // be resolved right now"), the membership pre-check/read-back reads the group's
            // forward member link in the group's domain, and the write is routed there too.
            // 1.8.0: the write itself sets the group's member attribute - routing it was not
            // enough, because Remove-ADGroupMember resolved the MEMBER on that same DC and
            // failed with "Cannot find an object with identity ... under: 'DC=ad,...'".
            // 1.9.0: bulk remove - a checkbox per removable member, select-all, one confirmed
            // batch (a nested group carries its one-way warning inside the confirmation) that
            // runs each member through the same per-member handler as the single Remove
            // (per-row authorization, eligibility, protection, read-back, audit, affected-member
            // notification), a per-row outcome table, and one batch summary audit and email
            // (docs/GroupBulkActions-Plan.md S4).
            // 1.10.0: bulk add via paste list - every line resolved in one batched USER-only
            // home-domain query per chunk (a group line is reported, never added), a resolution
            // table, and "Add resolved" running each user through the same per-member handler as
            // the single Add (docs/GroupBulkActions-Plan.md S5).
            // 1.10.1: the bulk-remove confirmation is compact - buttons on the heading line, names
            // inline, one warning line for all group rows (a per-row warning scrolled the confirm
            // button off the screen; owner, 2026-09-04).
            // 1.11.0: click gating (tier 1 page 9 of 9). Two view-scoped busy predicates - the
            // browse view and the manage view have disjoint in-flight flags - gate every control
            // in the view that owns them; "Back to groups" stays clickable on purpose so a
            // post-write member reload cannot trap the operator, and the two "Manage members"
            // buttons are gated on the MANAGE predicate so a change still finishing on the group
            // just left cannot be walked back into. Two mid-flight reads fixed with entry
            // snapshots: the member load dereferenced the selected group in its catch after
            // "Back to groups" had nulled it (a throw inside a catch, which took the circuit
            // down), and the bulk-add paste was parsed after a yield from a box still accepting
            // keystrokes.
            // 1.12.0: an operation that finishes after the operator has opened another group no
            // longer puts its banner or outcome table into that group's view (kd-8).
            // 1.13.0: every refusal for want of the module's AD credential says why - the secret
            // ID unset, Delinea returning none for the ID that is set, or the module's
            // configuration unreadable - instead of always sending the operator to the ID (aud-a2y).
            // An error record the caller's or the groups' read leaves without throwing no longer
            // hides the first owned group, or the searched one, as if the caller could not manage it
            // (psl-10).
            // 1.14.0: Manage members refuses while the open group is still loading or changing,
            // and a member load publishes only while its group is still the one shown (kd-19).
            // 1.14.1: Back to groups retires a member load still running, so a load whose backend
            // never answers no longer leaves Manage members refused until the browser is
            // refreshed; a retired load returning late cannot free the view of a newer one (kd-51).
            // 1.14.2: after a single add or remove, the member-list refresh is decided from the change's own
            // outcome rather than the result banner's field, which its dismiss can clear. Nothing the operator
            // sees changes today - no await sits between the two - but one added there would have skipped the
            // refresh silently (kd-74).
            // 1.14.4: help sweep - the paste-list note cut from four sentences to three (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.14.8",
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
            // 1.1.0: protection now resolves through Exchange. The AD-only lookup reported every
            // cloud-only user as "no AD object" and skipped the check, which for a Graph module is
            // the normal case - so protection was close to inert here.
            // 1.2.2: ExecuteReset's activity opens above the ticket validation and the whole
            // protected-principal preamble instead of at the Graph reset, and completes below the
            // administrator email instead of above it (docs/ProgressCoverage-Plan.md S3).
            // 1.2.3: the method lookup the operator runs before the reset reports its Graph
            // round trip instead of running with the frame idle
            // (docs/ProgressCoverage-Plan.md S5).
            // 1.3.0: a reset refuses a blank ticket itself, before ServiceNow, which passes one
            // while it is dormant (kd-18).
            // 1.4.0: presence is the shared TicketPresence rule, which also refuses a ticket made
            // only of control characters (kd-24).
            // 1.5.0: nor a ticket with nothing visible in it, or a zero-width or bidi character anywhere
            // - the shared TicketPresence rule (kd-48).
            // 1.6.0: the reset reads its ticket, its listed user and its method list at the click rather
            // than after the yield, so a keystroke in that window cannot change what is recorded (kd-46).
            // 1.6.1: the UPN box binds on input, so Enter lists the user it shows rather than the one it held
            // before, and a second submit during a listing is ignored (kd-72).
            // 1.6.2: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal.
            Version = "1.6.9",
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
            // 1.0.4: the reset itself now reports to the status frame. The whole irreversible
            // operation - ticket, protection gate, fresh resolve, destination derive, the PATCH
            // and the delivery email - ran with the bar reading Idle. The destination derive also
            // moved off the renderer thread, as the preflight's did in 1.0.2: it is a ~30 second
            // synchronous forest search and a bar cannot paint on a frozen circuit, so reporting
            // alone would have changed nothing the operator can see.
            // 1.1.0: the ticket this module requires goes through the shared TicketValidationService,
            // which since kd-24 and kd-48 refuses a ticket made only of control characters, or one
            // with nothing visible in it - tickets this module used to accept. No code of its own
            // changed (kd-50).
            // 1.1.1: a reset writes, mails and records the ticket and force-change choice confirmed - read above
            // its yield (kd-72).
            // 1.2.0: a missing employee ID can be filled in (docs/CloudPasswordResetEmployeeId-Plan.md), off until
            // FillMissingEmployeeId is switched on. The owner is read from the account's name less a configured
            // ending, as a logon name across the host's forest; their employee ID must lead back to them alone and
            // they must have a mailbox. The preflight shows that owner, the confirm saves the number on the account
            // (its own audit event, CloudPasswordReset_EmployeeIdSet, and its own admin alert) and then resets and
            // mails as for any account with a number. A refused or unknown save does not stop the reset. Every
            // event gains employeeIdFill, employeeIdFillValue and employeeIdFillSource. A failed lookup leaves
            // today's refusal and today's reveal exactly as they were. No new permission: anyone who can reset
            // can trigger the save.
            // 1.2.1: the module card and the Access permission say one thing each again; the employee-ID detail
            // lives in the settings' own hints and the README (owner, 2026-10-30).
            // 1.2.3: help sweep - its settings' and permissions' help cut to one sentence each (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.2.9",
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
            // 1.3.3: help sweep - its settings' and permissions' help cut to one sentence each (help is behaviour: Constitution, Code Change Discipline).
            // 1.3.5: rev-j1 - the execute buttons and the service gate judge the ticket sanitized (TicketPresence), so they agree.
            Version = "1.3.10",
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
            // 2.6.0: click-gating conversion (tier 1, page 8 of 9). Every Room Finder and Room Type
            // control now names the IsBusy predicate; the Bulk Jobs panel is a second scope with no
            // busy state, and its Remove control acts on the rendered row instead of a live lookup.
            // 2.6.4: SetSingleRoomType reports its Set-Place write to the status frame. It had an
            // OperationTrace scope and nothing else, which is the diagnostic trail rather than the
            // bar, so the single-room type change ran with the frame reading Idle.
            // 2.6.5: SetupSingleRoom's activity now covers the whole handler. It opened inside the
            // protection gate's onAllowed callback and closed next to the write, so the ticket
            // call, the gate's own directory resolve and the room read ran with the frame idle,
            // and so did the admin notification after it.
            // 2.6.7: the bulk-jobs panel reports the unbounded reads it has to do. The three
            // store reads were split into a silent LoadJobsFromStore so the per-row JobChanged
            // path cannot strobe the frame (docs/ProgressCoverage-Plan.md S5).
            // 2.8.0: a blank ticket is refused by all four write handlers, before their
            // authorization re-check; the dormant ServiceNow client passed one (kd-7).
            // 2.9.0: a Room Type apply whose room read throws leaves one warning in the application
            // log, as a Room Finder row's has since aud-a2w; and the page's and the bulk processor's
            // refusals of a type they cannot parse say that nothing was written (aud-a2y). Cancelling
            // a bulk job writes an audit row - operator, job, ticket, and whether it was cancelled,
            // refused or failed - as removing one does (kd-5).
            // 2.10.0: the bulk processor refuses each row of a job with no ticket, before the
            // authorization re-check and any write, audited (kd-23).
            // 2.11.0: the page and the bulk processor judge presence by the shared TicketPresence
            // rule, which also refuses a ticket made only of control characters (kd-24).
            // 2.12.0: a room type is read by
            // its name only - "4", "9" or "Video,Restricted" in a CSV or a request is refused, where
            // Enum.TryParse applied CEO, an undefined type or Exception (kd-28). Cancelling or removing
            // a bulk job re-checks the operator's access at the click, as the writes do; a refusal
            // leaves the job alone and is audited (kd-27). The single room's refusal of a type that is
            // no name is audited as a refusal (kd-29). A cancel that found the job finished or gone is
            // audited as refused by the job's state, nothing changed (kd-32).
            // 2.13.0: a
            // write refused at its access re-check - Room Finder or Room Type, single or CSV - is audited
            // once, as a refusal, as the job controls' is (kd-52).
            // 2.15.0: only Exchange's affirmative "no such object" means a building has no room
            // list; an ambiguous name or a failed lookup refuses the row before any write, where
            // it used to arrive as an empty answer and read as absence (aud-a2ac).
            // 2.16.0: the synced room list's on-prem group is confirmed to still carry the list's
            // address in its own domain, not only its objectGUID and DN (aud-a2z).
            // 2.17.0: an ambiguous identity is told as what it is - more than one directory
            // object, or the two directories not naming the same one - rather than always as
            // "multiple AD users" (aud-a2aa).
            // 2.19.0: nor a ticket with nothing visible in it, or a zero-width or bidi character anywhere
            // - the shared TicketPresence rule (kd-48).
            // 2.19.1: protected principals are out of scope for this module (owner ruling 2026-10-26,
            // .agents/decisions.md): every protected-principal check the weekend added (aud-a2e,
            // aud-a2ab, kd-66) is removed, and a building whose room list Exchange affirmatively
            // reports missing gets the list created and the room added, the preview marking it
            // "new", as before (aud-a2ad). aud-a2z's address re-check stays: it is a correctness check.
            // 2.19.2: a single-room Room Finder apply passes the operator's cancel to its preflights'
            // on-prem credential fetches, both before Set-Place, so a cancel there ends the row with
            // nothing written, filed Cancelled; after Set-Place the row runs on, as before (kd-59).
            // 2.19.3: the apply looks at that cancel once more immediately before Set-Place, so one landing after the
            // preflights' credential fetches also ends the row with nothing written, filed Cancelled (kd-73).
            // 2.19.4: the two CSV applies complete their progress activity from their own outcome, so dismissing the
            // result banner while the job list refreshes no longer ends the bar as not succeeded for a job that was
            // submitted (kd-74).
            // 2.19.5: and a last time inside Set-Place's call, once it holds a pool connection, so a cancel made while every
            // connection was busy ends the row with nothing written, filed Cancelled, instead of Set-Place running (kd-75).
            // 2.19.6: removing a bulk job that is not removed - another administrator removed it first, or it was pruned - says
            // why, in the banner and the audit row, in Admin Bulk Jobs' words ("it no longer exists.", "it has not finished."),
            // and the row is a refusal by the job's state that changed nothing, where it was Failed with no reason (kd-78).
            // 2.19.7: a removal the jobs store fails is audited Failed with the exception's class and message, the banner says
            // the removal could not be completed, and the exception no longer reaches the circuit; before, the throw left no
            // row and no banner (kd-79).
            // 2.19.8: a CSV apply whose job list cannot be reloaded once its job is queued keeps its success banner, with
            // "The job was queued; the job list could not be refreshed.", and files nothing; before, the banner showed the
            // reload's error and a Failed "(bulk)" row was filed for a job that ran, so the operator might queue the file
            // twice (kd-80).
            // 2.19.9: a job removal whose list cannot be reloaded afterwards - the jobs database failing that read - says
            // what it did, "The Room Type (bulk) job was removed; the job list could not be refreshed." (or why it was not
            // removed, with the same note), keeps its audit row and goes no further; before, the reload's error reached the
            // circuit (kd-82).
            // 2.19.10: a single-room setup takes the operator's cancel at every step before Set-Place (kd-58,
            // CancellationDepth A8): the room read, the room list's resolution, its membership read, each preflight's Active
            // Directory step and Set-Place's wait for a free Exchange Online connection - "Cancelled by the operator. Nothing
            // was written.", filed Cancelled, the administrators told - where each ran to its end, and a cancel at a
            // preflight's directory step read "City/State/Country could not be validated before writing ..." and was filed
            // Failed. Once Set-Place is sent the setup runs on. The leave prompt says so.
            // 2.19.11: a Room Finder job's row takes the job's cancel at the same steps (kd-58, CancellationDepth A9): cancelled
            // on the Bulk Jobs page while a row is before Set-Place, the row ends there - nothing written, its audit entry
            // Cancelled, "Cancelled by the operator. Nothing was written.", under the submitter and ticket, no row outcome -
            // and the job stops; before, the row ran to its end first. A row the service's shutdown stops is filed Failed,
            // "The service stopped before this row was written. Nothing was written."
            // 2.19.12: its protection gate (ResolveExchangeTargetAsync) binds a synced room mailbox by the on-premises SID Graph
            // reports (docs/ProtectedPrincipalIdentifiers-Plan.md S3); until the Graph Directory Read Credential is set it refuses.
            // 2.20.0: protected principals do not apply to Conference Rooms (owner ruling 2026-11-03). The protection gate is
            // gone: ConferenceRoomBinder binds each write to the room Exchange names (RoomMailbox / RemoteRoomMailbox only) and,
            // for a synced room, to the account holding its on-premises SID, and checks no rules; a protected room is written.
            // The servicing option is withdrawn from Module Configuration and the audit's protectedPrincipalServiced extra goes.
            // 2.20.1: sweep item 28 - a Room Finder row looks the AD credential up once and opens, imports and prepares one
            // directory runspace for all its AD steps (the two preflights, the City/State/Country write, the on-prem room-list add).
            // 2.20.2: help sweep - its settings' help cut to one sentence each, and the job-removal tip to one (help is
            // behaviour: Constitution, Code Change Discipline).
            Version = "2.20.11",
            DependsOn = "ExchangeOnline",
            MainPermission = new(
                "Access",
                "ConferenceRooms",
                "Open the module and change room metadata, room lists, booking policies, calendar permissions and room-type templates, which decides who may book each room.",
                FailClosed: true),
            ConfigFields = [
                new("DelineaSecretId", "AD Delinea Secret ID", "Secret Server ID for the on-prem AD credential used to write dir-synced room attributes (City/State/Country) via Set-ADUser during Room Finder apply"),
                new("DefaultArbiterGroup", "Default Arbiter Group", "Default group with editor permissions on room calendars (e.g. room-admins@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ExecConfCoordinatorsGroup", "Exec Conf Coordinators Group", "Group for executive conference coordinators (e.g. exec-coordinators@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ConfExecAdminsGroup", "Conf Exec Admins Group", "Executive conference admins group (e.g. exec-admins@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ConfExecVPsGroup", "Conf Exec VPs Group", "Executive VP booking group (e.g. exec-vps@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ConfAdminsGroup", "Conf Admins Group", "General conference admins group for restricted rooms (e.g. conf-admins@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ConfCEOGroup", "CEO Room Group", "Group for CEO room booking (e.g. ceo-room@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ConfExceptionGroup", "Exception Room Group", "Group for exception room booking (e.g. exception-room@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("ADGTAdminsGroup", "ADGT Meeting Room Admins", "ADGT site-specific admins group (e.g. adgt-admins@example.com)", FieldType: ConfigFieldType.RecipientGroup),
                new("RestrictedMailTip", "Restricted Room MailTip", "Default mail tip for restricted rooms; blank uses the built-in default."),
                new("ExecMailTip", "Executive Room MailTip", "Mail tip for executive rooms; blank uses the built-in default."),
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
            // 1.2.0: every control on the page is gated on one in-flight predicate, and both write
            // handlers snapshot the form and their result so a mid-flight dismiss or keystroke can
            // no longer retarget a Conditional Access write, blank its ticket, or report a
            // successful write as failed (docs/ClickGatingAudit-Plan.md tier 1, page 2).
            // 1.5.0: a ticket made only of control characters is no ticket - the shared
            // TicketPresence rule (kd-24).
            // 1.6.0: nor a ticket with nothing visible in it, or a zero-width or bidi character anywhere
            // - the shared TicketPresence rule (kd-48).
            // 1.6.1: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal.
            Version = "1.6.7",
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
            // 1.3.1: the lockdown step defaults to UNCHECKED (owner ruling 2026-10-06,
            // superseding the 2026-10-05 opt-out ruling). Capability unchanged; what changes is
            // what happens when the operator touches nothing, which is a behaviour change and
            // so bumps the module version.
            // 1.3.0: an optional lockdown step, default checked. After the AD disable the
            // account is moved to a configured lockdown OU - where delegation does not let
            // routine helpdesk re-enable it - and its previous OU is appended to the info
            // attribute (the ADUC Notes box) as a breadcrumb nothing in the app ever reads.
            // Unavailable until a lockdown OU is configured. Queue item 18;
            // docs/EmergencyDisableLockdownOU-Plan.md.
            // 1.3.2: the lookup reports the directory resolve and the protection check instead
            // of running with the frame idle (docs/ProgressCoverage-Plan.md S5).
            // 1.6.0: an error record the bound-object re-read leaves without throwing is no longer
            // taken for the disable's, the lockdown move's or the password reset's own error (psl-10).
            // 1.7.0: the disable's mandatory ticket is judged by the shared TicketPresence rule, so one
            // with nothing visible in it is refused as a blank one is (kd-45).
            // 1.7.1: a disable acts on and records the account, ticket and lockdown choice confirmed - read above
            // its yield - and a second click during one, or a second lookup during either, is ignored (kd-72).
            // 1.7.3: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal.
            // 1.7.4: help sweep - its settings' help cut to one sentence each, and the page warning's no-recipient branch from two
            // sentences to one (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.7.11",
            MainPermission = new(
                "Access",
                "EmergencyDisable",
                "Open the module and disable a user in on-premises AD and Entra ID, reset their password and revoke their sign-in sessions in one run - the user is locked out immediately.",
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
            // 1.0.0: the module becomes reachable. S1 and S2 built both halves and registered
            // nothing, so until now this existed only in C# (docs/TrueLastLogon-Plan.md S3).
            // NOTE: adding a module does NOT bump the base app version - only this line is set
            // (Constitution, Deployment And Versioning; .agents/decisions.md 2026-07-21).
            // 1.0.1: a UPN search works. The sweep used Get-ADUser -Identity, which resolves a
            // DN, GUID, SID or sAMAccountName and NOT a userPrincipalName, so every UPN failed
            // on every DC with "Cannot find an object with identity" - the module's first live
            // run. Now an RFC 4515 filter matching either attribute, escaped in C# so the
            // escaping is testable; no match and more than one match both fail closed.
            // 1.0.3: help sweep - its settings' and permissions' help cut to one sentence each (help is behaviour: Constitution, Code Change Discipline).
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
            // 1.4.1: the 403 on the single-user lookup names User.ReadBasic.All, which is what
            // that call actually needs - it selects `id` and nothing else, asking whether the
            // account exists. It named User.Read.All, sending an administrator to grant
            // tenant-wide full-profile read for an existence check. Owner granted and verified
            // the smaller scope against the live tenant, 2026-09-28.
            // 1.5.0: the page said what each FIELD was and never what either CARD was for, so
            // the first field's label read as the card's heading - and the browse card's first
            // field is "Risk level", which made it look like a risk-level control with an
            // unexplained Refresh button bolted on. Each card now states its purpose, and
            // Refresh is "Search", which is what it does (queue item 19, owner 2026-09-29).
            // 1.5.3: a remediation's activity now completes below the administrator
            // notification, so the bar no longer reads Idle while that email is still in flight
            // (docs/ProgressCoverage-Plan.md S3).
            // 1.6.0: a remediation's ticket presence is the shared TicketPresence rule, so a ticket
            // with nothing visible in it is refused as a blank one is (kd-45).
            // 1.6.1: a lookup and a list query read the user and the filter they were submitted with, above
            // their yield, and a second submit during one is ignored (kd-72).
            // 1.6.2: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal.
            // 1.6.3: help sweep - its settings' and permissions' help cut to one sentence each (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.6.9",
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
            // 1.4.0: every control on the page is gated on one in-flight predicate, and both write
            // handlers snapshot their inputs and their result so a mid-flight dismiss can no longer
            // report a successful AD write as failed (docs/ClickGatingAudit-Plan.md tier 1, page 1).
            // 1.5.0: an error record the remote DhcpServer import leaves without throwing no longer
            // reports the authorization or deauthorization after it as failed (psl-10).
            // 1.6.0: authorizing a server refuses a blank ticket itself, before ServiceNow, which
            // passes one while it is dormant; deauthorizing already did (kd-18).
            // 1.7.0: both paths judge presence by the shared TicketPresence rule, which also refuses
            // a ticket made only of control characters (kd-24).
            // 1.8.0: nor a ticket with nothing visible in it, or a zero-width or bidi character anywhere
            // - the shared TicketPresence rule (kd-48).
            // 1.9.0: a deauthorize refused for its ticket records the ticket as submitted and says where
            // it refused and that nothing was attempted, as authorize already did (kd-49).
            // 1.9.1: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal.
            // 1.9.2: help sweep - its settings' and permissions' help cut to one sentence each (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.9.9",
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
            // 1.1.0: mandatory ticket before any search, written on the search and
            // reveal audit events; ValidateTickets per-module validation switch.
            // 1.2.3: a search that meets a held archive says so after the one busy wait, not the
            // provider's 30-second retry around it (aud-a67).
            // 1.3.0: that ticket goes through the shared TicketValidationService, which since kd-24
            // and kd-48 refuses a ticket made only of control characters, or one with nothing visible
            // in it - tickets this module used to accept. No code of its own changed (kd-50).
            // 1.3.1: a search runs on, labels and audits the name, recovery value, ticket and live-AD choice it
            // was submitted with - read above its paint yield - and a second submit during one is ignored (kd-72).
            // 1.3.2: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal.
            // 1.3.3: help sweep - its settings' and permissions' help cut to one sentence each, and the export-date tip to one
            // (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.3.8",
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
            // 1.1.0: the listing divides the inventory into Last seen ranges and asks for each one,
            // so a tenant with more devices than the API's 10,000-row per-request cap can be listed
            // at all (docs/DefenderEndpointDevices-Plan.md Revision 3, R1(g)); the two hardcoded
            // filters are replaced by the machine record's real fields, and the default ceiling
            // rises from 20000 to 100000.
            // 1.6.9: export failures are handled and safely audited without hiding inventory.
            // 1.6.10: audits bind requested/evaluated filters and final counts to the applied result.
            // 1.6.14: open with a ready form; search inventory only on deliberate Search.
            // 1.6.15: refuse overlapping loads and CSV exports in both directions.
            // 1.6.16: prepare site subnets once per load and cache the applied location filters.
            // 1.6.18: the Site column is read and matched on its own two-minute bound, outside the hunting
            //         deadline, so a hunting run that spends its four minutes no longer empties it (kd-93).
            // 1.6.13: observe the shared deadline throughout site matching; retain completed sites.
            // 1.6.12: one enrichment deadline and systemic hunting stop retain fetched inventory.
            // 1.6.11: concurrent inventory calls retain their own hunting batch diagnostics.
            // 1.6.8: malformed entries cannot make a capped API response look complete.
            // 1.6.7: numeric OS builds and escaped AD site names survive parsing and export.
            // 1.6.6: a device whose id is blank reads "(unavailable)" in every enrichment cell
            //        instead of blank, so the seen-by filter can recognise it and keep it.
            // 1.6.5: the seen-by filter no longer judges a column a whole-run enrichment failure
            //        never populated - it was emptying the table under its own warning banner.
            // 1.6.4: the observer failure count is carried on the PARTIAL path too; it was only
            //        on the succeeded one, so a mixed run left that column unexplained.
            // 1.6.3: review fixes - any directory failure marks Site rather than removing the
            //        report, and a failed observer lookup is announced on an otherwise
            //        successful run.
            // 1.6.2: a device seen by several machines lists all of them, sorted. SeenBy() answers
            //        one row per observer and the shared reader kept whichever came last.
            // 1.6.1: a device whose Site reads "(unavailable)" survives the Site filter. With the
            //        directory unreadable every cell reads that, so filtering matched nothing and
            //        said "No devices matched" under a banner saying the site was unknown.
            // 1.6.0: observer lookup is its own hunting request - SeenBy() may be unsupported per
            //        tenant and must not take the posture columns down. An AD failure marks Site
            //        "(unavailable)" instead of failing the run (deviates from plan Q10 -
            //        .agents/decisions.md 2026-10-14).
            // 1.5.1: observer column resolved via column_ifexists - SeenBy() output is named
            //        inconsistently across tenants and a fixed name silently yields blanks.
            // 1.5.0: Site column, CSV field and filter, from last IP against the AD subnet map.
            //        An AD read failure fails the run; it must not blank the column (plan Q10).
            // 1.4.0: Recently seen by, as a column and a filter.
            // 1.3.0: hunting enrichment batched at 1,000 ids; a failed batch marks only its own
            //        devices "(unavailable)" and never blanks the batches that answered.
            // 1.2.0: device table paged at 50 rows. Rendering all of them killed the circuit.
            //        Paging bounds the DOM only - the CSV still carries the whole matching set.
            // 1.6.20: help sweep - its settings' and permissions' help cut to one sentence each (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.6.23",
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
            // 1.3.0: the search issues one Graph request per field (device name, UPN, serial) and
            // merges them - a single combined `or` filter returns 200 with an empty result on the
            // dev tenant (docs/IntuneDeviceManagement-Plan.md T2 Revision 2026-09-03).
            // 1.4.0: every control on the page now consults one busy predicate, widened to include
            // detailLoading (docs/ClickGatingAudit-Plan.md Revision 1, tier 1 page 5). A search can
            // no longer be started - by click or by Enter - while a device action is queued, which
            // used to discard that action's on-screen verdict.
            // 1.4.3: a device action's activity now completes below BOTH administrator
            // notifications, which is what the page's own comment always claimed it did
            // (docs/ProgressCoverage-Plan.md S3).
            // 1.5.0: a wipe's typed device-name confirmation is re-checked by the handler against the
            // device it is about to wipe, and a mismatch is refused with an audited denial before
            // any write - not only by the confirm button's disabled state (kd-4).
            // 1.6.0: a device action's ticket presence is the shared TicketPresence rule, so a ticket
            // with nothing visible in it is refused as a blank one is (kd-45).
            // 1.6.1: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal.
            // 1.6.2: help sweep - its settings' and permissions' help cut to one sentence each, and the page's audit note to three
            // (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.6.9",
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
            // 1.3.4: help sweep - its settings' and permissions' help cut to one sentence each (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.3.6",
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
            // 1.1.3: the preview reports the Delinea fetch, the two-minute AD throttle wait and
            // the per-row directory resolve instead of running with the frame idle
            // (docs/ProgressCoverage-Plan.md S5).
            // 1.1.6: a preview runs against the licence type submitted - read above its paint yield - and a
            // second click during one is ignored (kd-72).
            // 1.1.7: a second click on Apply during an apply is ignored, so a double click no longer runs a second bulk
            // licence change over the same rows (kd-74).
            // 1.1.8: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal. Sweep-e item 41: the ticket is checked behind the button too (presence, then ServiceNow where enabled), and a refusal recorded.
            Version = "1.1.17",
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
            // 1.4.2: saving an attribute change now reports to the status frame. The whole
            // confirm path - the authorization re-check, the level and allowlist read, the live
            // on-prem AD write and the notification email - ran with the bar reading Idle, on a
            // page whose lookup already reported.
            // 1.4.3: the lookup's own activity now stays open through the protected-principal
            // check. It completed on the line after the AD read, so the frame said finished
            // while the operator was still waiting on the check that decides whether the edit
            // UI appears at all.
            // 1.7.1: an exception during undo now writes the undo audit record and
            // notifies administrators; it did neither (review of aud-a26).
            // 1.7.3: an allowlist save that meets a busy settings store says so and is recorded as
            // a refusal, where it showed the provider's error code (aud-a67).
            // 1.7.4: a lookup runs on the identity submitted and a save records the ticket submitted - both read
            // above their yield - and a second submit during either is ignored (kd-72).
            // 1.7.5: an allowlist save the Module Configuration page stops waiting for - it moved to another module - writes
            // nothing unless it had committed, and is recorded and shown as the page-moved refusal (kd-58 B3).
            // 1.7.6: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal. Sweep-e item 41: the ticket is checked behind the button too (presence, then ServiceNow where enabled), and a refusal recorded.
            // 1.7.7: a save's re-read, write and read-back are pinned to the DC that answered the domain's RootDSE, and the read-back compares in the schema's syntax (Boolean and integer by value from any CLR type, DN by DN) (sweep-f item 27).
            Version = "1.7.18",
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
            // 1.2.0: the protected-principals panel gains the Protected Group Targets list
            // (docs/ProtectedGroupWriteTarget-Plan.md T0) - pgwt-8.
            // 1.2.2: the page reports to the status frame at all - the staleness sweep and the
            // four protected-principal Add paths were silent (docs/ProgressCoverage-Plan.md S4).
            // 1.2.3: the enablement, protected-principal and log-level saves write the toggles, the directory-read
            // secret ID and the level as they stood at the click, read above their yield (kd-72).
            // 1.2.4: the protected-principals pane flags each entry still stored by name ("not converted", with the last
            // resolve pass's reason), offers Resolve now, and says what a "not in AD" entry still does per kind
            // (docs/ProtectedPrincipalIdentifiers-Plan.md S2).
            // 1.2.5: the protected-principals pane gains the Graph Directory Read Credential (Delinea Secret ID) field, its
            // help and its save (docs/ProtectedPrincipalIdentifiers-Plan.md S3).
            // 1.2.6: Resolve now and the "not converted" badges are gone; the pane counts the entries stored by name only and
            // says they refuse every check until db convert-identifiers converts them; the "not in AD" tip says the same
            // (docs/ProtectedPrincipalIdentifiers-Plan.md K, S6).
            // 1.3.0: the protected-principals pane gains Verify - a badge per entry and the Rename, Convert, Replace, Remove now
            // and Ignore actions, each a direct audited write - and loses the page-load sweep, its "not in AD" badge and the
            // "not converted" count banner (docs/DirectoryObjectVerify-Plan.md, slice V1).
            // 1.3.1: an Ignore of a protected group found missing stops that group refusing writes while the directory
            // confirms it is gone, still looked up on every check; a non-ignored one's refusal says "run Verify on Admin
            // Settings"; the pane note and the Ignore and missing tips say so (docs/DirectoryObjectVerify-Plan.md B.4, slice V2).
            // 1.3.3: help sweep - the Protected principals note, the Verify note, and the Verify button, badge and action tips cut to
            // what an operator acts on; the two credential fields' help to one sentence each.
            Version = "1.3.5",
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
            // 1.4.0: the undo, preview and usage catches set their error state and then report through
            // the guarded logger, so a failing log provider no longer hides the failure or escapes the
            // handler, and the Usage view says why it is empty (aud-a64).
            // 1.5.0: the category filter offers
            // MessageTrace and Migration, whose jobs Admin Bulk Jobs now files under their own module
            // (kd-53), and AdminBulkJobs, which a job carrying no module falls back to (kd-63) - a row
            // filed under a category the filter does not list can be found only under All (kd-65).
            // 1.5.1: the Result filter offers Cancelled, the result a cancel is filed under since kd-57 -
            // such a row could be found only under All (kd-71).
            // 1.5.2: sweep-e item 40 - ticket buttons enabled by the rule of the check behind them (TicketPresence.IsPresentAsTyped), and an invisible character in a ticket said as that, beside the box and in the refusal. Sweep-e item 41: the ticket is checked behind the button too (presence, then ServiceNow where enabled), and a refusal recorded.
            // 1.5.3: help sweep - its settings' and permissions' help cut to one sentence each (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.5.7",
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
            // 1.0.3: the page reports to the status frame at all - the job-list reload and the
            // per-row detail expansion were silent (docs/ProgressCoverage-Plan.md S4).
            // 1.1.0: a cancel's audit row says what the cancel did - cancelled, not cancelled because
            // the job had already finished or gone, refused, or failed - where it said Success after
            // any cancel; a refusal's row names its reason (kd-26), and a cancel that found the job
            // finished or gone says nothing was changed (kd-32).
            // 1.2.0: a cancel or a removal is filed under the category of the module whose job it is,
            // not always ConferenceRooms, and the event log offers every such category (kd-53). A
            // removal that did not happen says why - the job has not finished, or is gone (kd-54).
            // 1.2.1: the removal and its reason are decided in one step in the job store, so a job another
            // administrator removed a moment earlier is told - and audited - as gone, not as not finished (kd-77).
            // 1.2.2: a cancel or a removal whose job list cannot be reloaded afterwards - the jobs database failing that
            // read - keeps its banner, with "The job list could not be refreshed." after it, keeps its audit row and goes
            // no further; before, the reload's error reached the circuit (kd-86).
            // 1.2.3: sweep-e item 42 - a second Cancel or Remove click while one runs is ignored, and both row buttons are disabled meanwhile.
            // 1.2.4: help sweep - the job-removal tip cut from two sentences to one (help is behaviour: Constitution, Code Change Discipline).
            Version = "1.2.5",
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
