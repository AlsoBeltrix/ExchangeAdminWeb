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
    /// <param name="services">What else the page's child components inject (a recipient look-ahead's connection pool).</param>
    public RenderedPage(IComponent page, string route, Action<IServiceCollection>? services = null)
    {
        _page = page;
        var collection = new ServiceCollection()
            .AddSingleton<NavigationManager>(new TestNavigation(route))
            .AddSingleton<ExchangeAdminWeb.Modules.ModuleCatalog>()
            .AddSingleton(NSubstitute.Substitute.For<Microsoft.JSInterop.IJSRuntime>());
        services?.Invoke(collection);
        _renderer = new PageRenderer(collection.BuildServiceProvider());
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

    /// <summary>The types of the child components the page renders now, as the renderer renders it.</summary>
    public IReadOnlyList<Type> Children()
    {
        Text();
        return _renderer.Dispatcher.InvokeAsync(() => _renderer.Frames(_componentId!.Value)
            .Where(frame => frame.FrameType == RenderTreeFrameType.Component)
            .Select(frame => frame.ComponentType)
            .ToList()).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Sends <paramref name="eventName"/> (an attribute such as "oninput" or "onclick") to the one element of the page's
    /// rendered tree that <paramref name="element"/> picks, as the browser sends it: through the renderer's own event
    /// dispatch, to the handler the rendered tree holds. The element is picked by its name and its attributes, and by
    /// the text inside it. Returns the handler's task.
    /// </summary>
    public Task Dispatch(Func<string, IReadOnlyDictionary<string, object?>, string, bool> element, string eventName, EventArgs args)
    {
        Text();
        var handlerId = _renderer.Dispatcher.InvokeAsync(() =>
        {
            var frames = _renderer.Frames(_componentId!.Value);
            var found = new List<ulong>();
            for (var i = 0; i < frames.Length; i++)
            {
                if (frames[i].FrameType != RenderTreeFrameType.Element)
                    continue;

                var attributes = new Dictionary<string, object?>(StringComparer.Ordinal);
                ulong? handler = null;
                var text = new System.Text.StringBuilder();
                for (var j = i + 1; j < i + frames[i].ElementSubtreeLength; j++)
                {
                    if (frames[j].FrameType == RenderTreeFrameType.Attribute && j == i + 1 + attributes.Count)
                    {
                        attributes[frames[j].AttributeName] = frames[j].AttributeValue;
                        if (frames[j].AttributeName == eventName)
                            handler = frames[j].AttributeEventHandlerId;
                    }
                    else if (frames[j].FrameType == RenderTreeFrameType.Text)
                    {
                        text.Append(frames[j].TextContent);
                    }
                }

                if (handler is { } id && element(frames[i].ElementName, attributes, text.ToString().Trim()))
                    found.Add(id);
            }

            return Assert.Single(found);
        }).GetAwaiter().GetResult();

        return _renderer.Dispatcher.InvokeAsync(() => _renderer.DispatchEventAsync(handlerId, null, args));
    }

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
