using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using AdminSettingsPage = ExchangeAdminWeb.Components.Pages.AdminSettings;
using ExchangeOnlineConfigPage = ExchangeAdminWeb.Components.Pages.ExchangeOnlineConfig;
using ModuleConfigPage = ExchangeAdminWeb.Components.Pages.ModuleConfig;

namespace ExchangeAdminWeb.Tests;

#pragma warning disable BL0005, BL0006
/// <summary>
/// Drives the settings saves of Module Configuration, Admin Settings and Exchange Online Config
/// through the compiled pages' own handlers, with no directory, Exchange Online or SMTP.
/// </summary>
/// <remarks>
/// Compiled component and handler evidence only, the Comms10k and Defender pattern: each page is
/// constructed, its injected services set by reflection, its setup lifecycle method run and its
/// handlers invoked on a renderer's dispatcher. The pages are subclassed only to render nothing -
/// a do-nothing render is what lets the two enablement saves call StateHasChanged before they
/// reload - and, on Admin Settings, to do nothing after a render (the post-render sweep that asked
/// the directory about every saved protected principal is gone; Verify is pressed, never run on
/// load). Everything a save touches is the shipped code: real
/// stores over one temp SQLite file (each behind a switch that can fail its reads or writes), the
/// real services over them and the real audit writer. Authorization is a substitute the test sets.
/// </remarks>
internal sealed class SettingsPageHarness : IDisposable
{
    public const string Ip = "10.0.0.7";
    public const string AdminSid = "S-1-5-21-1000-2000-3000-7777";
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "eaw-settings-" + Guid.NewGuid().ToString("N"));
    private readonly HandlerRenderer _renderer = new();

    /// <param name="beforeServices">
    /// Run with the content root before any service is built - where a test puts a legacy config file
    /// the services' imports read as they are constructed (aud-a26h).
    /// </param>
    public SettingsPageHarness(Action<string>? beforeServices = null)
    {
        Directory.CreateDirectory(_root);
        beforeServices?.Invoke(_root);

        // Unique per harness: ClientInfoService keeps its ip cache in a static, shared across tests.
        AdminName = "EXAMPLE\\settings-" + Guid.NewGuid().ToString("N")[..8];

        Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _root,
            ["Audit:RotationPeriod"] = "daily",
            ["Delinea:SecretServerUrl"] = "https://credentials.invalid",
        }).Build();

        Env = Substitute.For<IWebHostEnvironment>();
        Env.ContentRootPath.Returns(_root);

        Catalog = new ModuleCatalog();
        ModuleConfigStore = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_root));
        ModuleConfig = new ModuleConfigService(
            Catalog, Env, new ModuleConfigRepository(ModuleConfigStore), NullLogger<ModuleConfigService>.Instance);
        EnablementStore = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_root));
        Enablement = new ModuleEnablementService(
            Catalog, Env, ModuleConfig, new ModuleEnablementRepository(EnablementStore), Config,
            NullLogger<ModuleEnablementService>.Instance);
        SectionStore = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_root));
        SectionAccess = new SectionAccessService(
            Config, NullLogger<SectionAccessService>.Instance, Env, Catalog, new SectionAccessRepository(SectionStore));
        AdminsStore = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_root));
        ModuleAdmins = new ModuleAdminService(Env, new ModuleAdminRepository(AdminsStore), NullLogger<ModuleAdminService>.Instance);
        ModuleAdminAccess = new ExchangeAdminWeb.Authorization.ModuleAdminAccess(ModuleAdmins);

        var log = new JsonlLogService(Config, NullLogger<JsonlLogService>.Instance);
        Trace = new OperationTraceService(Config, log);
        Audit = new AuditService(log, Trace);

        LogLevelStore = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_root));
        ExtendedLog = new ExtendedLogService(
            Config, Env, new AppSettingRepository(LogLevelStore), NullLogger<ExtendedLogService>.Instance);
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new NoNetwork(this)));
        // The vault client as the application builds it - over the connection file in the content root, which holds none
        // unless a test writes one - with each read of that file and of the stored login counted. No login is stored.
        VaultConnection = new VaultConnectionSettings(() =>
        {
            Interlocked.Increment(ref _connectionFileReads);
            return Path.Combine(_root, VaultConnectionSettings.FileName);
        });
        Delinea = new DelineaService(http, VaultConnection.Read, NullLogger<DelineaService>.Instance, ExtendedLog, Trace,
            _ =>
            {
                Interlocked.Increment(ref _storedLoginReads);
                return (null, null);
            });
        ProtectedStore = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_root));
        AllowlistStore = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_root));
        ProtectedPrincipals = new ProtectedPrincipalService(
            Env, Config, ModuleConfig, new ProtectedPrincipalRepository(ProtectedStore), Delinea,
            NullLogger<ProtectedPrincipalService>.Instance);
        ExoPool = new ExoConnectionPool(Config, ModuleConfig, Enablement, NullLogger<ExoConnectionPool>.Instance, Trace);

        // The circuit's own address, which the pages' records carry, and the same address under the page-load account's name.
        ClientInfo = new ClientInfoService { IpAddress = Ip };
        ClientInfo.StoreForUser(AdminName, Ip, "settings harness");

        // The circuit's operator as it stands at each read, and an authorization service that answers for the principal it
        // is handed: a check made on a principal captured before the circuit was revoked would still pass here.
        CurrentOperator = SignedIn(AdminName, AdminAccountSid);
        AuthState = Substitute.For<AuthenticationStateProvider>();
        AuthState.GetAuthenticationStateAsync().Returns(_ => new AuthenticationState(CurrentOperator));

        Authorization = Substitute.For<IAuthorizationService>();
        Authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call =>
            {
                Asking?.Invoke(call.ArgAt<string>(2));
                if (AuthorizationFailure is { } failure)
                    return Task.FromException<AuthorizationResult>(failure);
                if (PermissionStoreUnreadable)
                {
                    return Task.FromResult(AuthorizationResult.Failed(Microsoft.AspNetCore.Authorization.AuthorizationFailure.Failed(
                        [new ExchangeAdminWeb.Authorization.AuthorizationStoreUnreadable(
                            Substitute.For<IAuthorizationHandler>(), "The groups allowed for the policy could not be read.")])));
                }

                var holds = AdminAllowed && call.ArgAt<ClaimsPrincipal>(0).Identity?.IsAuthenticated == true;
                return Task.FromResult(holds ? AuthorizationResult.Success() : AuthorizationResult.Failed());
            });
    }

    /// <summary>The account SID of <see cref="AdminName"/>, the one every ask of an operation is held to.</summary>
    public const string AdminAccountSid = "S-1-5-21-1000-2000-3000-1001";

    /// <summary>A signed-in principal of <paramref name="account"/>, a member of <see cref="AdminSid"/>, as a fresh object.</summary>
    public static ClaimsPrincipal SignedIn(string account, string accountSid) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, account), new Claim(ClaimTypes.PrimarySid, accountSid), new Claim(ClaimTypes.GroupSid, AdminSid)],
        "test"));

    /// <summary>The operator the circuit holds now: the signed-in administrator, until a test replaces it.</summary>
    public ClaimsPrincipal CurrentOperator { get; set; }

    /// <summary>
    /// The circuit is revoked, as the membership revalidation does it: the authentication state is replaced with an
    /// anonymous principal. The policy's answer is untouched, so only a check that reads the operator afresh refuses.
    /// </summary>
    public void RevokeTheCircuit() => CurrentOperator = new ClaimsPrincipal(new ClaimsIdentity());

    /// <summary>The circuit now holds another signed-in account, which holds every policy the first one did.</summary>
    public void ChangeTheAccount() => CurrentOperator = SignedIn("EXAMPLE\\someone-else", "S-1-5-21-1000-2000-3000-1002");

    /// <summary>The circuit's revocation mark, as each page is handed it.</summary>
    public ExchangeAdminWeb.Authorization.CircuitRevocation Revocation { get; } = new();

    /// <summary>
    /// The revalidation has marked the circuit revoked and has not yet replaced its principal: the operator the circuit
    /// holds is still the one who signed in, and still passes every policy.
    /// </summary>
    public void MarkTheCircuitRevoked() =>
        Revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged);

    /// <summary>Run with the policy's name as each authorization call begins: where a test withdraws the permission.</summary>
    public Action<string>? Asking { get; set; }

    /// <summary>
    /// When set, the store that decides the policy cannot be read, and the authorization service answers as the application's
    /// handler does then: a failure whose reason is that, not a refusal of the operator.
    /// </summary>
    public bool PermissionStoreUnreadable { get; set; }

    public string AdminName { get; }

    /// <summary>The temp folder: the content root, the audit log root and the database's folder.</summary>
    public string Root => _root;

    public IConfiguration Config { get; }
    public IWebHostEnvironment Env { get; }
    public ModuleCatalog Catalog { get; }
    public AttributeEditorHarness.SwitchableStore ModuleConfigStore { get; }
    public ModuleConfigService ModuleConfig { get; }
    public AttributeEditorHarness.SwitchableStore EnablementStore { get; }
    public ModuleEnablementService Enablement { get; }
    public AttributeEditorHarness.SwitchableStore SectionStore { get; }
    public SectionAccessService SectionAccess { get; }
    public AttributeEditorHarness.SwitchableStore AdminsStore { get; }
    public ModuleAdminService ModuleAdmins { get; }

    /// <summary>
    /// What Module Configuration decides a module admin's write grant on: the sign-in alone, as with revalidation off, unless
    /// a test sets one that asks a stand-in directory.
    /// </summary>
    public ExchangeAdminWeb.Authorization.ModuleAdminAccess ModuleAdminAccess { get; set; }
    public OperationTraceService Trace { get; }
    public AuditService Audit { get; }
    public AttributeEditorHarness.SwitchableStore LogLevelStore { get; }
    public ExtendedLogService ExtendedLog { get; }
    public DelineaService Delinea { get; }

    /// <summary>The connection file's settings the vault client and Admin Settings share.</summary>
    public VaultConnectionSettings VaultConnection { get; }

    private int _connectionFileReads;
    private int _storedLoginReads;
    private int _requestsSent;

    /// <summary>How many times the connection file was asked for.</summary>
    public int ConnectionFileReads => Volatile.Read(ref _connectionFileReads);

    /// <summary>How many times the stored login was read.</summary>
    public int StoredLoginReads => Volatile.Read(ref _storedLoginReads);

    /// <summary>How many requests any client of this harness tried to send.</summary>
    public int RequestsSent => Volatile.Read(ref _requestsSent);

    public AttributeEditorHarness.SwitchableStore ProtectedStore { get; }

    /// <summary>The attribute allowlist's store, for <see cref="CreateAttributeEditor"/>'s service (aud-a41).</summary>
    public AttributeEditorHarness.SwitchableStore AllowlistStore { get; }

    public ProtectedPrincipalService ProtectedPrincipals { get; }

    public ExoConnectionPool ExoPool { get; }
    public ClientInfoService ClientInfo { get; }
    public AuthenticationStateProvider AuthState { get; }
    public IAuthorizationService Authorization { get; }
    public RecordingNavigation Navigation { get; } = new();
    public ActivityProgressService Progress { get; } = new();

    /// <summary>Module Configuration's organizational units: a stand-in that answers and can hold an enumeration (aud-a67 item 10).</summary>
    public StandInOrganizationalUnits OrganizationalUnits { get; } = new();

    /// <summary>Module Configuration's directory: a stand-in that answers from the test and can hold a lookup (aud-a66).</summary>
    public StandInDirectory GroupDirectory { get; } = new();

    /// <summary>
    /// docs/DirectoryObjectVerify-Plan.md (slice V3): Module Configuration's Verify engine. Unset, it reads over this harness's
    /// protection service, which has no directory-read credential, so a press verifies no SID; a test sets its own stand-in.
    /// </summary>
    public DirectoryObjectVerifier? ModuleConfigVerifier { get; set; }

    /// <summary>The AdminSettings policy's answer; false refuses every save on these pages.</summary>
    public bool AdminAllowed { get; set; } = true;

    /// <summary>When set, every authorization call throws it.</summary>
    public Exception? AuthorizationFailure { get; set; }

    /// <summary>The audit record's <c>user</c> for <see cref="AdminName"/>.</summary>
    public string AdminSam => AdminName.Split('\\')[1];

    /// <summary>
    /// An AD Attribute Editor service over the same database, built when called so that a legacy
    /// allowlist file a test has written is imported - or refused - as the service is constructed.
    /// </summary>
    public ADAttributeEditorService CreateAttributeEditor() =>
        new(
            new ModuleCredentialService(ModuleConfig, Delinea, NullLogger<ModuleCredentialService>.Instance),
            ProtectedPrincipals,
            new ProtectedPrincipalServicerService(SectionAccess, NullLogger<ProtectedPrincipalServicerService>.Instance),
            Trace,
            Audit,
            new EmailService(Config, NullLogger<EmailService>.Instance),
            ModuleConfig,
            new AttributeEditorRepository(AllowlistStore),
            Env,
            NullLogger<ADAttributeEditorService>.Instance);

    // ---- pages ---------------------------------------------------------------------------------

    /// <summary>
    /// Module Configuration for <paramref name="moduleId"/>, loaded as the page loads itself. With
    /// <paramref name="handlersOnly"/> false the page keeps its own markup, for reading what it renders.
    /// </summary>
    public ModuleConfigPage OpenModuleConfig(string moduleId, ADAttributeEditorService? attributeEditor = null, bool handlersOnly = true)
    {
        var page = handlersOnly ? new ModuleConfigHandlers() : new ModuleConfigPage();
        Inject(page, typeof(ModuleConfigPage), new Dictionary<string, object?>
        {
            ["ModuleConfigSvc"] = ModuleConfig,
            ["ModuleAdmin"] = ModuleAdmins,
            ["ModuleAdminAccess"] = ModuleAdminAccess,
            ["Enablement"] = Enablement,
            ["SectionAccess"] = SectionAccess,
            ["Catalog"] = Catalog,
            ["Audit"] = Audit,
            ["AuthStateProvider"] = AuthState,
            ["AuthorizationService"] = Authorization,
            ["Navigation"] = Navigation,
            ["ClientInfo"] = ClientInfo,
            ["AttrEditorService"] = attributeEditor,
            ["Logger"] = NullLogger<ModuleConfigPage>.Instance,
            ["Progress"] = Progress,
            ["Revocation"] = Revocation,
            // The grant confirmation asks the stand-in, never a directory (aud-a66), and so does the OU browser
            // (aud-a67 item 10, through IOrganizationalUnitDirectory). Nothing driven here reaches a directory.
            ["ADSearch"] = GroupDirectory,
            ["OUService"] = OrganizationalUnits,
            ["Verifier"] = ModuleConfigVerifier ?? new DirectoryObjectVerifier(ProtectedPrincipals,
                [
                    new ProtectedPrincipalVerifyAdapter(),
                    new ModuleGroupVerifyAdapter(VerifyIgnoreList.SectionAccessStore),
                    new ModuleGroupVerifyAdapter(VerifyIgnoreList.ModuleAdminsStore),
                    new ModuleConfigVerifyAdapter(),
                ], NullLogger<DirectoryObjectVerifier>.Instance),
        });
        page.ModuleId = moduleId;
        Attach(page);
        Setup(page, typeof(ModuleConfigPage), "OnParametersSetAsync");
        return page;
    }

    /// <summary>
    /// A second protected-principal service over its own store and connections on the same database
    /// file: the other instance, which shares the database (aud-a28j).
    /// </summary>
    public ProtectedPrincipalService CreateOtherProtectedPrincipals() =>
        new(Env, Config, ModuleConfig, new ProtectedPrincipalRepository(TestConfigStore.Create(_root)), Delinea,
            NullLogger<ProtectedPrincipalService>.Instance);

    /// <summary>The other instance's enablement service, over its own store on the same file (aud-a28k).</summary>
    public ModuleEnablementService CreateOtherEnablement() =>
        new(Catalog, Env, ModuleConfig, new ModuleEnablementRepository(TestConfigStore.Create(_root)), Config,
            NullLogger<ModuleEnablementService>.Instance);

    /// <summary>The other instance's section-access service, over its own store on the same file (aud-a28k).</summary>
    public SectionAccessService CreateOtherSectionAccess() =>
        new(Config, NullLogger<SectionAccessService>.Instance, Env, Catalog, new SectionAccessRepository(TestConfigStore.Create(_root)));

    /// <summary>The other instance's module-config service, over its own store on the same file (aud-a28n).</summary>
    public ModuleConfigService CreateOtherModuleConfig() =>
        new(Catalog, Env, new ModuleConfigRepository(TestConfigStore.Create(_root)), NullLogger<ModuleConfigService>.Instance);

    /// <summary>The other instance's module-admin service, over its own store on the same file (aud-a28n).</summary>
    public ModuleAdminService CreateOtherModuleAdmins() =>
        new(Env, new ModuleAdminRepository(TestConfigStore.Create(_root)), NullLogger<ModuleAdminService>.Instance);

    public AdminSettingsPage OpenAdminSettings()
    {
        var page = new AdminSettingsHandlers();
        Inject(page, typeof(AdminSettingsPage), new Dictionary<string, object?>
        {
            ["Audit"] = Audit,
            ["ExtendedLog"] = ExtendedLog,
            ["AuthStateProvider"] = AuthState,
            ["AuthorizationService"] = Authorization,
            ["Navigation"] = Navigation,
            ["ClientInfo"] = ClientInfo,
            ["Logger"] = NullLogger<AdminSettingsPage>.Instance,
            ["Catalog"] = Catalog,
            ["Enablement"] = Enablement,
            ["ProtectedPrincipalService"] = ProtectedPrincipals,
            ["ModuleConfigSvc"] = ModuleConfig,
            ["Progress"] = Progress,
            ["Revocation"] = Revocation,
            ["ConnectionFile"] = VaultConnection,
            ["Vault"] = Delinea,
            // docs/DirectoryObjectVerify-Plan.md: the Verify engine over this harness's protection service, which has no
            // directory-read credential, so a press here verifies nothing and every entry is "could not verify".
            ["Verifier"] = new DirectoryObjectVerifier(
                ProtectedPrincipals, [new ProtectedPrincipalVerifyAdapter()], NullLogger<DirectoryObjectVerifier>.Instance),
        });
        Attach(page);
        Setup(page, typeof(AdminSettingsPage), "OnInitializedAsync");
        return page;
    }

    public ExchangeOnlineConfigPage OpenExchangeOnlineConfig()
    {
        var page = new ExchangeOnlineConfigHandlers();
        Inject(page, typeof(ExchangeOnlineConfigPage), new Dictionary<string, object?>
        {
            ["Audit"] = Audit,
            ["AuthStateProvider"] = AuthState,
            ["AuthorizationService"] = Authorization,
            ["Navigation"] = Navigation,
            ["ClientInfo"] = ClientInfo,
            ["Logger"] = NullLogger<ExchangeOnlineConfigPage>.Instance,
            ["Catalog"] = Catalog,
            ["Enablement"] = Enablement,
            ["ModuleConfigSvc"] = ModuleConfig,
            ["ExoPool"] = ExoPool,
            ["Progress"] = Progress,
            ["Config"] = Config,
            ["Revocation"] = Revocation,
        });
        Attach(page);
        Setup(page, typeof(ExchangeOnlineConfigPage), "OnInitializedAsync");
        return page;
    }

    /// <summary>Runs one of <paramref name="page"/>'s own methods on the renderer's dispatcher.</summary>
    public Task RunAsync<TPage>(TPage page, string method, params object?[] args) where TPage : ComponentBase
    {
        var info = typeof(TPage).GetMethod(method, PrivateInstance)
            ?? throw new InvalidOperationException($"{typeof(TPage).Name}.{method} not found - this harness is stale");
        // kd-58 B2. A trailing optional parameter a test passes nothing for takes its default: a settings save's page token,
        // for a save run directly rather than through StartSaveAsync, is none - the save as it ran before the token existed.
        var parameters = info.GetParameters();
        if (args.Length < parameters.Length && parameters.Skip(args.Length).All(p => p.IsOptional))
            args = [.. args, .. parameters.Skip(args.Length).Select(p => p.DefaultValue)];
        return _renderer.Dispatcher.InvokeAsync(() => info.Invoke(page, args) as Task ?? Task.CompletedTask);
    }

    /// <summary>Runs <paramref name="action"/> on the renderer's dispatcher - the page's circuit - as an event would (aud-a41).</summary>
    public Task OnDispatcherAsync(Action action) => _renderer.Dispatcher.InvokeAsync(action);

    // The setup lifecycle methods await only substitutes that have already completed.
    private void Setup(ComponentBase page, Type declaring, string method)
    {
        var info = declaring.GetMethod(method, PrivateInstance)
            ?? throw new InvalidOperationException($"{declaring.Name}.{method} not found - this harness is stale");
        _renderer.Dispatcher.InvokeAsync(() => info.Invoke(page, null) as Task ?? Task.CompletedTask).GetAwaiter().GetResult();
    }

    public static T Field<T>(object page, Type declaring, string name) =>
        (T)(declaring.GetField(name, PrivateInstance)
            ?? throw new InvalidOperationException($"{declaring.Name}.{name} not found - this harness is stale")).GetValue(page)!;

    public static void SetField(object page, Type declaring, string name, object? value) =>
        (declaring.GetField(name, PrivateInstance)
            ?? throw new InvalidOperationException($"{declaring.Name}.{name} not found - this harness is stale")).SetValue(page, value);

    /// <summary>The text and markup <paramref name="page"/> renders, its child components excluded.</summary>
    public static string RenderedText(ComponentBase page)
    {
        var frames = Frames(page);
        return string.Join(" ", frames.Select(frame => frame.FrameType switch
        {
            RenderTreeFrameType.Text => frame.TextContent,
            RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }

    /// <summary>
    /// Whether the button labelled <paramref name="label"/> renders disabled - a rendered disabled
    /// attribute, which is what stops the browser offering the click.
    /// </summary>
    public static bool IsButtonDisabled(ComponentBase page, string label)
    {
        var frames = Frames(page);
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button")
                continue;

            var end = i + frame.ElementSubtreeLength;
            var text = string.Concat(frames.Skip(i + 1).Take(end - i - 1).Select(f => f.FrameType switch
            {
                RenderTreeFrameType.Text => f.TextContent,
                RenderTreeFrameType.Markup => f.MarkupContent,
                _ => "",
            })).Trim();
            if (text != label)
                continue;

            for (var a = i + 1; a < end && frames[a].FrameType == RenderTreeFrameType.Attribute; a++)
            {
                if (frames[a].AttributeName == "disabled")
                    return frames[a].AttributeValue is not false;
            }

            return false;
        }

        throw new InvalidOperationException($"no button labelled '{label}' is rendered - this harness is stale");
    }

    /// <summary>The label of every button <paramref name="page"/> renders, in order (docs/DirectoryObjectVerify-Plan.md C.2).</summary>
    public static IReadOnlyList<string> ButtonLabels(ComponentBase page)
    {
        var frames = Frames(page);
        var labels = new List<string>();
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button")
                continue;

            var end = i + frame.ElementSubtreeLength;
            labels.Add(string.Concat(frames.Skip(i + 1).Take(end - i - 1).Select(f => f.FrameType switch
            {
                RenderTreeFrameType.Text => f.TextContent,
                RenderTreeFrameType.Markup => f.MarkupContent,
                _ => "",
            })).Trim());
        }
        return labels;
    }

    /// <summary>
    /// Whether the input whose placeholder is <paramref name="placeholder"/> renders disabled (aud-a26k).
    /// </summary>
    public static bool IsInputDisabled(ComponentBase page, string placeholder)
    {
        var frames = Frames(page);
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "input")
                continue;

            var attributes = new List<RenderTreeFrame>();
            for (var a = i + 1; a < frames.Count && frames[a].FrameType == RenderTreeFrameType.Attribute; a++)
                attributes.Add(frames[a]);

            if (!attributes.Any(a => a.AttributeName == "placeholder" && Equals(a.AttributeValue, placeholder)))
                continue;

            return attributes.Any(a => a.AttributeName == "disabled" && a.AttributeValue is not false);
        }

        throw new InvalidOperationException($"no input with placeholder '{placeholder}' is rendered - this harness is stale");
    }

    // The handler shells render nothing to the renderer, so a save that calls StateHasChanged builds no
    // child component; they render their markup only here, when a test asks to read it.
    private static List<RenderTreeFrame> Frames(ComponentBase page)
    {
        var shell = page as IMarkupShell;
        if (shell is not null)
            shell.Markup = true;

        try
        {
            var builder = new RenderTreeBuilder();
            typeof(ComponentBase).GetMethod("BuildRenderTree", PrivateInstance)!.Invoke(page, [builder]);
            // The renderer's own check: a tree left unbalanced - a return inside an open element - is rejected here, as
            // the circuit's renderer rejects it, and fails the read.
            (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", PrivateInstance)
                ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this harness is stale"))
                .Invoke(builder, [page]);
            var frames = builder.GetFrames();
            return frames.Array.Take(frames.Count).ToList();
        }
        finally
        {
            if (shell is not null)
                shell.Markup = false;
        }
    }

    private void Attach(IComponent page) =>
        _renderer.Dispatcher.InvokeAsync(() => _renderer.Attach(page)).GetAwaiter().GetResult();

    private static void Inject(object page, Type declaring, Dictionary<string, object?> services)
    {
        foreach (var (name, service) in services)
        {
            var property = declaring.GetProperty(name, PrivateInstance)
                ?? throw new InvalidOperationException($"{declaring.Name}.{name} not found - this harness is stale");
            property.SetValue(page, service);
        }
    }

    // ---- what the stores hold -----------------------------------------------------------------

    /// <summary>A store over the same database file, outside every switch, for reading what was written.</summary>
    private SqliteConfigStore Fresh() => TestConfigStore.Create(_root);

    public string StoredModuleConfig(string moduleId)
    {
        Assert.True(new ModuleConfigRepository(Fresh()).TryReadModule(moduleId, out var config), "module config unreadable");
        return Canonical(config);
    }

    public string StoredEnablement()
    {
        Assert.True(new ModuleEnablementRepository(Fresh()).TryGetAll(out var state), "enablement unreadable");
        return Canonical(state);
    }

    public string StoredSectionAccess()
    {
        Assert.True(new SectionAccessRepository(Fresh()).TryGetAll(out var access), "section access unreadable");
        return Canonical(access);
    }

    public string StoredModuleAdmins(string moduleId) =>
        JsonSerializer.Serialize(new ModuleAdminRepository(Fresh()).GetAll().GetValueOrDefault(moduleId, []));

    public string StoredProtectedPrincipals()
    {
        Assert.True(new ProtectedPrincipalRepository(Fresh()).TryRead(out var data, out var configured), "protected principals unreadable");
        return JsonSerializer.Serialize(new { data, configured });
    }

    public string? StoredLogLevel() => new AppSettingRepository(Fresh()).Get("extended_log_level");

    private static string Canonical<T>(IReadOnlyDictionary<string, T> map) =>
        JsonSerializer.Serialize(map.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new { kv.Key, kv.Value }));

    /// <summary>Every audit record written so far, oldest first.</summary>
    public IReadOnlyList<JsonElement> AuditEvents()
    {
        var folder = Path.Combine(_root, "ExchangeAdminWeb");
        var events = new List<JsonElement>();
        if (!Directory.Exists(folder))
            return events;

        var files = Directory.GetFiles(folder, "exchangeadmin_*.jsonl")
            .Where(f => !Path.GetFileNameWithoutExtension(f).EndsWith("_trace", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal);

        foreach (var line in files.SelectMany(File.ReadAllLines).Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("eventType", out var type) && type.GetString() == "audit")
                events.Add(root.Clone());
        }

        return events;
    }

    public void Dispose()
    {
        GroupDirectory.Dispose();
        OrganizationalUnits.Dispose();
        _renderer.Dispose();
        Progress.Dispose();
        ExoPool.Dispose();
        ExtendedLog.Dispose();
        SqliteConnection.ClearPool(new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, "exchangeadmin.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString()));

        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort: a pooled connection can still hold the file */ }
    }

    // ---- the page shells ----------------------------------------------------------------------

    private interface IMarkupShell
    {
        bool Markup { get; set; }
    }

    private sealed class ModuleConfigHandlers : ModuleConfigPage, IMarkupShell
    {
        public bool Markup { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (Markup)
                base.BuildRenderTree(builder);
        }
    }

    private sealed class AdminSettingsHandlers : AdminSettingsPage, IMarkupShell
    {
        public bool Markup { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (Markup)
                base.BuildRenderTree(builder);
        }

        // Nothing after a render: the page's post-render sweep is gone (docs/DirectoryObjectVerify-Plan.md, slice V1), and this
        // stays so a later one can never ask the directory from here.
        protected override Task OnAfterRenderAsync(bool firstRender) => Task.CompletedTask;
    }

    private sealed class ExchangeOnlineConfigHandlers : ExchangeOnlineConfigPage, IMarkupShell
    {
        public bool Markup { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (Markup)
                base.BuildRenderTree(builder);
        }
    }

    /// <summary>
    /// The directory Module Configuration confirms new group grants with (aud-a66). Each SID it is asked about is
    /// recorded and answered by <see cref="Answer"/>; <see cref="HoldNext"/> holds the next lookups on the worker
    /// thread that asks, until the test releases them. It reaches no directory.
    /// </summary>
    internal sealed class StandInDirectory : IGroupGrantDirectory, IDisposable
    {
        private readonly object _gate = new();
        private readonly List<string> _asked = [];
        private readonly List<ManualResetEventSlim> _releases = [];
        private int _toHold;
        private ManualResetEventSlim? _release;

        /// <summary>What <see cref="ADDirectorySearchService.IsAvailable"/> would say. False: the directory cannot be asked.</summary>
        public bool IsAvailable { get; set; }

        /// <summary>The answer to each lookup. Unavailable unless a test says otherwise, as a directory that cannot be asked.</summary>
        public Func<string, DirectoryValidationResult> Answer { get; set; } = _ => new(DirectoryLookupOutcome.Unavailable, null);

        /// <summary>Set when a held lookup has begun.</summary>
        public ManualResetEventSlim Entered { get; } = new();

        /// <summary>Every SID asked about, in order.</summary>
        public IReadOnlyList<string> Asked
        {
            get { lock (_gate) return [.. _asked]; }
        }

        /// <summary>A directory that holds <paramref name="sid"/>, a group.</summary>
        public static DirectoryValidationResult Group(string sid) =>
            new(DirectoryLookupOutcome.Found, new ADSearchResult(sid, "CN=" + sid, null, null, null, "Group", sid));

        /// <summary>Holds the next <paramref name="lookups"/> lookups until the returned event is set (or the harness is disposed).</summary>
        public ManualResetEventSlim HoldNext(int lookups = 1)
        {
            var release = new ManualResetEventSlim();
            lock (_gate)
            {
                _releases.Add(release);
                _release = release;
                _toHold = lookups;
                Entered.Reset();
            }
            return release;
        }

        public DirectoryValidationResult ValidateGroupSid(string sid)
        {
            ManualResetEventSlim? release = null;
            lock (_gate)
            {
                _asked.Add(sid);
                if (_toHold > 0)
                {
                    _toHold--;
                    release = _release;
                }
            }

            if (release is not null)
            {
                Entered.Set();
                release.Wait(TimeSpan.FromSeconds(60));
            }

            return Answer(sid);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                foreach (var release in _releases)
                    release.Set();
            }
        }
    }

    /// <summary>
    /// The stand-in behind Module Configuration's OU browser (aud-a67 item 10): it answers from the test, records that
    /// it was asked, and can hold an enumeration while a route change loads another module. It reaches no directory.
    /// </summary>
    internal sealed class StandInOrganizationalUnits : IOrganizationalUnitDirectory, IDisposable
    {
        private readonly object _gate = new();
        private readonly List<ManualResetEventSlim> _releases = [];
        private ManualResetEventSlim? _release;

        public bool IsAvailable { get; set; } = true;

        /// <summary>What an enumeration answers.</summary>
        public List<OUEntry> Entries { get; set; } = [];

        /// <summary>Set when a held enumeration has begun.</summary>
        public ManualResetEventSlim Entered { get; } = new();

        public int Enumerations { get; private set; }

        public int CacheDrops { get; private set; }

        /// <summary>Holds the next enumeration until the returned event is set (or the harness is disposed).</summary>
        public ManualResetEventSlim HoldNext()
        {
            var release = new ManualResetEventSlim();
            lock (_gate)
            {
                _releases.Add(release);
                _release = release;
                Entered.Reset();
            }

            return release;
        }

        public List<OUEntry> GetOrganizationalUnits()
        {
            ManualResetEventSlim? release;
            lock (_gate)
            {
                Enumerations++;
                release = _release;
                _release = null;
            }

            if (release is not null)
            {
                Entered.Set();
                release.Wait(TimeSpan.FromSeconds(60));
            }

            return [.. Entries];
        }

        public void InvalidateCache()
        {
            lock (_gate)
                CacheDrops++;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                foreach (var release in _releases)
                    release.Set();
            }
        }
    }

    internal sealed class RecordingNavigation : NavigationManager
    {
        public RecordingNavigation() => Initialize("https://example.test/", "https://example.test/settings");

        public List<string> Navigations { get; } = [];

        protected override void NavigateToCore(string uri, bool forceLoad) => Navigations.Add(uri);
    }

    private sealed class HandlerRenderer() : Renderer(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public void Attach(IComponent component) => AssignRootComponentId(component);

        protected override Task UpdateDisplayAsync(in RenderBatch batch) => Task.CompletedTask;

        protected override void HandleException(Exception exception) => throw exception;
    }

    private sealed class NoNetwork(SettingsPageHarness harness) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref harness._requestsSent);
            throw new InvalidOperationException("this harness has no network");
        }
    }
}
#pragma warning restore BL0005, BL0006
