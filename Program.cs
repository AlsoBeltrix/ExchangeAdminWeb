using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Components;
using ExchangeAdminWeb.Middleware;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Serilog;

System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

// The ops scripts' database tool (docs/ConfigDbToolInApp-Plan.md): "db <verb>" runs and exits
// here, before the logger and the web host exist, so it reads no config and starts nothing.
// ConfigDbCliTests pins this position.
if (ExchangeAdminWeb.Services.Storage.ConfigDbCli.TryRun(args, out var cliExitCode))
    return cliExitCode;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // Section access config is read directly by SectionAccessService (not via IConfiguration)
    // to ensure fail-closed behavior on parse errors and correct override semantics.

    builder.Host.UseSerilog((ctx, services, config) => config
        .ReadFrom.Configuration(ctx.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File("logs/app-.log", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30));

    var allowedGroups = builder.Configuration.GetSection("Security:AllowedGroups").Get<string[]>() ?? Array.Empty<string>();

    var adminGroups = builder.Configuration.GetSection("Security:AdminGroups").Get<string[]>() ?? Array.Empty<string>();
    if (adminGroups.Length == 0)
        Log.Warning("Security:AdminGroups is empty or missing - admin settings page will be inaccessible until configured");

    var catalog = new ModuleCatalog();

    builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme)
        .AddNegotiate();

    builder.Services.AddSingleton(catalog);

    // Config store infrastructure (SqliteConfigStore-Plan Phase A). Without ConfigStore:Path the
    // DB lives in the persistent, deploy-excluded config/ directory and is created on first
    // start. With it (docs/SharedConfigDb-Plan.md, decision 2026-09-04) both instances on this
    // server open ONE shared file that must already exist - a UNC or relative value, or a
    // missing file, is fatal here rather than a silent fresh database. The factory opens
    // short-lived connections (never a shared singleton connection), so it is safe across the
    // mix of Singleton/Scoped consumers.
    ExchangeAdminWeb.Services.Storage.ConfigStorePath.Resolution configDb;
    try
    {
        configDb = ExchangeAdminWeb.Services.Storage.ConfigStorePath.Resolve(
            builder.Configuration[ExchangeAdminWeb.Services.Storage.ConfigStorePath.Key],
            builder.Environment.ContentRootPath);
    }
    catch (InvalidOperationException ex)
    {
        Log.Fatal(ex.Message);
        throw;
    }

    var configDbPath = configDb.Path;
    builder.Services.AddSingleton(new ExchangeAdminWeb.Services.Storage.SqliteConnectionFactory(configDbPath, configDb.MustExist));
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Storage.ConfigStoreMigrator>();
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Storage.IConfigStore,
        ExchangeAdminWeb.Services.Storage.SqliteConfigStore>();
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Storage.AppSettingRepository>();
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Storage.ModuleAdminRepository>();
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Storage.ModuleConfigRepository>();
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Storage.ModuleEnablementRepository>();
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Storage.SectionAccessRepository>();
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Storage.ProtectedPrincipalRepository>();
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Storage.AttributeEditorRepository>();

    // Bulk job runner infrastructure (docs/BulkJobRunner-Plan.md). Durable server-side batches live
    // in a SEPARATE operational SQLite database (exchangeadmin-jobs.db) in the same deploy-excluded
    // config/ directory, distinct from the config DB: job state is environment-local, high-churn and
    // MUST NEVER be promoted dev->prod (owner 2026-07-02). The repository gets its own connection
    // factory pointed at that file. Processors are resolved per-job from a fresh scope via the
    // registry, so the runner stays module-agnostic (no compile-time dependency on any module).
    var jobsDbPath = Path.Combine(builder.Environment.ContentRootPath, "config", "exchangeadmin-jobs.db");
    builder.Services.AddSingleton(new ExchangeAdminWeb.Services.Jobs.BulkJobRepository(
        new ExchangeAdminWeb.Services.Storage.SqliteConnectionFactory(jobsDbPath)));
    // kd-58 A9: the persisted cancel flag, for a processor to tell the operator's cancel from the host stopping.
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Jobs.IBulkJobCancelRequests>(sp =>
        sp.GetRequiredService<ExchangeAdminWeb.Services.Jobs.BulkJobRepository>());
    // A job's recorded rows, for a processor's completion notice: the job may end in a process that ran none of them.
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Jobs.IBulkJobRows>(sp =>
        sp.GetRequiredService<ExchangeAdminWeb.Services.Jobs.BulkJobRepository>());

    // Anonymous usage telemetry (docs/UsageTelemetry-Plan.md, AC1). A THIRD operational SQLite
    // database in the same deploy-excluded config/ directory, separate from both the shared
    // config DB and the jobs DB: it is disposable environment-local telemetry that is never
    // promoted and never backed up (review finding ute-1), so it gets its own factory pointed
    // at its own file and has no migrator - the repository creates its table idempotently.
    var usageDbPath = Path.Combine(builder.Environment.ContentRootPath, "config", "exchangeadmin-usage.db");
    builder.Services.AddSingleton(new ExchangeAdminWeb.Services.Storage.UsageEventRepository(
        new ExchangeAdminWeb.Services.Storage.SqliteConnectionFactory(usageDbPath)));

    builder.Services.AddSingleton(_ => new ExchangeAdminWeb.Services.Jobs.BulkJobProcessorRegistry(
        new KeyValuePair<string, Type>[]
        {
            // module id -> processor type; the type is resolved per-job from a fresh scope.
            new(ExchangeAdminWeb.Services.Jobs.ConferenceRoomBulkProcessor.ModuleName,
                typeof(ExchangeAdminWeb.Services.Jobs.ConferenceRoomBulkProcessor)),
            new(ExchangeAdminWeb.Services.Jobs.MessageTraceDetailJobProcessor.ModuleName,
                typeof(ExchangeAdminWeb.Services.Jobs.MessageTraceDetailJobProcessor)),
            new(ExchangeAdminWeb.Services.Jobs.MigrationReportExportProcessor.ModuleName,
                typeof(ExchangeAdminWeb.Services.Jobs.MigrationReportExportProcessor)),
            new(ExchangeAdminWeb.Services.Jobs.Comms10kReplaceProcessor.ModuleName,
                typeof(ExchangeAdminWeb.Services.Jobs.Comms10kReplaceProcessor)),
        }));
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Jobs.IJobAuthorization, ExchangeAdminWeb.Services.Jobs.JobAuthorization>();
    builder.Services.AddSingleton<ExchangeAdminWeb.Services.Jobs.BulkJobService>();

    builder.Services.AddSingleton<ModuleEnablementService>();
    builder.Services.AddSingleton<SectionAccessService>();
    builder.Services.AddSingleton<IAuthorizationHandler, GroupAuthorizationHandler>();

    builder.Services.AddAuthorization(options =>
    {
        catalog.ConfigureAuthorizationPolicies(options, adminGroups);
    });

    builder.Services.AddCascadingAuthenticationState();
    builder.Services.AddHttpContextAccessor();

    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents();

    // Circuit revalidation (aud-a29b; option 1 of the record, decisions 2026-10-21). The framework's
    // provider keeps the principal a circuit opened with for its whole life, and IsInRole tests that
    // token rather than the directory, so an operator removed from a group kept their access on any
    // tab already open. This provider re-derives the consulted group SIDs from the directory when a
    // circuit opens and every Authentication:RevalidationInterval, and the gate makes a revoked
    // circuit refuse everything. Registered AFTER AddInteractiveServerComponents(), which registers
    // the non-revalidating default. The interval and the off-switch (Authentication:
    // RevalidationEnabled) are resolved here so a bad value stops startup - and so is a static group
    // (Security:AllowedGroups / AdminGroups) that can grant through Windows but that revalidation
    // cannot re-check, such as BUILTIN\Administrators, while the switch is on (aud-a29e).
    TimeSpan revalidationInterval;
    bool revalidationEnabled;
    try
    {
        revalidationInterval = CircuitRevalidationSettings.ResolveInterval(
            builder.Configuration[CircuitRevalidationSettings.IntervalKey]);
        revalidationEnabled = CircuitRevalidationSettings.ResolveEnabled(
            builder.Configuration[CircuitRevalidationSettings.EnabledKey]);

        foreach (var warning in CircuitRevalidationSettings.EnsureStaticGroupsCanBeRevalidated(
                     revalidationEnabled, allowedGroups, adminGroups, new OperatorMembershipDirectory().TranslateGroupName))
        {
            Log.Warning("{Warning}", warning);
        }
    }
    catch (InvalidOperationException ex)
    {
        Log.Fatal(ex.Message);
        throw;
    }

    builder.Services.AddSingleton(new CircuitRevalidationOptions(
        revalidationInterval, CircuitRevalidationSettings.LookupTimeout, revalidationEnabled));
    builder.Services.AddSingleton<IOperatorMembershipDirectory, OperatorMembershipDirectory>();
    builder.Services.AddSingleton<AuthorizationGroupInventory>();
    builder.Services.AddSingleton<CircuitMembershipRevalidator>();
    // The one rule for when the directory is asked about an operator; page requests, policies and what an open tab's
    // browser sends are decided by it, the tab's open check and its timer still by the revalidator above.
    builder.Services.AddSingleton<OperatorAccessCheck>();
    // A module admin's grant where it authorises a write: the sign-in's groups, then the same rule's answer.
    builder.Services.AddSingleton<ModuleAdminAccess>();
    builder.Services.AddScoped<CircuitRevocation>();
    // The tab's notice that its access could not be verified when its browser sent something; the provider raises it.
    builder.Services.AddScoped<CircuitAccessNotice>();
    builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider,
        MembershipRevalidatingAuthenticationStateProvider>();
    builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, CircuitRevocationGate>();

    builder.Services.AddHttpClient("ServiceNow")
        .ConfigureHttpClient(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("Accept", "application/json");
        });

    builder.Services.AddHttpClient("MicrosoftGraph")
        .ConfigureHttpClient(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

    // Defender for Endpoint device inventory (docs/DefenderEndpointDevices-Plan.md S1). Its own
    // named client rather than the "MicrosoftGraph" one: this module calls
    // api.security.microsoft.com with a DIFFERENT token audience, and a separate registration keeps
    // that separation visible here rather than buried in the service.
    builder.Services.AddHttpClient(DefenderEndpointDeviceService.HttpClientName)
        .ConfigureHttpClient(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

    // The SECOND client for the same module (docs/DefenderEndpointDevices-Plan.md S4, T7), and not a
    // duplicate of the one above: the advanced hunting query runs against Microsoft Graph, and Graph
    // allows a single hunting request up to three minutes of its own. Reusing either 30-second
    // client would cancel legitimate work and report it as an intermittent, load-dependent timeout
    // that looks like a service fault. Four minutes sits above Graph's own ceiling, so the service's
    // answer wins and a client-side timeout means something has genuinely hung.
    builder.Services.AddHttpClient(DefenderEndpointDeviceService.HuntingHttpClientName)
        .ConfigureHttpClient(client =>
        {
            client.Timeout = TimeSpan.FromMinutes(4);
        });

    // True Last Logon's cloud half (docs/TrueLastLogon-Plan.md S3). Its own client for the same
    // reason the hunting client above is its own: the raw sign-in log costs roughly ten seconds
    // per query and this module issues two of them, so the shared "MicrosoftGraph" client's
    // thirty seconds would cancel legitimate work and report it as an intermittent fault. Two
    // minutes sits well clear of the measured cost without letting a genuinely hung request sit
    // there for four.
    builder.Services.AddHttpClient(CloudSignInService.HttpClientName)
        .ConfigureHttpClient(client =>
        {
            client.Timeout = TimeSpan.FromMinutes(2);
        });

    // The vault settings are read here, once, and this one object is what the vault client, the secret-ID resolver and
    // the pages are all handed: they cannot disagree, and appsettings.json edited while the app runs changes none of
    // them until it restarts. PlatformCutover: settings that name the Delinea Platform but cannot work stop start-up
    // here, naming the setting, rather than failing the first request.
    VaultSettings vaultSettings;
    try
    {
        vaultSettings = VaultSettings.FromConfiguration(builder.Configuration);
    }
    catch (InvalidOperationException ex)
    {
        Log.Fatal(ex.Message);
        throw;
    }

    builder.Services.AddSingleton(vaultSettings);
    builder.Services.AddSingleton<ModuleConfigService>();
    builder.Services.AddSingleton<ModuleCredentialService>();
    builder.Services.AddSingleton<GraphClientFactory>();
    builder.Services.AddSingleton<ModuleAdminService>();
    builder.Services.AddSingleton<MfaResetService>();
    builder.Services.AddSingleton<PasswordGenerator>();
    builder.Services.AddSingleton<CloudPasswordResetService>();
    builder.Services.AddSingleton<IntuneDeviceService>();
    builder.Services.AddSingleton<Comms10kService>();
    builder.Services.AddScoped<ConferenceRoomService>();
    // The one binding point for every ConferenceRooms room-mutating write (page Finder/Type + each bulk row): the write runs
    // only through its onBound delegate, after the room is bound. Not a protection check - protected principals do not
    // apply to Conference Rooms (owner ruling 2026-11-03).
    builder.Services.AddScoped<ConferenceRoomBinder>();
    // The bulk job processor talks to rooms through the narrow IConferenceRoomBulkOperations seam
    // (implemented by ConferenceRoomService) so it is unit-testable without live EXO/AD.
    builder.Services.AddScoped<ExchangeAdminWeb.Services.Jobs.IConferenceRoomBulkOperations>(
        sp => sp.GetRequiredService<ConferenceRoomService>());
    // Bulk job processor for ConferenceRooms (resolved per-job from a fresh scope by the runner).
    builder.Services.AddScoped<ExchangeAdminWeb.Services.Jobs.ConferenceRoomBulkProcessor>();
    builder.Services.AddScoped<ExchangeAdminWeb.Services.Jobs.MigrationReportExportProcessor>();
    builder.Services.AddScoped<ExchangeAdminWeb.Services.Jobs.Comms10kReplaceProcessor>();
    builder.Services.AddSingleton<NamedLocationsService>();
    builder.Services.AddSingleton<M365GroupManagementService>();
    // Risky Users read path (docs/RiskyUsersModule-Plan.md, S2). Singleton like the other Graph
    // services: no per-request state, and GraphTokenClient is constructed per operation from the
    // named "MicrosoftGraph" client above.
    builder.Services.AddSingleton<RiskyUsersService>();
    // Service Health read path (docs/ServiceHealth-Plan.md). Singleton like the other Graph
    // services, and deliberately so here: the 10-minute status cache lives on the instance, so a
    // scoped registration would give every operator their own cache and defeat it.
    builder.Services.AddSingleton<ServiceHealthService>();
    // Defender for Endpoint device inventory read path (docs/DefenderEndpointDevices-Plan.md S1).
    // Singleton like the other API-backed read services: no per-request state, and the API client is
    // constructed per operation from the named client above. Nothing is user-reachable yet - the
    // module descriptor and page arrive in S2.
    // The forest's subnet-to-site map, which turns a device IP into a place. Its own runspace
    // per read, the same shape SectionAccessGroupDirectory uses.
    builder.Services.AddSingleton(new AdSiteDirectory(() => new PowerShellDirectoryCommands()));
    builder.Services.AddSingleton<DefenderEndpointDeviceService>();
    // True Last Logon (docs/TrueLastLogon-Plan.md). Two halves, registered together because
    // neither is useful alone: the on-prem sweep is the only source that sees on-prem-only
    // activity, and the cloud half is the only one that sees sign-ins no DC ever handled.
    // Singletons like the other read services - no per-request state, and CloudSignInService
    // builds its API client per operation from the named client above. TrueLastLogonService
    // needs no credential at all; it runs read-only under the app pool identity.
    builder.Services.AddSingleton<TrueLastLogonService>();
    builder.Services.AddSingleton<CloudSignInService>();
    builder.Services.AddSingleton<DhcpAuthorizationService>();
    // BitLocker recovery. Scoped: the service opens a short-lived SQLite connection per query and
    // holds no state between them. Needs no HttpClient, no Graph registration and no Exchange
    // connection -- default searches read the local archive, and the optional live AD fallback
    // uses ModuleCredentialService with a module-specific Delinea secret.
    builder.Services.AddScoped<IBitLockerLiveDirectorySearch, PowerShellBitLockerLiveDirectorySearch>();
    builder.Services.AddScoped<BitLockerRecoveryService>();
    builder.Services.AddScoped<GroupManagementService>();
    builder.Services.AddScoped<ExchangeAdminWeb.Services.SelfServiceGroups.SelfServiceGroupService>();
    builder.Services.AddScoped<ADAttributeEditorService>();
    builder.Services.AddSingleton<ADOrganizationalUnitService>();
    builder.Services.AddSingleton<IOrganizationalUnitDirectory>(sp => sp.GetRequiredService<ADOrganizationalUnitService>());
    builder.Services.AddSingleton<ADDirectorySearchService>();
    // The operator-email resolver reads the same pooled AD runspace through a one-member seam,
    // so it never reaches the wildcard autocomplete search (OperatorEmailResolution-Plan).
    builder.Services.AddSingleton<IOperatorDirectory>(sp => sp.GetRequiredService<ADDirectorySearchService>());
    // Module Configuration's group-grant confirmation reads the same singleton through a seam of its own (aud-a66).
    builder.Services.AddSingleton<IGroupGrantDirectory>(sp => sp.GetRequiredService<ADDirectorySearchService>());
    builder.Services.AddSingleton<OperatorEmailResolver>();
    // The section-access SID migration gets its OWN directory service rather than reusing the
    // autocomplete one: it must throw when a lookup fails (a migration that reads an outage as
    // "no such group" deletes live access grants), and it must not queue behind the shared
    // 30-second autocomplete lock at startup. See SectionAccessSidStorage-Plan.
    builder.Services.AddSingleton<ExchangeAdminWeb.Authorization.ISectionAccessGroupDirectory,
        SectionAccessGroupDirectory>();
    builder.Services.AddSingleton<SectionAccessSidMigration>();
    builder.Services.AddScoped<EmergencyDisableService>();
    builder.Services.AddScoped<AccountLockoutRemediationService>();
    builder.Services.AddScoped<LicensingUpdatesService>();
    builder.Services.AddScoped<DelegationReportService>();
    builder.Services.AddScoped<OutOfOfficeService>();
    builder.Services.AddScoped<RecipientLookupService>();
    builder.Services.AddScoped<HeaderAnalysisService>();
    builder.Services.AddScoped<MessageTraceService>();
    // The Message Analysis detail-export bulk processor talks to detail through the narrow
    // IMessageTraceDetailSource seam (implemented by MessageTraceService) so it is unit-testable
    // without live EXO/on-prem, and is resolved per-job from a fresh scope by the runner.
    builder.Services.AddScoped<ExchangeAdminWeb.Services.Jobs.IMessageTraceDetailSource>(
        sp => sp.GetRequiredService<MessageTraceService>());
    // Single owner of the export directory, filename convention, and jobId validation, shared by the
    // detail-export writer and the Downloadable Reports page so the two cannot drift apart.
    builder.Services.AddScoped<MessageTraceExportStore>();
    builder.Services.AddScoped<MigrationReportStore>();
    // Page logic for the Downloadable Reports page, kept out of the markup so it is unit-testable
    // (the repo has no bUnit harness).
    builder.Services.AddScoped<MessageTraceExportListing>();
    builder.Services.AddScoped<ExchangeAdminWeb.Services.Jobs.MessageTraceDetailJobProcessor>();
    builder.Services.AddScoped<MailboxPermissionService>();
    builder.Services.AddScoped<CalendarPermissionService>();
    builder.Services.AddScoped<BlockedSenderService>();

    builder.Services.AddSingleton<ExtendedLogService>();
    builder.Services.AddSingleton<JsonlLogService>();
    // Anonymous usage telemetry (docs/UsageTelemetry-Plan.md, AC3). Registered BEFORE
    // AuditService so the optional sink on its constructor is satisfied; a singleton, like the
    // audit service it hangs off.
    builder.Services.AddSingleton<UsageTelemetryService>();
    builder.Services.AddSingleton<OperationTraceService>();
    // The global progress channel (docs/GlobalProgressSystem-Plan.md). SCOPED, and it must stay
    // that way: it is per-circuit operator-facing state, so a singleton registration would hand
    // the first circuit's sink to every later one and report one operator's work to another.
    // No singleton may take IActivityProgress as a dependency either - ActivityProgressLifetimeTests
    // fails the build if one does. Pages own the handle and pass progress and the cancellation
    // token down into services as arguments.
    builder.Services.AddScoped<ExchangeAdminWeb.Services.Progress.IActivityProgress,
        ExchangeAdminWeb.Services.Progress.ActivityProgressService>();
    builder.Services.AddSingleton<PageLoadTracker>();
    builder.Services.AddSingleton<AuditService>();
    builder.Services.AddSingleton<EmailService>();
    // docs/ProtectedPrincipalIdentifiers-Plan.md C.2: where the protection check reads a synced recipient's on-premises SID.
    builder.Services.AddSingleton<IOnPremisesSidSource, GraphOnPremisesSidSource>();
    builder.Services.AddSingleton<ProtectedPrincipalService>();
    // docs/DirectoryObjectVerify-Plan.md B.1: the Verify engine, reading in the protection service's warm sessions with its
    // directory-read credential, and one adapter per store (slice V1: the protected principals; slice V3: Module
    // Configuration's section access - which resolves a grant stored by name with the SID migration's own directory, a bare
    // name in the host's domain - and module admins; slice V4: the config panes' text settings, Conference Rooms' group addresses
    // through that module's own scoped Exchange service).
    builder.Services.AddSingleton(sp => new DirectoryObjectVerifier(
        sp.GetRequiredService<ProtectedPrincipalService>(),
        [
            new ProtectedPrincipalVerifyAdapter(),
            new ModuleGroupVerifyAdapter(VerifyIgnoreList.SectionAccessStore,
                sp.GetRequiredService<ExchangeAdminWeb.Authorization.ISectionAccessGroupDirectory>()),
            new ModuleGroupVerifyAdapter(VerifyIgnoreList.ModuleAdminsStore),
            new ModuleConfigVerifyAdapter(new ConferenceRoomRecipientGroupLookup(sp.GetRequiredService<IServiceScopeFactory>())),
        ],
        sp.GetRequiredService<ILogger<DirectoryObjectVerifier>>()));
    builder.Services.AddSingleton<PermissionValidator>();
    builder.Services.AddScoped<BlockedSenderProtectionGate>();
    // SINGLETON, deliberately. PermissionValidator and M365GroupManagementService are singletons
    // and must consult this to authorise servicing; a singleton cannot inject a scoped service,
    // and forcing it creates a captive dependency that outlives its scope. This service is
    // stateless and its only dependencies are SectionAccessService (already a singleton) and a
    // logger, so the scoped registration was wrong rather than load-bearing.
    //
    // Scoped consumers keep working - BlockedSenderProtectionGate above is scoped and injects this
    // one, which is always legal in that direction.
    builder.Services.AddSingleton<ProtectedPrincipalServicerService>();
    builder.Services.AddSingleton<ServiceNowService>();
    builder.Services.AddSingleton<ITicketValidator, TicketValidationService>();
    builder.Services.AddSingleton<ITicketLookup>(services => services.GetRequiredService<ServiceNowService>());
    builder.Services.AddSingleton<TicketGate>();
    builder.Services.AddSingleton<DelineaService>();
    builder.Services.AddSingleton<ExoConnectionPool>();
    builder.Services.AddScoped<MigrationService>();
    builder.Services.AddScoped<IIdentityResolver, ExchangeIdentityResolver>();
    builder.Services.AddScoped<ClientInfoService>();
    // Captures IP/user agent into the circuit-scoped ClientInfoService at circuit
    // open, so audit records carry the right per-session IP for the circuit's
    // whole lifetime (the static cache is fallback only).
    builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, ClientInfoCircuitHandler>();
    // A throwaway per-circuit id for anonymous usage rows (docs/UsageTelemetry-Plan.md, AC4).
    // Scoped like ClientInfoService above; the handler publishes it as an ambient value for the
    // duration of each inbound circuit activity so the singleton telemetry service - reached
    // from deep inside the audit path - can see which visit an action belonged to.
    builder.Services.AddScoped<UsageSession>();
    builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, UsageSessionCircuitHandler>();

    builder.Services.AddScoped<IUndoableModule, ADAttributeEditorUndoService>();
    builder.Services.AddScoped<UndoRegistry>();

    var app = builder.Build();

    // sweep-c item 13: the Warning a refused mailbox-GUID identity is logged with (the helper is static, as Invoke is).
    MailboxGuidIdentityRefusal.Logger = app.Services.GetRequiredService<ILogger<ExchangeServiceBase>>();

    // Ensure the config database schema exists / is current before serving requests
    // (SqliteConfigStore-Plan Phase A). Idempotent: a no-op once the DB is at the target
    // version. Fail fast - a config store that cannot be opened/migrated is not a state we
    // should serve in.
    {
        // Fail fast if the audit/operational log root is not configured. There is no baked-in
        // default (docs/RemoveHardcodedLogRoot-Plan.md): silently misplacing audit logs is worse
        // than a deploy that stops and says why. Runs before any logging service is resolved.
        if (string.IsNullOrWhiteSpace(builder.Configuration["Audit:LogRoot"]))
        {
            Log.Fatal(ExchangeAdminWeb.Services.AuditLogRoot.UnsetMessage);
            throw new InvalidOperationException(ExchangeAdminWeb.Services.AuditLogRoot.UnsetMessage);
        }

        // PowerShell started once, in the background, before the first sessions open (aud-a28w): nothing else serialises the
        // app's first runspace opens, and two of them at once is the shape of PowerShell's start-up race. Here - after the
        // log-root check, ahead of the passes below so it overlaps them - and before the host is run, so before any request.
        // Not awaited: start-up never waits for it. A one-shot call like BulkJobService's below, not a hosted worker (the
        // 2026-06-17 posture). It opens one runspace and runs nothing in it, and it never throws. (Source-order tests read
        // this file as text, so this comment does not spell out the calls it is placed between.)
        _ = PowerShellWarmUp.StartInBackground(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PowerShellWarmUp)));

        var migrator = app.Services.GetRequiredService<ExchangeAdminWeb.Services.Storage.ConfigStoreMigrator>();
        var schemaVersion = migrator.Migrate();
        Log.Information("Config store schema ready at version {SchemaVersion}", schemaVersion);

        // Startup self-registration (SqliteConfigStore-Plan Section 3d): non-destructively seed
        // enablement rows for any catalog modules missing one (e.g. a newly added module), at
        // their EnabledByDefault. Never overwrites existing rows - the banned destructive
        // startup write stays banned. No-op on a corrupt store.
        var enablement = app.Services.GetRequiredService<ModuleEnablementService>();
        enablement.SeedMissingModules();

        // Convert section-access group names to SIDs (docs/SectionAccessSidStorage-Plan.md).
        // Runs on every start and is idempotent: a row already holding a SID is left alone, so a
        // run deferred by an AD outage simply picks up later. Never throws and never half-writes -
        // this is the table deciding who reaches every module, and it runs before anyone can log
        // in to repair anything, so failing to start would be a worse outage than the ambiguity
        // being fixed. Every failure path leaves the store exactly as it was.
        // Resolve SectionAccessService FIRST. Its constructor performs the one-time import of a
        // legacy config\sectionaccess.json (SectionAccessService.cs, ImportLegacyIfPresent), and
        // because that is a constructor side effect on a lazily-constructed singleton, its timing
        // is otherwise decided by whichever request happens to touch authorization first - i.e.
        // AFTER this migration. On a legacy upgrade that leaves the table holding names for the
        // whole process lifetime, which now means denying everyone configured only through that
        // file until someone restarts. Review finding sid-2.
        _ = app.Services.GetRequiredService<SectionAccessService>();

        var sectionAccessSids = app.Services.GetRequiredService<SectionAccessSidMigration>();
        var sidMigrationStatus = sectionAccessSids.Run();
        Log.Information("Section-access SID migration: {Status}", sidMigrationStatus);

        // A servicer group stored for a module that runs no protected-principal check any more (Conference Rooms, owner
        // ruling 2026-11-03) is dead config: left in the store, not shown on Module Configuration, and said once, here.
        _ = app.Services.GetRequiredService<ProtectedPrincipalServicerService>().ReportRetiredGrants();

        // Circuit revalidation's off-switch (aud-a29b, Authentication:RevalidationEnabled). When it
        // is off, say so here - one warning and one audit line - before anything is served, so the
        // period in which no session could be ended is on record. Nothing is written when it is on.
        var revalidationOptions = app.Services.GetRequiredService<CircuitRevalidationOptions>();
        var revalidationAudit = app.Services.GetRequiredService<AuditService>();
        var revalidationLog = app.Services.GetRequiredService<ILogger<MembershipRevalidatingAuthenticationStateProvider>>();
        MembershipRevalidatingAuthenticationStateProvider.ReportIfDisabled(revalidationOptions, revalidationAudit, revalidationLog);

        // One-time repair of the renamed Graph credential key (DelineaSecretId ->
        // GraphDelineaSecretId): moves any value stranded under the old key for Graph modules so
        // the config page (which binds only the new key) shows it. Idempotent, catalog-scoped to
        // Graph modules, non-destructive. See docs/GraphSecretKeyMigration-Plan.md.
        var moduleConfig = app.Services.GetRequiredService<ModuleConfigService>();
        moduleConfig.MigrateGraphSecretKeys();

        // Bulk job runner startup (docs/BulkJobRunner-Plan.md). A DI singleton is not constructed
        // until first resolved, so this explicit call is required for orphan reconciliation to run:
        // it migrates the jobs DB, prunes old terminal jobs, and - the load-bearing rule - flips
        // every non-terminal job (Running OR Queued) to Interrupted. There is no resume; this is a
        // one-shot startup call, NOT a background timer/hosted worker (consistent with the
        // 2026-06-17 no-unattended-worker posture).
        var bulkJobs = app.Services.GetRequiredService<ExchangeAdminWeb.Services.Jobs.BulkJobService>();
        bulkJobs.InitializeAsync();

        // Message Analysis export retention, in the same one-shot startup pass that prunes old job
        // RECORDS above - the records and the files they describe now expire on the same schedule
        // and by the same mechanism.
        //
        // This was documented for months as the job of a host scheduled task that was never
        // created on any host, so nothing enforced the window (docs/AdminBulkJobs-Plan.md Part A).
        // Owner ruled 2026-08-04 that there are and will be no scheduled tasks, so it lives here.
        // Never throws; retention must not be able to stop the app booting.
        using (var retentionScope = app.Services.CreateScope())
        {
            var exports = retentionScope.ServiceProvider.GetRequiredService<MessageTraceExportStore>();
            var retentionLog = retentionScope.ServiceProvider
                .GetRequiredService<ILogger<MessageTraceExportStore>>();
            var removed = exports.PruneExpired(DateTime.UtcNow, retentionLog);
            if (removed > 0)
                Log.Information("Export retention: removed {Count} expired Message Analysis export(s)", removed);

            // Migration reports, same pass and the same reasoning (R24d of
            // docs/MigrationInterfaceRedesign-Plan.md). Their window is twelve hours rather than
            // thirty days, and the store also sweeps on every write - but a store nobody opens
            // between restarts would still keep yesterday's, which is what this pass is for.
            var reports = retentionScope.ServiceProvider.GetRequiredService<MigrationReportStore>();
            var reportsRemoved = reports.Sweep(DateTime.UtcNow);
            if (reportsRemoved > 0)
                Log.Information("Migration report retention: removed {Count} expired report(s)", reportsRemoved);
        }

        // Usage-telemetry retention, in the same one-shot startup pass (docs/UsageTelemetry-Plan.md,
        // AC8). Its own try/catch rather than sharing one with the passes above: the usage database
        // is disposable environment-local telemetry, and a missing, locked or unwritable file must
        // never be able to stop the app booting or to hide a failure of a pass that matters.
        try
        {
            var usageEvents = app.Services
                .GetRequiredService<ExchangeAdminWeb.Services.Storage.UsageEventRepository>();
            var prunedUsage = usageEvents.PruneOlderThan(
                DateTime.UtcNow.AddDays(-UsageTelemetryService.RetentionDays));
            if (prunedUsage > 0)
            {
                Log.Information(
                    "Usage telemetry retention: removed {Count} usage event(s) older than {Days} days",
                    prunedUsage,
                    UsageTelemetryService.RetentionDays);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Usage telemetry retention pass failed; old usage rows remain");
        }
    }

    var pathBase = (builder.Configuration["Application:PathBase"] ?? "/ExchangeAdminWeb").TrimEnd('/');
    if (string.IsNullOrWhiteSpace(pathBase) || pathBase == "/")
        pathBase = "";
    if (pathBase.Length > 0)
        app.UsePathBase(pathBase);

    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        app.UseHsts();
    }

    app.UseHttpsRedirection();
    app.UseStaticFiles();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseMiddleware<ClientInfoMiddleware>();
    // After authentication, so the request is attributed to the right operator, and after
    // ClientInfoMiddleware for consistency with it. Records page requests while they are being
    // served so the status frame reports a fact rather than inferring one in the browser.
    app.UseMiddleware<PageLoadMiddleware>();
    // Every page is prerendered: its initialization runs during this request, before any circuit and
    // so before the circuit's revalidation. This confirms the request's access first, with the same
    // check the circuit runs, and renders nothing for a principal it refuses (aud-a29g). After
    // authorization, so a request the page's own policy denies costs no directory read; inside the
    // page-load scope above, so a page waiting on the directory is reported as loading.
    app.UseMiddleware<PageRequestRevalidationMiddleware>();
    app.UseAntiforgery();

    app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode()
        .RequireAuthorization();

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

return 0;
