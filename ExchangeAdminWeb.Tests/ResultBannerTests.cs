using System.Net;
using System.Reflection;
using System.Text;
using ExchangeAdminWeb.Components.Pages;
using ExchangeAdminWeb.Components.Shared;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The dismissible banner a page shows for the outcome of its last write, and the four pages that draw it. Each test
/// executes the compiled render tree - the banner's own, and each page's with the banner drawn in place - and compares
/// the HTML character for character, white space included.
/// </summary>
/// <remarks>
/// No browser and no component lifecycle: a page is attached to a renderer that draws nothing and its markup is read by
/// building its tree directly. Every other child component is written as an empty tag of its name.
/// </remarks>
#pragma warning disable BL0006 // the compiled render trees are read directly
public sealed class ResultBannerTests
{
    private const string Succeeded =
        "<div class=\"alert alert-success alert-dismissible\">Saved 2 attribute(s).\n            <button type=\"button\" class=\"btn-close\"></button></div>";

    private const string Failed =
        "<div class=\"alert alert-danger alert-dismissible\">Authorization denied.\n            <button type=\"button\" class=\"btn-close\"></button></div>";

    // ---- the banner itself ----

    [Fact]
    public async Task TheBanner_ForASuccess_IsGreen_WithTheMessageAndACloseButton()
    {
        using var renderer = new QuietRenderer();

        Assert.Equal(Succeeded, await Html(renderer, await Banner(renderer, success: true, "Saved 2 attribute(s).")));
    }

    [Fact]
    public async Task TheBanner_ForAFailure_IsRed_WithTheMessageAndACloseButton()
    {
        using var renderer = new QuietRenderer();

        Assert.Equal(Failed, await Html(renderer, await Banner(renderer, success: false, "Authorization denied.")));
    }

    [Fact]
    public async Task TheBanner_EncodesTheMessage()
    {
        using var renderer = new QuietRenderer();

        var html = await Html(renderer, await Banner(renderer, success: false, "<b>Tom & Jerry</b>"));

        Assert.Contains(">&lt;b&gt;Tom &amp; Jerry&lt;/b&gt;\n", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBanner_CloseButton_CallsThePageBack()
    {
        using var renderer = new QuietRenderer();
        var dismissed = 0;
        var banner = new QuietBanner();
        renderer.Attach(banner);
        await renderer.Dispatcher.InvokeAsync(() => banner.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["Message"] = "Done.",
            ["OnDismiss"] = EventCallback.Factory.Create(this, () => dismissed++),
        })));

        await Click(renderer, banner.Markup);

