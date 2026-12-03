using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The runner's authorization check answered by the test: every job allowed until
/// <see cref="Refusal"/> is set. For tests of the runner's own mechanics, whose processors belong to
/// no catalog module, and for tests that never run a row.
/// </summary>
internal sealed class StubJobAuthorization : IJobAuthorization
{
    public JobRefusal? Refusal { get; set; }

    /// <summary>When set, the check itself fails with this.</summary>
    public Exception? Failure { get; set; }

    public JobRefusal? Check(BulkJob job) => Failure is null ? Refusal : throw Failure;
}

/// <summary>
/// The application's policies, with something done once the page's first ask has wholly answered: as the next policy
/// ask - the write's - begins. <paramref name="firstAskPolicies"/> is how many policies the first ask reads.
/// </summary>
internal sealed class AfterTheFirstAsk(IAuthorizationService inner, Action then, int firstAskPolicies = 1) : IAuthorizationService
{
    private int _asks;

    public Task<AuthorizationResult> AuthorizeAsync(System.Security.Claims.ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) =>
        inner.AuthorizeAsync(user, resource, requirements);

    public Task<AuthorizationResult> AuthorizeAsync(System.Security.Claims.ClaimsPrincipal user, object? resource, string policyName)
    {
        if (Interlocked.Increment(ref _asks) == firstAskPolicies + 1)
            then();
        return inner.AuthorizeAsync(user, resource, policyName);
    }
}

/// <summary>
/// The real authorization check over real enablement and section-access stores in a temp directory:
/// one module enabled, one group allowed for its section - and for the granular permission its jobs
/// need, when a test names one - and the ways a test takes each away.
/// </summary>
internal sealed class JobAuthorizationStores : IDisposable
{
    public const string GroupSid = "S-1-5-21-100-200-300-4001";

    private readonly TempDir _temp = new();
    private readonly string _moduleId;
    private readonly string _section;
    private readonly string? _granular;
    private readonly Dictionary<string, string[]> _access = new();
    private readonly SectionAccessRepository _sections;
    private readonly ModuleEnablementRepository _enablement;
    private readonly ModuleEnablementService _enablementService;
    private readonly ModuleCatalog _catalog = new();
    private readonly List<ServiceProvider> _providers = [];

    public JobAuthorization Authorization { get; }

    public SectionAccessService Sections { get; }

    public JobAuthorizationStores(string moduleId, string section, string? granular = null)
    {
        _moduleId = moduleId;
        _section = section;
        _granular = granular;
        var config = new ConfigurationBuilder().Build();
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_temp.Path);
        var catalog = _catalog;
        var moduleConfig = new ModuleConfigService(catalog, env, TestConfigStore.CreateModuleConfig(_temp.Path), NullLogger<ModuleConfigService>.Instance);
        _sections = new SectionAccessRepository(TestConfigStore.Create(_temp.Path));
        Allow(section, GroupSid);
        if (granular is not null)
            Allow(granular, GroupSid);
        _enablement = TestConfigStore.CreateModuleEnablement(_temp.Path);
        _enablement.SaveAll(Enabled(true));
        Sections = new SectionAccessService(config, NullLogger<SectionAccessService>.Instance, env, catalog, _sections);
        _enablementService = new ModuleEnablementService(catalog, env, moduleConfig, _enablement, config, NullLogger<ModuleEnablementService>.Instance);
        Authorization = new JobAuthorization(
            catalog,
            _enablementService,
            Sections,
            NullLogger<JobAuthorization>.Instance);
    }

    /// <summary>
    /// The application's own policy check over these stores - the policies the catalog generates, decided
    /// by the real group handler: what a page's <c>AuthorizeAsync</c> asks in production.
    /// </summary>
    public IAuthorizationService Policies()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddAuthorization(options => _catalog.ConfigureAuthorizationPolicies(options, []));
        services.AddSingleton<IAuthorizationHandler>(new GroupAuthorizationHandler(
            NullLogger<GroupAuthorizationHandler>.Instance, Sections, _catalog, _enablementService));
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider.GetRequiredService<IAuthorizationService>();
    }

    /// <summary>
    /// The snapshot an enqueuer saves for a submitter the section's one group authorized - and, when the
    /// stores were built with a granular permission, the same group for that permission.
    /// </summary>
    public string Snapshot() => new JobAuthorizationSnapshot
    {
        Section = _section,
        RoleClaims = [GroupSid],
        AuthorizedGroups = [GroupSid],
        Granular = _granular is null ? null : new Dictionary<string, IReadOnlyList<string>> { [_granular] = [GroupSid] },
    }.ToJson();

    public void DisableModule() => _enablement.SaveAll(Enabled(false));

    /// <summary>The groups <paramref name="section"/> allows from now on; every other section keeps its own.</summary>
    public void Allow(string section, params string[] groupSids)
    {
        _access[section] = groupSids;
        _sections.SaveAll(_access);
    }

    /// <summary>The section now allows another group only: the submitter's access is gone.</summary>
    public void RemoveAccess() => Allow(_section, "S-1-5-21-100-200-300-4002");

    /// <summary>The granular permission now allows another group only; the section's own access stays.</summary>
    public void RemoveGranularAccess() => Allow(_granular!, "S-1-5-21-100-200-300-4002");

    /// <summary>Drops the table behind the enablement store, or the one behind section access, so its next read fails.</summary>
    public void BreakStore(bool enablement)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _temp.DbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = enablement ? "DROP TABLE module_enablement;" : "DROP TABLE section_access;";
        command.ExecuteNonQuery();
    }

    // The module's parent is enabled throughout: only the module's own switch is the test's.
    private Dictionary<string, bool> Enabled(bool module) => new() { ["ExchangeOnline"] = true, [_moduleId] = module };

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();
        _temp.Dispose();
    }
}
