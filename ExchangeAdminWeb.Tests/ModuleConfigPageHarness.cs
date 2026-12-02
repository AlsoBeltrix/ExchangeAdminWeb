using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A module configuration in a temporary config database, a module's Secret ID set in it or left unset, and pages
/// rendered over it by Blazor's own renderer (<see cref="RenderedPage"/>) - for what a page shows when its module is
/// configured and when it is not.
/// </summary>
internal sealed class ModuleConfigPageHarness : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly List<RenderedPage> _rendered = [];

    public ModuleConfigPageHarness()
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_dir.Path);
        ModuleConfig = new ModuleConfigService(new ModuleCatalog(), env, TestConfigStore.CreateModuleConfig(_dir.Path),
            NullLogger<ModuleConfigService>.Instance);
    }

    public ModuleConfigService ModuleConfig { get; }

    /// <summary>Sets <paramref name="moduleId"/>'s Secret ID under <paramref name="secretIdKey"/>.</summary>
    public void Configure(string moduleId, string secretIdKey = "GraphDelineaSecretId") =>
        ModuleConfig.SaveModuleConfig(moduleId, new Dictionary<string, string> { [secretIdKey] = "42" });

    /// <summary>The real Graph client factory over <see cref="ModuleConfig"/>; no client is ever made from it here.</summary>
    public GraphClientFactory GraphClients() => new(ModuleConfig, null!, Substitute.For<IHttpClientFactory>());

    /// <summary>The page's text as the renderer renders it now; a render the renderer rejects fails the call.</summary>
    public string Render(IComponent page, string route)
    {
        var rendered = new RenderedPage(page, route);
        _rendered.Add(rendered);
        return rendered.Text();
    }

    public void Dispose()
    {
        foreach (var rendered in _rendered)
            rendered.Dispose();
        _dir.Dispose();
    }
}