        Assert.Equal(1, dismissed);
    }

    // ---- the pages ----

    public static TheoryData<string> Pages => new() { "ADAttributeEditor", "EmergencyDisable", "LicensingUpdates", "AccountLockoutRemediation" };

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task ThePage_WithNoResult_DrawsNoBanner(string name)
    {
        using var temp = new TempDir();
        using var renderer = new QuietRenderer();
        var page = Page(name, temp.Path, renderer);

        Assert.DoesNotContain("alert-dismissible", await Html(renderer, page.Markup), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task ThePage_AfterASuccess_DrawsTheGreenBanner_BetweenItsHeadingAndItsFirstRow(string name)
    {
        using var temp = new TempDir();
        using var renderer = new QuietRenderer();
        var page = Page(name, temp.Path, renderer);
        page.Show(true, "Saved 2 attribute(s).");

        Assert.Contains("<ModuleVersion></ModuleVersion></h1>" + Succeeded + "<div class=\"row g-3\">", await Html(renderer, page.Markup), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task ThePage_AfterAFailure_DrawsTheRedBanner_BetweenItsHeadingAndItsFirstRow(string name)
    {
        using var temp = new TempDir();
        using var renderer = new QuietRenderer();
        var page = Page(name, temp.Path, renderer);
        page.Show(false, "Authorization denied.");

        Assert.Contains("<ModuleVersion></ModuleVersion></h1>" + Failed + "<div class=\"row g-3\">", await Html(renderer, page.Markup), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task ThePage_CloseButton_TakesTheBannerAway(string name)
    {
        using var temp = new TempDir();
        using var renderer = new QuietRenderer();
        var page = Page(name, temp.Path, renderer);
        page.Show(true, "Saved 2 attribute(s).");

        await Click(renderer, page.Markup);

        Assert.DoesNotContain("alert-dismissible", await Html(renderer, page.Markup), StringComparison.Ordinal);
    }

    // ---- the pages, drawing nothing for the renderer and their real markup on request ----

    private interface IQuietPage : IComponent
    {
        void Markup(RenderTreeBuilder builder);

        /// <summary>Leaves the page as its last write left it: a result to report.</summary>
        void Show(bool success, string message);
    }

    private sealed class QuietAttributeEditor : ADAttributeEditor, IQuietPage
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
        public void Markup(RenderTreeBuilder builder) => base.BuildRenderTree(builder);
        public void Show(bool success, string message) => Set(this, "operationResult", (success, message));
    }

    private sealed class QuietEmergencyDisable : EmergencyDisable, IQuietPage
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
        public void Markup(RenderTreeBuilder builder) => base.BuildRenderTree(builder);
        public void Show(bool success, string message) => Set(this, "operationResult", (success, message));
    }

    private sealed class QuietLicensingUpdates : LicensingUpdates, IQuietPage
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
        public void Markup(RenderTreeBuilder builder) => base.BuildRenderTree(builder);
        public void Show(bool success, string message) => Set(this, "operationResult", (success, message));
    }

    private sealed class QuietAccountLockout : AccountLockoutRemediation, IQuietPage
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
        public void Markup(RenderTreeBuilder builder) => base.BuildRenderTree(builder);

        public void Show(bool success, string message)
        {
            Set(this, "lastSucceeded", success);
            Set(this, "statusMessage", message);
        }
    }

    private sealed class QuietBanner : ResultBanner
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
        public void Markup(RenderTreeBuilder builder) => base.BuildRenderTree(builder);
    }

    /// <summary>The page past its authorization check, attached, with the one service its markup reads.</summary>
    private static IQuietPage Page(string name, string root, QuietRenderer renderer)
    {
        IQuietPage page = name switch
        {
            "ADAttributeEditor" => new QuietAttributeEditor(),
            "EmergencyDisable" => new QuietEmergencyDisable(),
            "LicensingUpdates" => new QuietLicensingUpdates(),
            _ => new QuietAccountLockout(),
        };
        Set(page, "authChecked", true);
        if (page is EmergencyDisable)
        {
            // The page's top note reads one module setting; an empty store answers it.
            Directory.CreateDirectory(Path.Combine(root, "config"));
            var env = Substitute.For<IWebHostEnvironment>();
            env.ContentRootPath.Returns(root);
            typeof(EmergencyDisable).GetProperty("ModuleConfig", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page,
                new ModuleConfigService(new ModuleCatalog(), env, TestConfigStore.CreateModuleConfig(root), NullLogger<ModuleConfigService>.Instance));
        }
        renderer.Attach(page);
        return page;
    }

    private static async Task<QuietBanner> Banner(QuietRenderer renderer, bool success, string message)
    {
        var banner = new QuietBanner();
        renderer.Attach(banner);
        await renderer.Dispatcher.InvokeAsync(() => banner.SetParametersAsync(ParameterView.FromDictionary(
            new Dictionary<string, object?> { ["Success"] = success, ["Message"] = message })));
        return banner;
    }

    private static Task<string> Html(QuietRenderer renderer, QuietBanner banner) => Html(renderer, banner.Markup);

    internal sealed class QuietRenderer() : Renderer(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public void Attach(IComponent component) => AssignRootComponentId(component);
        protected override Task UpdateDisplayAsync(in RenderBatch batch) => Task.CompletedTask;
        protected override void HandleException(Exception exception) => throw exception;
    }

    // ---- writing a tree as HTML ----

    /// <summary>
    /// The HTML of <paramref name="markup"/>: elements with their text and their string and boolean attributes (an event
    /// handler is not HTML and is left out), text encoded, markup as written, a result banner drawn in place with the
    /// parameters the tree gives it, and every other child component as an empty tag.
    /// </summary>
    internal static async Task<string> Html(QuietRenderer renderer, Action<RenderTreeBuilder> markup)
    {
        using var builder = new RenderTreeBuilder();
        markup(builder);
        var frames = builder.GetFrames();
        var html = new StringBuilder();
        await Write(renderer, frames.Array, 0, frames.Count, html);
        return html.ToString();
    }

    private static async Task Write(QuietRenderer renderer, RenderTreeFrame[] frames, int start, int end, StringBuilder html)
    {
        for (var i = start; i < end; i++)
        {
            var frame = frames[i];
            switch (frame.FrameType)
            {
                case RenderTreeFrameType.Text:
                    html.Append(WebUtility.HtmlEncode(frame.TextContent));
                    break;
                case RenderTreeFrameType.Markup:
                    html.Append(frame.MarkupContent);
                    break;
                case RenderTreeFrameType.Region:
                    await Write(renderer, frames, i + 1, i + frame.RegionSubtreeLength, html);
                    i += frame.RegionSubtreeLength - 1;
                    break;
                case RenderTreeFrameType.Element:
                    {
                        var child = i + 1;
                        html.Append('<').Append(frame.ElementName);
                        for (; child < i + frame.ElementSubtreeLength && frames[child].FrameType == RenderTreeFrameType.Attribute; child++)
                        {
                            if (frames[child].AttributeValue is string text)
                                html.Append(' ').Append(frames[child].AttributeName).Append("=\"").Append(WebUtility.HtmlEncode(text)).Append('"');
                            else if (frames[child].AttributeValue is true)
                                html.Append(' ').Append(frames[child].AttributeName);
                        }
                        html.Append('>');
                        await Write(renderer, frames, child, i + frame.ElementSubtreeLength, html);
                        html.Append("</").Append(frame.ElementName).Append('>');
                        i += frame.ElementSubtreeLength - 1;
                        break;
                    }
                case RenderTreeFrameType.Component:
                    if (frame.ComponentType == typeof(ResultBanner))
                    {
                        var banner = new QuietBanner();
                        renderer.Attach(banner);
                        await renderer.Dispatcher.InvokeAsync(() => banner.SetParametersAsync(ParameterView.FromDictionary(Parameters(frames, i))));
                        html.Append(await Html(renderer, banner.Markup));
                    }
                    else
                    {
                        html.Append('<').Append(frame.ComponentType.Name).Append("></").Append(frame.ComponentType.Name).Append('>');
                    }
                    i += frame.ComponentSubtreeLength - 1;
                    break;
            }
        }
    }

    private static Dictionary<string, object?> Parameters(RenderTreeFrame[] frames, int component)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = component + 1; i < component + frames[component].ComponentSubtreeLength && frames[i].FrameType == RenderTreeFrameType.Attribute; i++)
            parameters[frames[i].AttributeName] = frames[i].AttributeValue;
        return parameters;
    }

    /// <summary>Presses the one close button of <paramref name="markup"/>, the banner's own when the tree holds a banner.</summary>
    private static async Task Click(QuietRenderer renderer, Action<RenderTreeBuilder> markup)
    {
        using var builder = new RenderTreeBuilder();
        markup(builder);
        var frames = builder.GetFrames();
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames.Array[i];
            if (frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(ResultBanner))
            {
                var banner = new QuietBanner();
                renderer.Attach(banner);
                await renderer.Dispatcher.InvokeAsync(() => banner.SetParametersAsync(ParameterView.FromDictionary(Parameters(frames.Array, i))));
                await Click(renderer, banner.Markup);
                return;
            }

            if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button"
                || frames.Array[i + 1].AttributeValue is not "button" || frames.Array[i + 2].AttributeValue is not "btn-close")
                continue;

            // As the renderer dispatches a click: to the component the handler belongs to, which then draws again.
            var pressed = new MouseEventArgs();
            Func<Task> press = frames.Array[i + 3].AttributeValue switch
            {
                EventCallback<MouseEventArgs> handler => () => handler.InvokeAsync(pressed),
                MulticastDelegate handler => () => new EventCallback(handler.Target as IHandleEvent, handler).InvokeAsync(pressed),
                var other => throw new InvalidOperationException($"the close button's handler is a {other?.GetType().Name}"),
            };
            await renderer.Dispatcher.InvokeAsync(press);
            return;
        }

        throw new InvalidOperationException("the tree holds no close button");
    }

    private static void Set(object page, string field, object? value)
    {
        for (var type = page.GetType(); type != null; type = type.BaseType)
        {
            var info = type.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (info != null)
            {
                info.SetValue(page, value);
                return;
            }
        }
        throw new InvalidOperationException($"No field '{field}' on {page.GetType().Name}.");
    }
}
#pragma warning restore BL0006
