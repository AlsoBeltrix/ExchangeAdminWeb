using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Components.Pages;
using ExchangeAdminWeb.Models;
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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// aud-a23h. A stand-in Exchange Online for the Migration module: the real <see cref="MigrationService"/> on a real
/// <see cref="ExoConnectionPool"/>, whose connect seam hands out an in-process runspace of stub cmdlets over in-memory
/// migration users, mailboxes and batches, and the Migration page driven through its compiled render tree and its
/// handlers. No Exchange, no directory.
/// </summary>
/// <remarks>
/// The stubs are advanced functions, so -ErrorAction binds as a common parameter and Stop and Ignore do to them what
/// they do to a cmdlet. Each logs the step it was asked to run ("Set-MigrationBatch -CompleteAfter
/// alice@contoso.test"), then fails as <see cref="Failures"/> says - a string is thrown, a factory's ErrorRecord is
/// written - or answers. A lookup for an identity it does not hold writes <see cref="NotFound"/>'s record (kd-89: and
/// rethrows one marked <see cref="Rethrown"/>, as this tenant's module does).
/// </remarks>
internal sealed class MigrationStubExchange : IDisposable
{
    public const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "migration-stub-" + Guid.NewGuid().ToString("N"));
    private readonly IConfiguration _config;
    private readonly ModuleConfigService _moduleConfig;
    private readonly ModuleEnablementService _enablement;
    private readonly OperationTraceService _trace;
    private readonly List<ExoConnectionPool> _pools = [];

    public MigrationStubExchange()
    {
        Directory.CreateDirectory(_directory);
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _directory,
            ["ExchangeOnline:AppId"] = "11111111-1111-1111-1111-111111111111",
            ["ExchangeOnline:Organization"] = "contoso.onmicrosoft.com",
        }).Build();
        var environment = Substitute.For<IWebHostEnvironment>();
        environment.ContentRootPath.Returns(_directory);
        Environment = environment;
        var store = TestConfigStore.Create(_directory);
        var catalog = new ModuleCatalog();
        _moduleConfig = new ModuleConfigService(catalog, environment,
            new ModuleConfigRepository(store), NullLogger<ModuleConfigService>.Instance);
        _enablement = new ModuleEnablementService(catalog, environment, _moduleConfig,
            new ModuleEnablementRepository(store), _config, NullLogger<ModuleEnablementService>.Instance);
        _enablement.SaveEnablement(new Dictionary<string, bool> { [ExoConnectionPool.ConfigModuleKey] = true });
        var log = new JsonlLogService(_config, NullLogger<JsonlLogService>.Instance);
        _trace = new OperationTraceService(_config, log);
        Audit = new AuditService(log, _trace);
    }

    public IWebHostEnvironment Environment { get; }

    public AuditService Audit { get; }

    /// <summary>
    /// How a step fails instead of answering, keyed "step identity" or "step": a string or an exception, thrown - a failure
    /// with nothing in it that says Exchange answered; or a factory, whose record is written - <see cref="Refused"/> is
    /// Exchange's own answer.
    /// </summary>
    public Hashtable Failures { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>Get-MigrationUser -Identity answers these.</summary>
    public Hashtable MigrationUsers { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>Get-MigrationUser -BatchId answers these: batch name to a list of rows.</summary>
    public Hashtable BatchUsers { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>Get-Mailbox -Identity answers these.</summary>
    public Hashtable Mailboxes { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>Get-MigrationBatch answers these; Set-MigrationBatch -CompleteAfter writes their CompleteAfter.</summary>
    public Hashtable Batches { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Switches: SetBatchChangesNothing - Set-MigrationBatch reports success and writes nothing; ReadBackRefused (a factory) -
    /// Get-MigrationBatch refuses a batch once it holds a completion time, so only a read-back fails;
    /// NestedSuppressedError - Remove-BlockedSenderAddress suppresses an error of its own. kd-6: UnblockStalls (a
    /// ManualResetEventSlim) - Remove-BlockedSenderAddress, once it has logged the call, waits on it. aud-a23n: CompleteClearsSchedule -
    /// Complete-MigrationBatch removes the batch's CompleteAfter, so a read-back has none; CompletionStatus (text) - it sets
    /// the batch's Status. kd-73: TraceWindowStalls (a ManualResetEventSlim) - Get-MessageTraceV2, once it has logged the
    /// call, waits on it.
    /// </summary>
    public Hashtable Behaviour { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>Every step a stub was asked to run, in order.</summary>
    public ArrayList Calls { get; } = ArrayList.Synchronized(new ArrayList());

    /// <summary>The record a lookup writes for an identity it does not hold. Defaults to the module's FQID form.</summary>
    public Func<string, ErrorRecord> NotFound { get; set; } = NotFoundByIdentifier;

    /// <summary>
    /// Cmdlets the session does not have: a call to one is PowerShell's CommandNotFoundException. aud-a23o: "OnPrem
    /// &lt;cmdlet&gt;" for one the on-premises session does not have.
    /// </summary>
    public HashSet<string> Missing { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// aud-a23o. Whether a service built from here has an on-premises server to ask (OnPremExchange:ServerUri, read when it is
    /// built). Nothing connects to it: the service's ConnectOnPrem seam defines the on-premises stand-ins in its own runspace
    /// (<see cref="DefineOnPremSession"/>), and Failures["OnPrem Connect"] (a string) makes opening that session throw.
    /// </summary>
    public bool OnPremConfigured { get; set; }

    /// <summary>aud-a23o. Whether the module's on-premises credentials come back; false is the base's "could not be retrieved".</summary>
    public bool OnPremCredentials { get; set; } = true;

    /// <summary>aud-a23o. On-premises Get-Mailbox answers these; any other identity is <see cref="NotFound"/>'s record.</summary>
    public Hashtable OnPremMailboxes { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>aud-a23o. On-premises Get-RemoteMailbox answers these; any other identity is <see cref="NotFound"/>'s record.</summary>
    public Hashtable OnPremRemoteMailboxes { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// RecipientLookupAccuracy S1. On-premises Get-Recipient answers these - a row, or a list of rows for more than one - else
    /// an identity <see cref="OnPremMailboxes"/> holds as a <c>UserMailbox</c>, one <see cref="OnPremRemoteMailboxes"/> holds as
    /// a <c>RemoteUserMailbox</c>, and any other with <see cref="NotFound"/>'s record. So every fixture written for the shared
    /// location read keeps its meaning.
    /// </summary>
    public Hashtable OnPremRecipients { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    private int _onPremSessions;

    /// <summary>RecipientLookupAccuracy S1. How many on-premises sessions the services' ConnectOnPrem seam has opened.</summary>
    public int OnPremSessions => Volatile.Read(ref _onPremSessions);

    /// <summary>aud-a23o. Exchange Online's Get-Recipient answers these (Recipient Lookup's first read).</summary>
    public Hashtable Recipients { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a23j. The Active Directory stand-in's users: Get-ADUser -Filter "UserPrincipalName -eq '...'" answers the rows
    /// held under that UPN (see <see cref="Users"/> and <see cref="DirectoryUser"/>); none when it holds none.
    /// </summary>
    public Hashtable DirectoryUsers { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a23j. Get-ADGroup -Identity answers these: an identity to the group's DN, or to several DNs (aud-a23r: one per
    /// domain that holds a group by that identity). A domain is asked only for the DNs it holds; any other is not found.
    /// </summary>
    public Hashtable DirectoryGroups { get; } = Hashtable.Synchronized(new Hashtable(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// aud-a23r. The forest's domains as Get-ADForest reports them, the host's own first: a directory call that names no
    /// server is answered from it, as a domain controller of the host's domain answers one.
    /// </summary>
    public ArrayList ForestDomains { get; } = ArrayList.Synchronized(new ArrayList { "contoso.test" });

    /// <summary>aud-a23r. The forest's global catalogs as Get-ADForest reports them; none, and the forest reports none.</summary>
    public ArrayList ForestCatalogs { get; } = ArrayList.Synchronized(new ArrayList { "gc1.contoso.test" });

    /// <summary>
    /// aud-a23r. Every user and group lookup with the server it named: "Get-ADUser -Server &lt;server&gt; &lt;identity or
    /// filter&gt;", "Get-ADGroup -Server &lt;server&gt; &lt;identity&gt;".
    /// </summary>
    public ArrayList DirectoryCalls { get; } = ArrayList.Synchronized(new ArrayList());

    public string[] DirectoryCallList() => DirectoryCalls.Cast<string>().ToArray();

    private DirectorySessionPool? _directorySessions;

    /// <summary>
    /// sweep-c item 14. The warm directory sessions the stub service's excluded-group check is lent: one pool for the whole
    /// stand-in, as production's is one for the app, each session a <see cref="DirectoryStandIn"/> with its stub module imported
    /// once when it opens.
    /// </summary>
    internal DirectorySessionPool DirectorySessions =>
        LazyInitializer.EnsureInitialized(ref _directorySessions, () => new DirectorySessionPool(DirectoryStandIn));

    /// <summary>sweep-c item 14. A directory user of <paramref name="domain"/> carrying a mail and proxy addresses of its own.</summary>
    public static PSObject DirectoryUserWithAddresses(string domain, string userPrincipalName, string? mail, string[] proxyAddresses,
        params string[] memberOf) =>
        Row(("UserPrincipalName", userPrincipalName), ("Mail", mail), ("ProxyAddresses", proxyAddresses),
            ("DistinguishedName", UserDn(domain, userPrincipalName)), ("memberOf", memberOf));

    /// <summary>aud-a23j. Saves the Migration module's excluded groups, as the comma-separated setting holds them.</summary>
    public void ExcludeGroups(params string[] groups) =>
        _moduleConfig.SaveModuleConfig("Migration", new Dictionary<string, string> { ["ExcludedADGroups"] = string.Join(",", groups) });

    // ---- the shapes of an error ------------------------------------------------------------------

    /// <summary>
    /// A refusal by the cmdlet itself: the error id of the server and request an error response carries
    /// (<see cref="ExchangeWriteHarness.AnsweredErrorId"/>), which names no exception type, and the category the cmdlet
    /// refused under - an argument that is not valid by default. The category is what makes it a refusal; it is never the
    /// not-found category, so no lookup takes it for "no such object".
    /// </summary>
    public static Func<string, ErrorRecord> Refused(string message, ErrorCategory category = ErrorCategory.InvalidArgument) => identity =>
        new ErrorRecord(new InvalidOperationException(message), ExchangeWriteHarness.AnsweredErrorId, category, identity);

    /// <summary>
    /// An error the service answered with that names no refusal by the cmdlet: the same id of the server and request, and
    /// no category - a failure at the service's edge, a throttling answer. It does not say what became of the command.
    /// </summary>
    public static Func<string, ErrorRecord> ServiceError(string message) => Refused(message, ErrorCategory.NotSpecified);

    /// <summary>
    /// A refusal in the one shape recorded from production (<see cref="NotFoundAsBareText"/> is the same, for a lookup):
    /// Exchange's words as "||message" over a plain exception, no category, the reason "Exception", an id of the server
    /// and request that names no type - written by the module's proxy and rethrown, so the stub rethrows it too. The rule
    /// reads it as an error that names no refusal; a flow Exchange refuses in ordinary use must come out right with it.
    /// </summary>
    public static Func<string, ErrorRecord> RecordedRefusal(string message) => _ => BareText($"||{message}");

    /// <summary>PowerShell's own "not found": the ObjectNotFound category.</summary>
    public static ErrorRecord NotFoundByCategory(string identity) =>
        new(new InvalidOperationException($"No object {identity} exists."), "StubLookup", ErrorCategory.ObjectNotFound, identity);

    /// <summary>Exchange's not-found exception type as the record's reason, under no category.</summary>
    public static ErrorRecord NotFoundByType(string identity) =>
        new(new ManagementObjectNotFoundException($"No object {identity} exists."), "StubLookup", ErrorCategory.NotSpecified, identity);

    /// <summary>The Exchange Online module's form: no category, the exception type in the FQID's FailureCategory.</summary>
    public static ErrorRecord NotFoundByIdentifier(string identity) =>
        new(new InvalidOperationException($"The operation couldn't be performed because object '{identity}' couldn't be found on 'AB1PR01MB0001.PROD.OUTLOOK.COM'."),
            "[Server=AB1PR01MB0001,RequestId=00000000-0000-0000-0000-000000000000,TimeStamp=10/22/2026 12:00:00 PM] "
            + "[FailureCategory=Cmdlet-ManagementObjectNotFoundException] 2B5E15D7,Microsoft.Exchange.Management.RecipientTasks.GetMailbox",
            ErrorCategory.NotSpecified, identity);

    /// <summary>
    /// kd-89. The form this tenant's Exchange Online module throws, as its logs record it (prod app-20261012.log 12:08:23,
    /// dev app-20261023.log 04:35:13): Exchange's sentence as bare text over a plain System.Exception, no category, the
    /// reason "Exception", an error id of the server and request that names no exception type. The module's proxy writes
    /// that record and rethrows it (`throw $_`), so a lookup given this record does the same: what reaches the caller is a
    /// RuntimeException a throw statement raised - the shape none of the structural tests reads.
    /// </summary>
    public static ErrorRecord NotFoundAsBareText(string identity) =>
        BareText($"||The operation couldn't be performed because object '{identity}' couldn't be found on 'AB1PR01MB0001.PROD.OUTLOOK.COM'.");

    /// <summary>
    /// kd-89. The same form, its sentence naming <paramref name="other"/> whatever was asked - the shape of the dev line,
    /// where a grant's TRUSTEE could not be found.
    /// </summary>
    public static Func<string, ErrorRecord> NotFoundNaming(string other) => _ =>
        BareText($"||The operation couldn't be performed because object '{other}' couldn't be found on 'AB1PR01MB0001.PROD.OUTLOOK.COM'.");

    /// <summary>kd-89. The mark on a record the stand-in's lookups rethrow, as the module's proxy does, after writing it.</summary>
    public const string Rethrown = "kd-89 rethrown";

    private static ErrorRecord BareText(string message)
    {
        var exception = new Exception(message);
        exception.Data[Rethrown] = true;
        return new ErrorRecord(exception,
            "[Server=AB1PR01MB0001,RequestId=00000000-0000-0000-0000-000000000000,TimeStamp=Fri, 30 Oct 2026 12:00:00 GMT]",
            ErrorCategory.NotSpecified, null);
    }

    /// <summary>Named like Exchange's: a record whose reason is this type is Exchange saying there is no such object.</summary>
    public sealed class ManagementObjectNotFoundException(string message) : Exception(message);

    /// <summary>
    /// aud-a68, kd-14. A failure as PowerShell makes one under -ErrorAction Stop: a stand-in that writes the error, called
    /// with Stop, so it is an ActionPreferenceStopException whose message puts "The running command stopped because ..." in
    /// front of the error as written - what a live Connect-ExchangeOnline failure is, and what the error-text helper reads.
    /// </summary>
    public static Exception StopFailure(string message)
    {
        using var ps = PowerShell.Create();
        ps.AddScript("""
            param([string] $Text)
            function Connect-StandIn {
                [CmdletBinding()]
                param([string] $Text)
                $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new([System.InvalidOperationException]::new($Text), 'StubConnect', [System.Management.Automation.ErrorCategory]::NotSpecified, $null))
            }
            Connect-StandIn -Text $Text -ErrorAction Stop
            """).AddArgument(message);
        var failure = Assert.ThrowsAny<RuntimeException>(() => ps.Invoke());
        Assert.StartsWith("The running command stopped", failure.Message, StringComparison.Ordinal);
        return failure;
    }

    /// <summary>aud-a23j. The Active Directory module's "no such object", as Get-ADGroup -Identity writes it.</summary>
    public static ErrorRecord DirectoryNotFound(string identity) => DirectoryNotFoundIn(identity, "contoso.test");

    /// <summary>aud-a23r. The same, from a domain controller of <paramref name="domain"/>.</summary>
    public static ErrorRecord DirectoryNotFoundIn(string identity, string domain) =>
        new(new InvalidOperationException($"Cannot find an object with identity: '{identity}' under: '{DomainDn(domain)}'."),
            "ActiveDirectoryCmdlet:Microsoft.ActiveDirectory.Management.ADIdentityNotFoundException,Microsoft.ActiveDirectory.Management.Commands.GetADGroup",
            ErrorCategory.ObjectNotFound, identity);

    /// <summary>aud-a23r. "contoso.test" as "DC=contoso,DC=test".</summary>
    public static string DomainDn(string domain) => string.Join(",", domain.Split('.').Select(label => "DC=" + label));

    // ---- rows ------------------------------------------------------------------------------------

    public static PSObject Row(params (string Name, object? Value)[] fields)
    {
        var row = new PSObject();
        foreach (var (name, value) in fields)
            row.Properties.Add(new PSNoteProperty(name, value));
        return row;
    }

    public static PSObject CloudMailbox(string address) => Row(("PrimarySmtpAddress", address), ("RecipientTypeDetails", "UserMailbox"));

    /// <summary>aud-a23j. A directory user and the DNs its memberOf reports. aud-a23r: in the host's domain, contoso.test.</summary>
    public static PSObject DirectoryUser(string userPrincipalName, params string[] memberOf) =>
        DirectoryUserIn("contoso.test", userPrincipalName, memberOf);

    /// <summary>aud-a23r. A directory user of <paramref name="domain"/>, its DN under that domain's DN.</summary>
    public static PSObject DirectoryUserIn(string domain, string userPrincipalName, params string[] memberOf) =>
        Row(("UserPrincipalName", userPrincipalName), ("DistinguishedName", UserDn(domain, userPrincipalName)), ("memberOf", memberOf));

    /// <summary>aud-a23r. The DN <see cref="DirectoryUserIn"/> gives a user.</summary>
    public static string UserDn(string domain, string userPrincipalName) =>
        $"CN={userPrincipalName.Split('@')[0]},OU=Users,{DomainDn(domain)}";

    /// <summary>aud-a23j. The rows Get-ADUser answers for one UPN, for <see cref="DirectoryUsers"/>.</summary>
    public static List<object> Users(params PSObject[] rows) => [.. rows];

    /// <param name="status">aud-a23n. The batch's Status; null leaves the property out, as a row that reports none.</param>
    public static PSObject Batch(string name, object? completeAfter = null, string? status = "Synced")
    {
        var row = Row(("Identity", name), ("TotalCount", 1), ("CompleteAfter", completeAfter));
        if (status is not null)
            row.Properties.Add(new PSNoteProperty("Status", status));
        return row;
    }

    public string[] CallList() => Calls.Cast<string>().ToArray();

    // ---- the service and the page ----------------------------------------------------------------

    public OperationTraceService Trace => _trace;

    /// <summary>
    /// aud-a68. What opening the connection throws when a pool is built not to connect; unset, "the Exchange Online sign-in
    /// could not be completed". The live connect runs Connect-ExchangeOnline under -ErrorAction Stop and rethrows what it
    /// throws, so a test can hand it PowerShell's own ActionPreferenceStopException.
    /// </summary>
    public Exception? ConnectFailure { get; set; }

    /// <summary>
    /// kd-33. How many connections open before every later one fails as <see cref="ConnectFailure"/> says; unset, all do. One:
    /// a write whose first attempt reaches its command and whose retry then cannot sign in.
    /// </summary>
    public int? ConnectsAllowed { get; set; }

    private int _connects;

    /// <summary>
    /// Runs first in every connect of a pool built without its own <c>beforeConnect</c> - the service's own: where a test
    /// withdraws the operator's permission once the page has asked it and before the service's write asks it again.
    /// </summary>
    public Action? WhileConnecting { get; set; }

    /// <param name="connects">False: opening the connection throws, before any cmdlet runs.</param>
    /// <param name="beforeConnect">kd-6. Runs first in every connect, so a test can hold a borrow there - before anything is sent.</param>
    public ExoConnectionPool Pool(bool connects = true, Action? beforeConnect = null)
    {
        var pool = new ExoConnectionPool(_config, _moduleConfig, _enablement,
            NullLogger<ExoConnectionPool>.Instance, _trace, (_, generation, _) =>
            {
                (beforeConnect ?? WhileConnecting)?.Invoke();
                if (!connects || Interlocked.Increment(ref _connects) > (ConnectsAllowed ?? int.MaxValue))
                    throw ConnectFailure ?? new InvalidOperationException("the Exchange Online sign-in could not be completed");
                return StandIn(generation);
            });
        _pools.Add(pool);
        return pool;
    }

    /// <param name="connects">False: opening the connection throws, before any cmdlet runs.</param>
    /// <param name="logger">The service's log; unset, one that keeps nothing. A test hands in one that fails, for a throw out of the service once a write was sent.</param>
    public MigrationService Service(bool connects = true, Microsoft.Extensions.Logging.ILogger<MigrationService>? logger = null) =>
        new StubMigrationService(this, connects, logger);

    /// <summary>
    /// aud-a23j. The real service, its Active Directory session the stand-in's: <see cref="DirectoryStandIn"/>, a runspace of
    /// stub Import-Module, Get-ADUser and Get-ADGroup over <see cref="DirectoryUsers"/> and <see cref="DirectoryGroups"/>,
    /// failing as <see cref="Failures"/> says, like the Exchange stubs. No directory. aud-a23m: with <see cref="Protection"/>
    /// set, its protected-principal check is the stand-in's too; unset, it has none, and that check fails closed.
    /// </summary>
    internal sealed class StubMigrationService(MigrationStubExchange exchange, bool connects, Microsoft.Extensions.Logging.ILogger<MigrationService>? logger = null)
        : MigrationService(exchange.ServiceConfig(), exchange.Pool(connects), null!, logger ?? NullLogger<MigrationService>.Instance,
            exchange._moduleConfig, null!, exchange._trace,
            exchange.Protection is null ? null! : exchange.ProtectionStandIn(),
            exchange.Protection is null ? null! : exchange.Servicers())
    {
        internal override DirectorySessionPool DirectorySessions => exchange.DirectorySessions;

        // aud-a23o. The on-premises seams: no Delinea, no remote session.
        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default) =>
            exchange.DefineOnPremSession(ps);

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            exchange.OnPremCredentialsFor(purpose);
    }

    /// <summary>aud-a23o. The real Recipient Lookup service over the same stand-ins: Exchange Online in the pool, on-premises in its seams.</summary>
    /// <param name="connects">aud-a68. False: opening the Exchange Online connection throws, before any cmdlet runs.</param>
    /// <param name="credentials">
    /// kd-37. The on-premises credentials through this module credential lookup, as the live service fetches them; unset, the
    /// stand-in's (<see cref="OnPremCredentials"/>, <see cref="Failures"/>).
    /// </param>
    public RecipientLookupService RecipientLookup(bool connects = true, ModuleCredentialService? credentials = null) =>
        new StubRecipientLookupService(this, connects, credentials);

    internal sealed class StubRecipientLookupService(MigrationStubExchange exchange, bool connects, ModuleCredentialService? credentials)
        : RecipientLookupService(exchange.Pool(connects), null!, NullLogger<RecipientLookupService>.Instance, exchange.ServiceConfig(), credentials!, exchange._trace)
    {
        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default) =>
            exchange.DefineOnPremSession(ps);

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            _moduleCredentials is null ? exchange.OnPremCredentialsFor(purpose) : base.GetModuleCredentialsAsync(purpose, cancellationToken); // the base holds what was passed, so nothing is captured twice
    }

    /// <summary>kd-37. A module credential lookup over this stand-in's module settings, the module's secret ID saved first.</summary>
    /// <param name="secretId">kd-61. Null saves none, so the lookup refuses before it reaches the vault.</param>
    public ModuleCredentialService Credentials(string moduleId, DelineaService vault, int? secretId)
    {
        _moduleConfig.SaveModuleConfig(moduleId, secretId is { } id
            ? new Dictionary<string, string> { ["DelineaSecretId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture) }
            : []);
        return new ModuleCredentialService(_moduleConfig, vault, NullLogger<ModuleCredentialService>.Instance);
    }

    // aud-a23o. The configuration a service is built with: the stand-in's, plus an on-premises server only when asked for.
    private IConfiguration ServiceConfig() => OnPremConfigured
        ? new ConfigurationBuilder().AddConfiguration(_config)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["OnPremExchange:ServerUri"] = "https://exchange.contoso.test/PowerShell/" })
            .Build()
        : _config;

    // kd-14: Failures["OnPrem Credentials <purpose>"] fails one read's credentials - an exception thrown as it is, a string as
    // an InvalidOperationException - so the location read ("on-prem mailbox location check") and the size read ("on-prem
    // mailbox size check") can fail apart.
    private Task<(string username, string password, string domain)?> OnPremCredentialsFor(string purpose) =>
        Failures[$"OnPrem Credentials {purpose}"] switch
        {
            Exception failure => Task.FromException<(string username, string password, string domain)?>(failure),
            string refused => Task.FromException<(string username, string password, string domain)?>(new InvalidOperationException(refused)),
            _ => Task.FromResult<(string username, string password, string domain)?>(OnPremCredentials ? ("svc-migration", "not-a-secret", "CONTOSO") : null),
        };

    /// <summary>
    /// aud-a23o. What the services' ConnectOnPrem seam does here: in the service's own on-premises runspace, an Invoke-Command
    /// that runs the remote script locally, a Remove-PSSession, and the on-premises Get-MailboxStatistics, Get-Mailbox,
    /// Get-RemoteMailbox and (RecipientLookupAccuracy S1) Get-Recipient (<see cref="OnPremStubs"/>), logged as "OnPrem
    /// &lt;cmdlet&gt;" and failing as Failures["OnPrem &lt;cmdlet&gt;[ -Archive]"] says; then a marker session.
    /// Failures["OnPrem Connect"] throws instead, as a session that cannot be opened. kd-58: Behaviour["Cancel OnPrem Connect"],
    /// a CancellationTokenSource, is cancelled once the session is open - the operator's cancel arriving as the connect ends.
    /// </summary>
    internal void DefineOnPremSession(PowerShell ps)
    {
        Interlocked.Increment(ref _onPremSessions);
        if (Failures["OnPrem Connect"] is string refused)
            throw new InvalidOperationException(refused);

        var proxy = ps.Runspace.SessionStateProxy;
        proxy.SetVariable("Failures", Failures);
        proxy.SetVariable("Calls", Calls);
        proxy.SetVariable("Behaviour", Behaviour);
        proxy.SetVariable("NotFound", NotFound);
        proxy.SetVariable("OnPremMailboxes", OnPremMailboxes);
        proxy.SetVariable("OnPremRemoteMailboxes", OnPremRemoteMailboxes);
        proxy.SetVariable("OnPremRecipients", OnPremRecipients);

        var definitions = new System.Text.StringBuilder();
        definitions.AppendLine("function global:Invoke-Command { [CmdletBinding()] param($Session, [scriptblock] $ScriptBlock, [object[]] $ArgumentList) & $ScriptBlock @ArgumentList }");
        definitions.AppendLine("function global:Remove-PSSession { param($Session) }");
        definitions.AppendLine($"function global:Write-StandInRecord {{ {WriteStandInRecord} }}");
        foreach (var (name, parameters, answer) in OnPremStubs)
        {
            if (!Missing.Contains("OnPrem " + name))
                definitions.AppendLine($"function global:{name} {{\n{Stub(name, parameters, answer, "OnPrem " + name)}\n}}");
        }

        using var init = PowerShell.Create();
        init.Runspace = ps.Runspace;
        init.AddScript(definitions.ToString());
        init.Invoke();
        if (init.HadErrors)
            throw new InvalidOperationException("the on-premises stand-ins could not be defined: " + string.Join(" | ", init.Streams.Error.Select(e => e.ToString())));
        proxy.SetVariable("onpremSession", "stand-in-session");
        if (Behaviour["Cancel OnPrem Connect"] is CancellationTokenSource cancel)
            cancel.Cancel();
    }

    // aud-a23o. On-premises Exchange. Get-MailboxStatistics reports Behaviour["OnPremMailboxSize"] / ["OnPremArchiveSize"] as
    // the TotalItemSize (null: no row), else 2.5 GB and 512 MB; Behaviour["OnPremNoArchive"]: the archive read is
    // NotFound's record. aud-a68: Behaviour["OnPremStatisticsCancelled"]: a cancellation, which the size read's own catches
    // let through, so the read throws as a whole.
    private static readonly (string Name, string Parameters, string Answer)[] OnPremStubs =
    [
        ("Get-MailboxStatistics", "[string] $Identity, [switch] $Archive", $$"""
            if ($Behaviour['OnPremStatisticsCancelled']) { throw [System.OperationCanceledException]::new('the on-premises size read was cancelled') }
            if ($Archive -and $Behaviour['OnPremNoArchive']) { {{Lookup}}; return }
            $key = if ($Archive) { 'OnPremArchiveSize' } else { 'OnPremMailboxSize' }
            if ($Behaviour.ContainsKey($key)) { if ($null -ne $Behaviour[$key]) { [pscustomobject]@{ TotalItemSize = $Behaviour[$key] } }; return }
            if ($Archive) { [pscustomobject]@{ TotalItemSize = '512 MB (536,870,912 bytes)' } } else { [pscustomobject]@{ TotalItemSize = '2.5 GB (2,684,354,560 bytes)' } }
            """),
        ("Get-Mailbox", "[string] $Identity", $$"""
            if ($OnPremMailboxes.ContainsKey($Identity)) { return $OnPremMailboxes[$Identity] }
            {{Lookup}}
            """),
        ("Get-RemoteMailbox", "[string] $Identity", $$"""
            if ($OnPremRemoteMailboxes.ContainsKey($Identity)) { return $OnPremRemoteMailboxes[$Identity] }
            {{Lookup}}
            """),
        // RecipientLookupAccuracy S1: Recipient Lookup's own on-premises read (OnPremRecipients).
        ("Get-Recipient", "[string] $Identity", $$"""
            if ($OnPremRecipients.ContainsKey($Identity)) { return $OnPremRecipients[$Identity] }
            if ($OnPremMailboxes.ContainsKey($Identity)) { return [pscustomobject]@{ RecipientType = 'UserMailbox'; RecipientTypeDetails = 'UserMailbox' } }
            if ($OnPremRemoteMailboxes.ContainsKey($Identity)) { return [pscustomobject]@{ RecipientType = 'MailUser'; RecipientTypeDetails = 'RemoteUserMailbox' } }
            {{Lookup}}
            """),
        // A read of an account's permission entries, as Get-Mailbox | Get-ADPermission makes it. Nothing here makes
        // one: it answers nothing, and is here so that a read that was sent shows in the call list.
        ("Get-ADPermission", "[Parameter(ValueFromPipeline = $true)] $InputObject", ""),
    ];

    /// <summary>
    /// aud-a23m. The protected-principal check's answer per target, when set: "protected", "unavailable", "ambiguous" or
    /// "failed"; anything else, or none, is clear. The key "*" answers for a target not listed.
    /// </summary>
    public Hashtable? Protection { get; set; }

    private ProtectedPrincipalService ProtectionStandIn() =>
        new StubProtectedPrincipals(this, Environment, _config, _moduleConfig, TestConfigStore.CreateProtectedPrincipal(_directory));

    private AttributeEditorHarness.SwitchableStore? _sectionStore;

    /// <summary>
    /// The section-access store the servicer entry is read from; its reads can be made to fail. Until
    /// <see cref="SetServicers"/> names one, no servicer group is granted, so a protected target is refused. Something is
    /// always written, so the access store counts as configured and no legacy fallback applies (ppsvc-1).
    /// </summary>
    public AttributeEditorHarness.SwitchableStore SectionStore
    {
        get
        {
            if (_sectionStore is null)
            {
                _sectionStore = new AttributeEditorHarness.SwitchableStore(TestConfigStore.Create(_directory));
                SetServicers();
            }

            return _sectionStore;
        }
    }

    /// <summary>Migration's servicer entry, as an administrator editing it sets it: the groups that may service a protected mailbox.</summary>
    public void SetServicers(params string[] groups) =>
        new SectionAccessRepository(SectionStore).SaveAll(new Dictionary<string, string[]>
        {
            ["Migration"] = ["S-1-5-21-1-2-3-500"],
            [ProtectedPrincipalServicerService.SectionKeyFor("Migration")] = groups,
        });

    private ProtectedPrincipalServicerService Servicers()
    {
        var access = new SectionAccessRepository(SectionStore);
        var sectionAccess = new SectionAccessService(_config, NullLogger<SectionAccessService>.Instance, Environment, new ModuleCatalog(), access);
        return new ProtectedPrincipalServicerService(sectionAccess, NullLogger<ProtectedPrincipalServicerService>.Instance);
    }

    /// <summary>aud-a23m. A protected-principal check that answers from <see cref="Protection"/>; no directory.</summary>
    private sealed class StubProtectedPrincipals(MigrationStubExchange exchange, IWebHostEnvironment environment, IConfiguration config,
        ModuleConfigService moduleConfig, ProtectedPrincipalRepository repository)
        : ProtectedPrincipalService(environment, config, moduleConfig, repository, null!, NullLogger<ProtectedPrincipalService>.Instance)
    {
        private string Verdict(string identity) =>
            (exchange.Protection?[identity] ?? exchange.Protection?["*"]) as string ?? "clear";

        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)> ResolveWithExchangeFallbackAsync(string identity) =>
            Task.FromResult<(ResolvedDirectoryPrincipal?, ResolutionStatus)>(Verdict(identity) switch
            {
                "unavailable" => (null, ResolutionStatus.Unavailable),
                "ambiguous" => (null, ResolutionStatus.Ambiguous),
                _ => (new ResolvedDirectoryPrincipal("AD", identity, identity, null, identity, null, null, null), ResolutionStatus.Resolved),
            });

        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target) =>
            Task.FromResult(Verdict(target.UserPrincipalName) switch
            {
                "protected" => ProtectedPrincipalResult.Protected("protected for the test", "a test rule"),
                "failed" => ProtectedPrincipalResult.Failed("the protection rules could not be read"),
                _ => ProtectedPrincipalResult.NotProtected(),
            });
    }

    /// <summary>aud-a23m. An admin notification that records what it was asked to send, and throws when told to.</summary>
    public RecordingEmail Email(bool throws = false) => new(_config, throws);

    internal sealed class RecordingEmail(IConfiguration config, bool throws) : EmailService(config, NullLogger<EmailService>.Instance)
    {
        private readonly List<AdminMail> _mails = [];

        /// <summary>
        /// One administrators' notification as the page asked for it: its rows in the order given, and whether it was sent
        /// as an outcome that is not known (its subject then says NOT CONFIRMED rather than FAILED).
        /// </summary>
        public sealed record AdminMail(string Action, bool Success, string Ticket, IReadOnlyList<string> Rows, string? Error, bool OutcomeUnknown = false);

        /// <summary>Every notification, in the order sent.</summary>
        public IReadOnlyList<AdminMail> Mails
        {
            get { lock (_mails) return _mails.ToList(); }
        }

        public IReadOnlyList<string> Sent => Mails.Select(mail => mail.Action).ToList();

        /// <summary>Each notification's Options row (empty when it has none), in the order sent.</summary>
        public IReadOnlyList<string> Notes => Mails
            .Select(mail => mail.Rows.FirstOrDefault(row => row.StartsWith("Options=", StringComparison.Ordinal))?["Options=".Length..] ?? "")
            .ToList();

        // Only the row-shaped notification is recorded: a page that sent the mailbox-permission shape sends nothing here.
        public override Task SendAdminNotificationAsync(string performedBy, string ipAddress, string action, bool success,
            string ticketNumber, IReadOnlyDictionary<string, string> details, string? errorDetail = null, bool outcomeUnknown = false)
        {
            lock (_mails)
                _mails.Add(new AdminMail(action, success, ticketNumber, details.Select(row => $"{row.Key}={row.Value}").ToList(), errorDetail, outcomeUnknown));
            return throws
                ? Task.FromException(new InvalidOperationException("the mail relay refused the message"))
                : Task.CompletedTask;
        }
    }

    // aud-a23r. A forest: Get-ADForest reports ForestCatalogs and ForestDomains. A user search on a catalog (a server on port
    // 3268) with an empty -SearchBase answers every domain's users as the catalog's partial copy - no memberOf; with no base
    // it starts at the catalog's own domain partition, as the AD cmdlets do, and answers only the host's domain's (the
    // first of ForestDomains, the catalog's own). One on a domain answers that domain's only; a read by DN answers on the
    // DN's own domain only. A search that states a base is recorded with it. Get-ADGroup answers, on a domain, the groups that
    // domain holds under the identity, else the AD module's not-found; Failures["Get-ADGroup <identity> @<domain>"] fails one
    // domain's. A call that names no server is the host's domain's, the first of ForestDomains.
    private static readonly (string Name, string Parameters, string Answer)[] DirectoryStubs =
    [
        ("Import-Module", "[string] $Name", ""),
        ("Get-ADForest", "", """
            [pscustomobject]@{ GlobalCatalogs = @($ForestCatalogs); Domains = @($ForestDomains) }
            """),
        ("Get-ADUser", "[string] $Filter, [string] $LDAPFilter, [object] $Properties, [string] $Server, [string] $Identity, [string] $SearchBase", """
            $stated = $PSBoundParameters.ContainsKey('SearchBase')
            $null = $DirectoryCalls.Add("Get-ADUser -Server $Server$(if ($stated) { " -SearchBase '$SearchBase'" }) $(if ($Identity) { $Identity } elseif ($LDAPFilter) { $LDAPFilter } else { $Filter })")
            $wholeForest = $stated -and $SearchBase -eq ''
            if ($Identity) {
                foreach ($rows in $DirectoryUsers.Values) { foreach ($row in $rows) {
                    if ([string]$row.DistinguishedName -ieq $Identity -and (Get-StandInDomain ([string]$row.DistinguishedName)) -ieq $Server) { return $row }
                } }
                $PSCmdlet.WriteError($DirectoryNotFoundIn.Invoke($Identity, $Server)); return
            }
            $scope = if ($Server) { $Server } else { [string]$ForestDomains[0] }
            $rows = @()
            if ($LDAPFilter -match '^\(\|\(userPrincipalName=(.*?)\)\(mail=(.*?)\)\(proxyAddresses=(.*?)\)\)$') {
                # sweep-c item 14: each term of the filter as LDAP reads it - the UPN, the mail, a proxy address (without
                # case) - over every user held.
                $upnTerm = $Matches[1]; $mailTerm = $Matches[2]; $proxyTerm = $Matches[3]
                $rows = @(foreach ($held in $DirectoryUsers.Values) { foreach ($row in $held) {
                    if ([string]$row.UserPrincipalName -ieq $upnTerm -or ($null -ne $row.Mail -and [string]$row.Mail -ieq $mailTerm) -or @($row.ProxyAddresses | Where-Object { [string]$_ -ieq $proxyTerm }).Count -gt 0) { $row }
                } })
            } else {
                $upn = $null
                if ($Filter -match '^UserPrincipalName -eq ''(.*)''$') { $upn = $Matches[1] -replace "''", "'" }
                if ($null -eq $upn -or -not $DirectoryUsers.ContainsKey($upn)) { return }
                $rows = @($DirectoryUsers[$upn])
            }
            foreach ($row in $rows) {
                if ($Server -like '*:3268') {
                    if ($wholeForest -or (Get-StandInDomain ([string]$row.DistinguishedName)) -ieq [string]$ForestDomains[0]) {
                        [pscustomobject]@{ UserPrincipalName = $row.UserPrincipalName; DistinguishedName = $row.DistinguishedName }
                    }
                }
                elseif ((Get-StandInDomain ([string]$row.DistinguishedName)) -ieq $scope) { $row }
            }
            """),
        ("Get-ADGroup", "[string] $Identity, [string] $Server", """
            $null = $DirectoryCalls.Add("Get-ADGroup -Server $Server $Identity")
            $scope = if ($Server) { $Server } else { [string]$ForestDomains[0] }
            $refusal = $Failures["Get-ADGroup $Identity @$scope"]
            if ($null -ne $refusal) { if ($refusal -is [string]) { throw $refusal }; $PSCmdlet.WriteError($refusal.Invoke([string]$Identity)); return }
            $found = @(if ($DirectoryGroups.ContainsKey($Identity)) { foreach ($dn in @($DirectoryGroups[$Identity])) { if ((Get-StandInDomain ([string]$dn)) -ieq $scope) { [pscustomobject]@{ DistinguishedName = $dn } } } })
            if ($found.Count -gt 0) { return $found }
            $PSCmdlet.WriteError($DirectoryNotFoundIn.Invoke([string]$Identity, $scope))
            """),
    ];

    // aud-a23r. The domain a DN names, from its DC= labels.
    private const string StandInDomain = """
        param([string] $DistinguishedName)
        @($DistinguishedName -split ',' | Where-Object { $_ -match '^\s*DC=' } | ForEach-Object { ($_ -replace '^\s*DC=', '').Trim() }) -join '.'
        """;

    private Runspace DirectoryStandIn()
    {
        var state = InitialSessionState.CreateDefault2();
        state.Variables.Add(new SessionStateVariableEntry("Failures", Failures, null));
        state.Variables.Add(new SessionStateVariableEntry("Calls", Calls, null));
        state.Variables.Add(new SessionStateVariableEntry("DirectoryUsers", DirectoryUsers, null));
        state.Variables.Add(new SessionStateVariableEntry("DirectoryGroups", DirectoryGroups, null));
        state.Variables.Add(new SessionStateVariableEntry("ForestDomains", ForestDomains, null));
        state.Variables.Add(new SessionStateVariableEntry("ForestCatalogs", ForestCatalogs, null));
        state.Variables.Add(new SessionStateVariableEntry("DirectoryCalls", DirectoryCalls, null));
        state.Variables.Add(new SessionStateVariableEntry("DirectoryNotFoundIn", (Func<string, string, ErrorRecord>)DirectoryNotFoundIn, null));
        state.Commands.Add(new SessionStateFunctionEntry("Get-StandInDomain", StandInDomain));
        foreach (var (name, parameters, answer) in DirectoryStubs)
            state.Commands.Add(new SessionStateFunctionEntry(name, Stub(name, parameters, answer)));
        return RunspaceFactory.CreateRunspace(state);
    }

    private PooledRunspace StandIn(long generation)
    {
        var state = InitialSessionState.CreateDefault2();
        state.Variables.Add(new SessionStateVariableEntry("Failures", Failures, null));
        state.Variables.Add(new SessionStateVariableEntry("MigrationUsers", MigrationUsers, null));
        state.Variables.Add(new SessionStateVariableEntry("BatchUsers", BatchUsers, null));
        state.Variables.Add(new SessionStateVariableEntry("Mailboxes", Mailboxes, null));
        state.Variables.Add(new SessionStateVariableEntry("Recipients", Recipients, null));
        state.Variables.Add(new SessionStateVariableEntry("Batches", Batches, null));
        state.Variables.Add(new SessionStateVariableEntry("Behaviour", Behaviour, null));
        state.Variables.Add(new SessionStateVariableEntry("Calls", Calls, null));
        state.Variables.Add(new SessionStateVariableEntry("NotFound", NotFound, null));
        state.Commands.Add(new SessionStateFunctionEntry("Disconnect-ExchangeOnline",
            "[CmdletBinding()] param($ConnectionId, [switch] $Confirm)"));
        state.Commands.Add(new SessionStateFunctionEntry("Write-StandInRecord", WriteStandInRecord));
        state.Commands.Add(new SessionStateFunctionEntry("Resolve-StandInBatch", ResolveStandInBatch));

        foreach (var (name, parameters, answer) in Stubs)
        {
            if (!Missing.Contains(name))
                state.Commands.Add(new SessionStateFunctionEntry(name, Stub(name, parameters, answer)));
        }

        var runspace = RunspaceFactory.CreateRunspace(state);
        runspace.Open();
        var powershell = PowerShell.Create();
        powershell.Runspace = runspace;
        return new PooledRunspace(runspace, powershell, generation);
    }

    // kd-89: a record marked Rethrown (NotFoundAsBareText) is written by a nested function and rethrown by the stub's catch,
    // as the Exchange Online module's proxy does (Write-ErrorMessage writes, its caller's catch runs `throw $_`); under Stop
    // the caller gets the throw statement's RuntimeException, under Ignore nothing. A function's catch never sees its own
    // WriteError's stop, hence the nested writer.
    private const string Lookup = "$record = $NotFound.Invoke([string]$Identity); if ($record.Exception.Data.Contains('" + Rethrown
        + "')) { try { Write-StandInRecord -Record $record } catch { throw $_ } } else { $PSCmdlet.WriteError($record) }";

    // kd-89. The nested writer Lookup rethrows from.
    private const string WriteStandInRecord = "[CmdletBinding()] param($Record) $PSCmdlet.WriteError($Record)";

    // The name a batch is held under, for an identity that is its name or its BatchGuid; the identity itself otherwise.
    private const string ResolveStandInBatch = """
        param([string] $Identity)
        foreach ($name in @($Batches.Keys)) { $guid = $Batches[$name].BatchGuid; if ($null -ne $guid -and [string]$guid -ieq $Identity) { return $name } }
        $Identity
        """;

    /// <summary>The BatchGuid of the batch held under <paramref name="name"/>, as a create made it and its follow-ups name it.</summary>
    public string BatchGuidOf(string name) => ((PSObject)Batches[name]!).Properties["BatchGuid"].Value.ToString()!;

    private static readonly (string Name, string Parameters, string Answer)[] Stubs =
    [
        ("Get-MigrationUser", "[string] $Identity, [string] $BatchId, [string] $ResultSize", $$"""
            if ($BatchId) { if ($BatchUsers.ContainsKey($BatchId)) { foreach ($row in $BatchUsers[$BatchId]) { $row } }; return }
            if (-not $Identity) { foreach ($row in $MigrationUsers.Values) { $row }; return }
            if ($MigrationUsers.ContainsKey($Identity)) { return $MigrationUsers[$Identity] }
            {{Lookup}}
            """),
        ("Get-Mailbox", "[string] $Identity", $$"""
            if ($Mailboxes.ContainsKey($Identity)) { return $Mailboxes[$Identity] }
            {{Lookup}}
            """),
        ("Get-Recipient", "[string] $Identity", $$"""
            if ($Recipients.ContainsKey($Identity)) { return $Recipients[$Identity] }
            {{Lookup}}
            """),
        ("Get-MigrationBatch", "[string] $Identity", $$"""
            if (-not $Identity) { foreach ($row in $Batches.Values) { $row }; return }
            if ($null -ne $Behaviour['ReadBackRefused'] -and $Batches.ContainsKey($Identity) -and $null -ne $Batches[$Identity].CompleteAfter) {
                $PSCmdlet.WriteError($Behaviour['ReadBackRefused'].Invoke([string]$Identity)); return
            }
            if ($Batches.ContainsKey($Identity)) { return $Batches[$Identity] }
            {{Lookup}}
            """),
        ("Set-MigrationBatch", "[string] $Identity, [object] $ApproveSkippedItems, [object] $CompleteAfter", $$"""
            $held = Resolve-StandInBatch $Identity
            if (-not $Batches.ContainsKey($held)) { {{Lookup}}; return }
            if ($PSBoundParameters.ContainsKey('CompleteAfter') -and -not $Behaviour['SetBatchChangesNothing']) {
                $Batches[$held].CompleteAfter = $CompleteAfter
            }
            """),
        ("Set-MigrationUser", "[string] $Identity, [object] $ApproveSkippedItems, [object] $CompleteAfter, [switch] $Confirm", ""),
        ("Set-MoveRequest", "[string] $Identity, [object] $SkippedItemApprovalTime", ""),
        ("Resume-MoveRequest", "[string] $Identity", ""),
        ("Complete-MigrationBatch", "[string] $Identity, [switch] $Confirm", $$"""
            if (-not $Batches.ContainsKey($Identity)) { {{Lookup}}; return }
            if ($Behaviour['CompleteClearsSchedule']) { $Batches[$Identity].PSObject.Properties.Remove('CompleteAfter') }
            if ($Behaviour['CompletionStatus']) { $Batches[$Identity].Status = [string]$Behaviour['CompletionStatus'] }
            """),
        // A batch addressed by a GUID no batch held carries is Exchange's not-found; by a name, it answers as before.
        ("Start-MigrationBatch", "[string] $Identity, [switch] $Confirm", $$"""
            $parsed = [guid]::Empty
            if ([guid]::TryParse($Identity, [ref] $parsed) -and -not $Batches.ContainsKey((Resolve-StandInBatch $Identity))) { {{Lookup}}; return }
            """),
        // A read of a mailbox's Send As entries in Exchange Online. Nothing here makes one: it answers nothing, and is
        // here so that a read that was sent shows in the call list.
        ("Get-RecipientPermission", "[string] $Identity, [string] $AccessRights, [string] $Trustee, [string] $ResultSize", ""),
        ("Stop-MigrationUser", "[string] $Identity, [switch] $Confirm", ""),
        ("Stop-MigrationBatch", "[string] $Identity, [switch] $Confirm", ""),
        // A batch that is created is held from then on, as Exchange holds it: Get-MigrationBatch finds it and
        // Set-MigrationBatch writes it, by its name or its BatchGuid. One already held under the name is left as it is. The
        // create answers the batch, as Exchange's does; Behaviour["CreateAnswersNothing"]: it answers nothing.
        ("New-MigrationBatch", "[string] $Name, [object] $CSVData, [object] $SourceEndpoint, [object] $TargetEndpoint, [object] $TargetDeliveryDomain, [object] $TargetDatabases, [object] $NotificationEmails, [object] $AutoStart, [object] $AutoComplete", """
            if (-not $Batches.ContainsKey($Name)) { $Batches[$Name] = [pscustomobject]@{ Identity = $Name; BatchGuid = [guid]::NewGuid(); TotalCount = 1; CompleteAfter = $null; Status = 'Created' } }
            if (-not $Behaviour['CreateAnswersNothing']) { $Batches[$Name] }
            """),
        // aud-a23k. MailboxSize / ArchiveSize: the TotalItemSize reported instead (null: no row); NoArchive: the archive read
        // is Exchange's not-found; StatisticsCancelled: a cancellation, which neither read's own catch takes.
        // RecipientLookupAccuracy E3: StatisticsRow, a row the mailbox read answers whole, for the properties beyond the size.
        ("Get-MailboxStatistics", "[string] $Identity, [switch] $Archive", $$"""
            if ($Behaviour['StatisticsCancelled']) { throw [System.OperationCanceledException]::new('the size read was cancelled') }
            if (-not $Archive -and $null -ne $Behaviour['StatisticsRow']) { return $Behaviour['StatisticsRow'] }
            if ($Archive -and $Behaviour['NoArchive']) { {{Lookup}}; return }
            $key = if ($Archive) { 'ArchiveSize' } else { 'MailboxSize' }
            if ($Behaviour.ContainsKey($key)) { if ($null -ne $Behaviour[$key]) { [pscustomobject]@{ TotalItemSize = $Behaviour[$key] } }; return }
            [pscustomobject]@{ TotalItemSize = '1.5 GB (1,610,612,736 bytes)' }
            """),
        // aud-a23k. NoStatistics: no row at all.
        ("Get-MigrationUserStatistics", "[string] $Identity, [object] $IncludeReport", """
            if ($Behaviour['NoStatistics']) { return }
            [pscustomobject]@{ Status = 'Synced'; Report = 'the move report' }
            """),
        // aud-a23i. A Blocked Senders write, for the base class's failure message outside Migration. NestedSuppressedError:
        // a command inside it fails under -ErrorAction SilentlyContinue, which flags the call and writes no record.
        ("Remove-BlockedSenderAddress", "[string] $SenderAddress, [string] $Reason", """
            if ($Behaviour['NestedSuppressedError']) { Get-Item 'C:\definitely-not-here-a23i' -ErrorAction SilentlyContinue }
            if ($null -ne $Behaviour['UnblockStalls']) { $null = $Behaviour['UnblockStalls'].Wait(120000) }
            """),
        // kd-73. Message Trace's cloud read, asked once per window of a wide search: logged as "Get-MessageTraceV2 -StartDate
        // -EndDate" (and any filter it was given), answering no messages.
        ("Get-MessageTraceV2", "[object] $StartDate, [object] $EndDate, [object] $ResultSize, [string] $SenderAddress, [string] $RecipientAddress, [string] $MessageId, [string] $Subject, [string] $SubjectFilterType", """
            if ($null -ne $Behaviour['TraceWindowStalls']) { $null = $Behaviour['TraceWindowStalls'].Wait(120000) }
            """),
    ];

    // Logs the step, then fails as the table says - a string thrown, a factory's record written - or answers. aud-a23o: the
    // step is logged under its label when it has one ("OnPrem Get-Mailbox"). kd-58: Behaviour["Cancel <step>"], a
    // CancellationTokenSource, is cancelled as the step runs - the operator's cancel arriving while that command is in flight,
    // which then runs to its end. A failure that is an array of factories is a command that wrote each one's record as an
    // error of its own and then failed with the first: the rest are the further lines Exchange wrote.
    private static string Stub(string name, string parameters, string answer, string? label = null) => $$"""
        [CmdletBinding()]
        param({{parameters}})
        $switches = @($PSBoundParameters.Keys | Where-Object { $_ -notin 'Identity', 'BatchId', 'ResultSize', 'IncludeReport', 'ErrorAction', 'Confirm', 'Name', 'CSVData', 'TargetDeliveryDomain', 'AutoStart', 'AutoComplete', 'SenderAddress', 'Reason', 'Filter', 'LDAPFilter', 'Properties', 'SourceEndpoint', 'TargetEndpoint', 'TargetDatabases', 'NotificationEmails', 'Server', 'SearchBase', 'AccessRights', 'Trustee', 'InputObject' } | ForEach-Object { " -$_" }) -join ''
        $step = '{{label ?? name}}' + $switches
        $null = $Calls.Add(("$step $Identity").Trim())
        if ($null -ne $Behaviour -and $null -ne $Behaviour["Cancel $step"]) { $Behaviour["Cancel $step"].Cancel() }
        $failure = $Failures["$step $Identity"]
        if ($null -eq $failure) { $failure = $Failures[$step] }
        if ($null -ne $failure) {
            if ($failure -is [array]) { foreach ($entry in $failure) { Write-Error -ErrorRecord ($entry.Invoke([string]$Identity)) -ErrorAction Continue }; $PSCmdlet.WriteError($failure[0].Invoke([string]$Identity)); return }
            if ($failure -is [string] -or $failure -is [System.Exception]) { throw $failure; return }
            $record = $failure.Invoke([string]$Identity)
            if ($record.Exception.Data.Contains('{{Rethrown}}')) { try { Write-StandInRecord -Record $record } catch { throw $_ }; return }
            $PSCmdlet.WriteError($record); return
        }
        {{answer}}
        """;

    /// <summary>The Migration page over <paramref name="service"/>, its injected services set by hand.</summary>
    /// <param name="deny">aud-a23q. A policy the authorization stand-in refuses; every other policy is granted.</param>
    public RenderableMigration Page(MigrationService service, string? deny = null)
    {
        var page = new RenderableMigration();
        // Signed in with an account SID, as the Negotiate sign-in carries one: a write's permission is bound to it. A member
        // of the harness's servicer group, which grants nothing until a test names it in the servicer entry (SetServicers).
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "CONTOSO\\operator"), new Claim(ClaimTypes.PrimarySid, RecheckBeforeWriteHarness.OperatorSid),
                new Claim(ClaimTypes.Role, RecheckBeforeWriteHarness.ServicerGroup)], "test"));
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(new AuthenticationState(principal));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call => call.ArgAt<string>(2) == deny ? AuthorizationResult.Failed() : AuthorizationResult.Success());
        Set(page, "MigrationSvc", service);
        Set(page, "Audit", Audit);
        Set(page, "Email", new EmailService(_config, NullLogger<EmailService>.Instance));
        Set(page, "AuthStateProvider", auth);
        Set(page, "AuthorizationService", authorization);
        Set(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        Set(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        Set(page, "ReportStore", new MigrationReportStore(Environment));
        Set(page, "Logger", NullLogger<Migration>.Instance);
        Set(page, "Progress", new ExchangeAdminWeb.Services.Progress.ActivityProgressService());
        return page;
    }

    /// <summary>
    /// An authority for a migration action whose every ask grants: the signed-in stand-in operator, every policy held,
    /// a circuit never revoked. For a test that calls the service's write directly.
    /// </summary>
    public static WriteAuthority Granted()
    {
        var principal = RecheckBeforeWriteHarness.SignedIn("CONTOSO\\operator", RecheckBeforeWriteHarness.OperatorSid);
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(principal)));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        return MigrationService.ManagePermission(auth, authorization, new ExchangeAdminWeb.Authorization.CircuitRevocation(),
            NullLogger.Instance, "a test action").ForTarget(MigrationService.ActionTarget);
    }

    /// <summary>
    /// A create's permission whose every ask grants, as <see cref="Granted"/> is a migration action's. For a test that
    /// calls the service's create directly.
    /// </summary>
    public static WritePermission GrantedCreate()
    {
        var principal = RecheckBeforeWriteHarness.SignedIn("CONTOSO\\operator", RecheckBeforeWriteHarness.OperatorSid);
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(principal)));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        return MigrationService.CreatePermission(auth, authorization, new ExchangeAdminWeb.Authorization.CircuitRevocation(), NullLogger.Instance);
    }

    public static void Set(Migration page, string property, object? value) =>
        typeof(Migration).GetProperty(property, Members)!.SetValue(page, value);

    public static FieldInfo Field(string name) =>
        typeof(Migration).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    public static Task Call(Migration page, string method, params object?[] arguments) =>
        (Task)typeof(Migration).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, arguments)!;

    /// <summary>Every audit event written so far, oldest first.</summary>
    public IReadOnlyList<JsonElement> AuditEvents()
    {
        var folder = Path.Combine(_directory, "ExchangeAdminWeb");
        if (!Directory.Exists(folder))
            return [];
        return Directory.GetFiles(folder, "exchangeadmin_*.jsonl")
            .Where(file => !Path.GetFileNameWithoutExtension(file).EndsWith("_trace", StringComparison.OrdinalIgnoreCase))
            .SelectMany(File.ReadAllLines)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }

    /// <summary>kd-76. Every trace event written so far, oldest first - the pool's steps among them.</summary>
    public IReadOnlyList<JsonElement> TraceEvents()
    {
        var folder = Path.Combine(_directory, "ExchangeAdminWeb");
        if (!Directory.Exists(folder))
            return [];
        return Directory.GetFiles(folder, "exchangeadmin_*.jsonl")
            .Where(file => Path.GetFileNameWithoutExtension(file).EndsWith("_trace", StringComparison.OrdinalIgnoreCase))
            .SelectMany(File.ReadAllLines)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }

    public void Dispose()
    {
        foreach (var pool in _pools)
            pool.Dispose();
        _directorySessions?.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>The page with its compiled render tree readable as text.</summary>
    internal sealed class RenderableMigration : Migration
    {
        // The page's own check passed when it opened: these tests drive and render the page past it.
        public RenderableMigration() => Field("authChecked").SetValue(this, true);

#pragma warning disable BL0006 // the page's compiled render tree is read directly; no renderer is involved
        public string RenderText()
        {
            return RenderText(checkTheTree: false);
        }

        /// <summary>
        /// The text, and the check the renderer itself makes of a component's output when <paramref name="checkTheTree"/>
        /// is set: a tree left with an element open is refused, as the real renderer refuses it.
        /// </summary>
        public string RenderText(bool checkTheTree)
        {
            using var builder = new RenderTreeBuilder();
            BuildRenderTree(builder);
            if (checkTheTree)
            {
                (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
                    .Invoke(builder, [this]);
            }
            var frames = builder.GetFrames();
            return string.Concat(frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
            {
                RenderTreeFrameType.Text => frame.TextContent,
                RenderTreeFrameType.Markup => frame.MarkupContent,
                _ => "",
            }));
        }
#pragma warning restore BL0006
    }

    /// <summary>aud-a23i. A progress channel that keeps how each activity ended: the first Complete wins, as the real one's does.</summary>
    /// <param name="cancellation">kd-37. The token every activity hands out; unset, one that is never cancelled.</param>
    internal sealed class RecordingProgress(CancellationToken cancellation = default) : IActivityProgress
    {
        private readonly List<RecordingHandle> _handles = [];

        public IReadOnlyList<RecordingHandle> Handles
        {
            get { lock (_handles) return _handles.ToList(); }
        }

        public IActivityHandle Begin(string moduleId, string label, ActivitySize size)
        {
            var handle = new RecordingHandle(label, cancellation);
            lock (_handles) _handles.Add(handle);
            return handle;
        }

        public IReadOnlyList<ProgressActivity> Active => [];

        public bool HasActive => false;

        public void Cancel(string id) { }

        public void CancelAll() { }

        public event Action? Changed { add { } remove { } }
    }

    internal sealed class RecordingHandle(string label, CancellationToken cancellation = default) : IActivityHandle
    {
        public string Label { get; } = label;

        public (bool Success, string? Message)? Outcome { get; private set; }

        public string Id { get; } = Guid.NewGuid().ToString("N");

        public CancellationToken CancellationToken => cancellation;

        public void Report(int done, string? detail = null) { }

        public void Step(string detail) { }

        public void Complete(bool success, string? message = null) => Outcome ??= (success, message);


        public void Dispose() => Complete(false, "This did not finish.");
    }

    /// <summary>aud-a23i. A browser that records the name of every file the page hands it.</summary>
    internal sealed class RecordingJs : IJSRuntime
    {
        public List<string> FileNames { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Assert.Equal("downloadFile", identifier);
            FileNames.Add(Assert.IsType<string>(args![0]));
            return ValueTask.FromResult(default(TValue)!);
        }
    }
}
