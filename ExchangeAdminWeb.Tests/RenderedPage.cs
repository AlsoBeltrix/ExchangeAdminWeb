using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Tests;

#pragma warning disable BL0006 // the renderer's own frames, read back as text

/// <summary>
/// A page instance whose services a test has set by hand, rendered by Blazor's own renderer - which rejects a render
/// tree left unbalanced, as the circuit's does - with the services its child components need (the module version line,
/// and a JavaScript runtime that answers nothing, for a file input).
/// What a test asserts of the rendered page is read from the tree that renderer accepted, never from frames a test built.
/// </summary>
/// <remarks>
/// The page is rendered as it stands, with no parameters set and no lifecycle run: a test drives the handlers first,
/// then reads <see cref="Text"/>. A render that throws, or a tree the renderer rejects, fails the read.
/// </remarks>
internal sealed class RenderedPage : IDisposable
{
    private readonly PageRenderer _renderer;
    private readonly IComponent _page;
    private int? _componentId;

    /// <param name="route">The page's route, without its leading slash, as the module version line looks it up.</param>
    public RenderedPage(IComponent page, string route)
    {
        _page = page;
        _renderer = new PageRenderer(new ServiceCollection()
            .AddSingleton<NavigationManager>(new TestNavigation(route))
            .AddSingleton<ExchangeAdminWeb.Modules.ModuleCatalog>()
            .AddSingleton(NSubstitute.Substitute.For<Microsoft.JSInterop.IJSRuntime>())
            .BuildServiceProvider());
    }

    /// <summary>The page's text as the renderer renders it now.</summary>
    public string Text() => _renderer.Dispatcher.InvokeAsync(() =>
    {
        _componentId ??= _renderer.Attach(_page);
        typeof(ComponentBase)
            .GetMethod("StateHasChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(_page, null);
        return string.Join(" ", _renderer.Frames(_componentId.Value).Select(frame => frame.FrameType switch
        {
            RenderTreeFrameType.Text => frame.TextContent,
            RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }).GetAwaiter().GetResult();

    public void Dispose() => _renderer.Dispose();

    private sealed class PageRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public int Attach(IComponent component) => AssignRootComponentId(component);

        public RenderTreeFrame[] Frames(int id)
        {
            var frames = GetCurrentRenderTreeFrames(id);
            return frames.Array.Take(frames.Count).ToArray();
        }

        protected override Task UpdateDisplayAsync(in RenderBatch batch) => Task.CompletedTask;

        protected override void HandleException(Exception exception) => throw exception;
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation(string route) => Initialize("https://example.test/", "https://example.test/" + route);

        protected override void NavigateToCore(string uri, bool forceLoad) =>
            throw new InvalidOperationException("Unexpected navigation: " + uri);
    }
}
#pragma warning restore BL0006
