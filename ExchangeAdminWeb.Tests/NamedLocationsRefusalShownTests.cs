using System.Net;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.NamedLocations;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A refused write is shown on the rendered page whatever the module's availability check finds at that render: a
/// refusal because the permission store could not be read can meet a module configuration that cannot be read either,
/// and the page then says the configuration could not be read - not that the module is not configured. Configured,
/// Secret ID not set and unreadable are decided from one read of the configuration.
/// </summary>
/// <remarks>Rendered by Blazor's own renderer (<see cref="RenderedPage"/>), which rejects an unbalanced render tree.</remarks>
public sealed class NamedLocationsRefusalShownTests : IDisposable
{
    private const string Endpoint = "/identity/conditionalAccess/namedLocations";

    private readonly RecheckBeforeWriteHarness _h = new();

    public NamedLocationsRefusalShownTests()
    {
        _h.Graph[$"POST {Endpoint}"] = (HttpStatusCode.Created, """{"id":"7c1d2e3f"}""");
        _h.Graph[$"GET {Endpoint}"] = (HttpStatusCode.OK, """{"value":[]}""");
    }

    public void Dispose()
    {
        foreach (var rendered in _rendered)
            rendered.Dispose();
        _h.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task A_refusal_for_an_unreadable_store_is_shown_when_the_configuration_cannot_be_read_at_the_next_render()
    {
        var page = PageFor();
        _h.Graph.OnTokenRequest = () => _h.PermissionStoreUnreadable = true;

        await Call(page, "SaveLocation");
        Assert.Empty(_h.Graph.Requests);

        // The configuration database cannot be read at the render that follows the refusal.
        SetProperty(page, "LocationService", ServiceOver(new ModuleConfigRepository(new UnreadableConfigStore())));

        var shown = Rendered(page);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, shown, StringComparison.Ordinal);
        Assert.Contains("Named Locations module configuration could not be read.", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("is not configured", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_module_with_no_secret_set_still_says_it_is_not_configured()
    {
        var page = PageFor();
        SetProperty(page, "LocationService", ServiceOver(TestConfigStore.CreateModuleConfig(_dir.Path)));

        var shown = Rendered(page);
        Assert.Contains("Named Locations module is not configured. Set", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be read", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_configured_module_whose_configuration_fails_one_read_is_never_said_to_be_not_configured()
    {
        // The Secret ID is set; the next read of the configuration fails and every read after it succeeds.
        var store = new FlakyConfigStore(TestConfigStore.Create(_dir.Path));
        var repository = new ModuleConfigRepository(store);
        repository.SaveModule("NamedLocations", new Dictionary<string, string> { ["GraphDelineaSecretId"] = "42" });

        var page = PageFor();
        SetProperty(page, "LocationService", ServiceOver(repository));
        store.FailNextReads = 1;

        var shown = Rendered(page);
        Assert.DoesNotContain("is not configured", shown, StringComparison.Ordinal);
        Assert.Contains("Named Locations module configuration could not be read.", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_configured_module_renders_its_page()
    {
        var page = PageFor();

        var shown = Rendered(page);
        Assert.Contains("New Location", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("is not configured", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be read", shown, StringComparison.Ordinal);
    }

    private readonly TempDir _dir = new();
    private readonly List<RenderedPage> _rendered = [];

    private string Rendered(Page page)
    {
        var rendered = new RenderedPage(page, "named-locations");
        _rendered.Add(rendered);
        return rendered.Text();
    }

    private NamedLocationsService ServiceOver(ModuleConfigRepository repository)
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_dir.Path);
        var moduleConfig = new ModuleConfigService(new ModuleCatalog(), env, repository, NullLogger<ModuleConfigService>.Instance);
        return new NamedLocationsService(NullLogger<NamedLocationsService>.Instance,
            new GraphClientFactory(moduleConfig, null!, Substitute.For<IHttpClientFactory>()));
    }

    private Page PageFor()
    {
        var page = new Page();
        _h.Inject(page, checksPrincipals: false);
        SetProperty(page, "LocationService", new NamedLocationsService(NullLogger<NamedLocationsService>.Instance, _h.GraphClientsFor("NamedLocations")));
        SetField(page, "authChecked", true);
        SetField(page, "formTicketNumber", Ticket);
        SetField(page, "editingLocation", null);
        SetField(page, "formType", "ip");
        SetField(page, "formDisplayName", "Head office");
        SetField(page, "formIpRanges", "10.0.0.0/8");
        return page;
    }

    /// <summary>A config store that cannot be read.</summary>
    private sealed class UnreadableConfigStore : IConfigStore
    {
        public long GetChangeToken() => throw new InvalidOperationException("store unreadable");

        public T Read<T>(Func<SqliteConnection, T> read) => throw new InvalidOperationException("store unreadable");

        public T Write<T>(Func<SqliteConnection, SqliteTransaction, T> write) => throw new InvalidOperationException("store unreadable");

        public void Write(Action<SqliteConnection, SqliteTransaction> write) => throw new InvalidOperationException("store unreadable");
    }

    /// <summary>A config store whose next <see cref="FailNextReads"/> reads fail, and whose reads after them succeed.</summary>
    private sealed class FlakyConfigStore(IConfigStore inner) : IConfigStore
    {
        public int FailNextReads { get; set; }

        public long GetChangeToken() => inner.GetChangeToken();

        public T Read<T>(Func<SqliteConnection, T> read)
        {
            if (FailNextReads > 0)
            {
                FailNextReads--;
                throw new InvalidOperationException("store briefly unreadable");
            }

            return inner.Read(read);
        }

        public T Write<T>(Func<SqliteConnection, SqliteTransaction, T> write) => inner.Write(write);

        public void Write(Action<SqliteConnection, SqliteTransaction> write) => inner.Write(write);
    }
}
