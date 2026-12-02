using System.Net;
using System.Reflection;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Components.Rendering;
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
/// and the page then says the configuration could not be read - not that the module is not configured.
/// </summary>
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
        SetProperty(page, "LocationService", new NamedLocationsService(
            NullLogger<NamedLocationsService>.Instance, new GraphClientFactory(UnreadableModuleConfig(), null!, Substitute.For<IHttpClientFactory>())));

        var shown = RenderedText(page);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, shown, StringComparison.Ordinal);
        Assert.Contains("Named Locations module configuration could not be read.", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("is not configured", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_module_with_no_secret_set_still_says_it_is_not_configured()
    {
        var page = PageFor();
        SetProperty(page, "LocationService", new NamedLocationsService(
            NullLogger<NamedLocationsService>.Instance, new GraphClientFactory(ReadableModuleConfig(), null!, Substitute.For<IHttpClientFactory>())));

        var shown = RenderedText(page);
        Assert.Contains("Named Locations module is not configured. Set", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be read", shown, StringComparison.Ordinal);
    }

    private readonly TempDir _dir = new();

    private ModuleConfigService ReadableModuleConfig() =>
        new(new ModuleCatalog(), Environment(), TestConfigStore.CreateModuleConfig(_dir.Path), NullLogger<ModuleConfigService>.Instance);

    private ModuleConfigService UnreadableModuleConfig() =>
        new(new ModuleCatalog(), Environment(), new ModuleConfigRepository(new UnreadableConfigStore()), NullLogger<ModuleConfigService>.Instance);

    private IWebHostEnvironment Environment()
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_dir.Path);
        return env;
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

#pragma warning disable BL0006 // the page's render tree read back as text, the Comms10kOwnedJobsPageTests pattern
    private static string RenderedText(Page page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        var frames = builder.GetFrames();
        return string.Join(" ", frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
        {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }
#pragma warning restore BL0006

    /// <summary>A config store that cannot be read.</summary>
    private sealed class UnreadableConfigStore : IConfigStore
    {
        public long GetChangeToken() => throw new InvalidOperationException("store unreadable");

        public T Read<T>(Func<SqliteConnection, T> read) => throw new InvalidOperationException("store unreadable");

        public T Write<T>(Func<SqliteConnection, SqliteTransaction, T> write) => throw new InvalidOperationException("store unreadable");

        public void Write(Action<SqliteConnection, SqliteTransaction> write) => throw new InvalidOperationException("store unreadable");
    }
}
