using System.Reflection;
using ExchangeAdminWeb.Components.Pages;
using ExchangeAdminWeb.Components.Shared;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The boxes that gate a button answer each keystroke. Each test executes the page's compiled render tree, fires
/// the box's own input-event handler as a browser does while the operator types - no blur, no change event - and
/// renders again: the button the box gates is enabled.
/// </summary>
/// <remarks>
/// No browser and no component lifecycle: the page is attached to a renderer that draws nothing, so the handler's
/// re-render request is accepted, and the markup is read by building the page's tree directly.
/// </remarks>
#pragma warning disable BL0006 // the pages' compiled render trees are read directly
public sealed class TicketBoxBindsOnInputTests
{
    [Fact]
    public async Task EventLogUndo_TypingTheTicket_EnablesConfirmUndo()
    {
        var page = new QuietEventLog();
        Set(page, "authChecked", true);
        Set(page, "undoPreview", new UndoPreview(true, null, "Module", "Action", "Target", null, null, false, null));
        using var renderer = Attach(page);

        Assert.True(Button(page.Markup, "Confirm Undo").Disabled);

        await Type(renderer, page.Markup, "Required", "INC0042");

        Assert.False(Button(page.Markup, "Confirm Undo").Disabled);
    }

    [Fact]
    public async Task MigrationSingle_TypingTheAddressAndTheTicket_EnablesCheckEligibility()
    {
        var page = new QuietMigration();
        using var renderer = Attach(page);

        Assert.True(Button(page.Markup, "Check Eligibility").Disabled);

        await Type(renderer, page.Markup, "user@example.com", "alice@contoso.test");
        Assert.True(Button(page.Markup, "Check Eligibility").Disabled);

        await Type(renderer, page.Markup, "INC0000000", "INC0042");

        Assert.False(Button(page.Markup, "Check Eligibility").Disabled);
    }

    [Fact]
    public async Task MigrationBulk_TypingTheTicket_EnablesCheckAll()
    {
        var page = new QuietMigration();
        Set(page, "tabIndex", 1);
        Set(page, "csvFile", Substitute.For<IBrowserFile>());
        using var renderer = Attach(page);

        Assert.True(Button(page.Markup, "Check All").Disabled);

        await Type(renderer, page.Markup, "INC0000000", "INC0042");

        Assert.False(Button(page.Markup, "Check All").Disabled);
    }

    [Fact]
    public async Task NamedLocations_TypingTheTicket_EnablesCreate()
    {
        using var temp = new TempDir();
        var page = new QuietNamedLocations();
        typeof(NamedLocations).GetProperty("LocationService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(page, ConfiguredLocationService(temp.Path));
        Set(page, "authChecked", true);
        Set(page, "showForm", true);
        Set(page, "formDisplayName", "Office");
        using var renderer = Attach(page);

        Assert.True(Button(page.Markup, "Create").Disabled);

        await Type(renderer, page.Markup, "INC/REQ number", "INC0042");

        Assert.False(Button(page.Markup, "Create").Disabled);
    }

    // ---- the ticket box itself ----

    [Fact]
    public async Task TheTicketBox_DrawsOneInput_BoundOnInput_Required_CarryingWhatThePageGaveIt()
    {
        using var renderer = new QuietRenderer();
        Action<Microsoft.AspNetCore.Components.Web.KeyboardEventArgs> onKey = _ => { };
        var box = await Drawn(renderer, new()
        {
            ["Value"] = "INC0042",
            ["class"] = "form-control",
            ["placeholder"] = "INC/REQ number",
            ["disabled"] = true,
            ["onkeydown"] = EventCallback.Factory.Create(this, onKey),
        });

        var input = Assert.Single(Elements(box.Markup));
        Assert.Equal("input", input.Name);
        Assert.Equal("text", input.Attributes["type"]);
        Assert.Equal("INC0042", input.Attributes["value"]);
        Assert.Equal("form-control", input.Attributes["class"]);
        Assert.Equal("INC/REQ number", input.Attributes["placeholder"]);
        Assert.True(input.Disabled);
        Assert.Same(onKey, input.Attributes["onkeydown"]); // the page's key handler sits on the input that carries disabled
        Assert.Equal(true, input.Attributes["required"]);
        Assert.True(input.Attributes.ContainsKey("oninput"));
        Assert.False(input.Attributes.ContainsKey("onchange"));
    }

    [Fact]
    public async Task TheTicketBox_MadeOptional_IsNotMarkedRequired()
    {
        using var renderer = new QuietRenderer();
        var box = await Drawn(renderer, new() { ["Required"] = false });

        Assert.False(Assert.Single(Elements(box.Markup)).Attributes.ContainsKey("required"));
    }

    [Fact]
    public async Task TheTicketBox_HandsThePageTheTicketSanitizedOnEachKeystroke_AndKeepsShowingWhatWasTyped()
    {
        using var renderer = new QuietRenderer();
        var bound = new List<string>();
        var parameters = new Dictionary<string, object?>
        {
            ["Value"] = "",
            ["ValueChanged"] = new EventCallback<string>(null, (Action<string>)bound.Add),
        };
        var box = await Drawn(renderer, parameters);

        foreach (var typed in new[] { "CHG", "CHG ", "CHG 0042 " })
        {
            await FireInput(renderer, Assert.Single(Elements(box.Markup)), typed);

            // The page re-renders with the ticket it was handed; the box still shows the keystrokes.
            parameters["Value"] = bound[^1];
            await renderer.Dispatcher.InvokeAsync(() => box.SetParametersAsync(ParameterView.FromDictionary(parameters)));
            Assert.Equal(typed, Assert.Single(Elements(box.Markup)).Attributes["value"]);
        }

        Assert.Equal(["CHG", "CHG", "CHG 0042"], bound);

        // The page clears the ticket after a write: the box empties.
        parameters["Value"] = "";
        await renderer.Dispatcher.InvokeAsync(() => box.SetParametersAsync(ParameterView.FromDictionary(parameters)));
        Assert.Equal("", Assert.Single(Elements(box.Markup)).Attributes["value"]);
    }

    // The page draws its form only when the module has a Graph secret configured; nothing here calls Graph.
    private static NamedLocationsService ConfiguredLocationService(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "config"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = root,
            ["Delinea:SecretServerUrl"] = "https://fake.local",
        }).Build();
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(root);
        var moduleConfig = new ModuleConfigService(
            new ModuleCatalog(), env, TestConfigStore.CreateModuleConfig(root), NullLogger<ModuleConfigService>.Instance);
        moduleConfig.SaveModuleConfig("NamedLocations", new Dictionary<string, string> { ["GraphDelineaSecretId"] = "1" });
        var http = Substitute.For<IHttpClientFactory>();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        var trace = new OperationTraceService(config, log);
        var extendedLog = new ExtendedLogService(
            config, env, TestConfigStore.CreateAppSettings(root), NullLogger<ExtendedLogService>.Instance);
        var delinea = new DelineaService(http, TestVault.From(config), NullLogger<DelineaService>.Instance, extendedLog, trace);
        return new NamedLocationsService(NullLogger<NamedLocationsService>.Instance, new GraphClientFactory(moduleConfig, delinea, http));
    }

    // ---- the pages, drawing nothing for the renderer and their real markup on request ----

    private sealed class QuietEventLog : AdminEventLog
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
        public void Markup(RenderTreeBuilder builder) => base.BuildRenderTree(builder);
    }

    private sealed class QuietMigration : Migration
    {
        // The page's own check passed when it opened: the form is drawn past it.
        // And its logger is set: the renderer runs the page's first after-render, which reads the browser's time zone - with no
        // browser here, that read fails and is logged.
        public QuietMigration()
        {
            typeof(Migration).GetField("authChecked", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, true);
            typeof(Migration).GetProperty("Logger", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(this, NullLogger<Migration>.Instance);
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
        public void Markup(RenderTreeBuilder builder) => base.BuildRenderTree(builder);
    }

    private sealed class QuietNamedLocations : NamedLocations
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
        public void Markup(RenderTreeBuilder builder) => base.BuildRenderTree(builder);
    }

    private sealed class QuietRenderer() : Renderer(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public void Attach(IComponent component) => AssignRootComponentId(component);
        protected override Task UpdateDisplayAsync(in RenderBatch batch) => Task.CompletedTask;
        protected override void HandleException(Exception exception) => throw exception;
    }

    private static QuietRenderer Attach(IComponent page)
    {
        var renderer = new QuietRenderer();
        renderer.Attach(page);
        return renderer;
    }

    // ---- reading the tree ----

    private sealed record Element(string Name, Dictionary<string, object?> Attributes, string Text)
    {
        public bool Disabled => Attributes.TryGetValue("disabled", out var value) && value is true;
    }

    private static List<Element> Elements(Action<RenderTreeBuilder> markup)
    {
        using var builder = new RenderTreeBuilder();
        markup(builder);
        var frames = builder.GetFrames();
        var elements = new List<Element>();
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames.Array[i];
            if (frame.FrameType is not (RenderTreeFrameType.Element or RenderTreeFrameType.Component))
                continue;

            var isElement = frame.FrameType == RenderTreeFrameType.Element;
            var length = isElement ? frame.ElementSubtreeLength : frame.ComponentSubtreeLength;
            var attributes = new Dictionary<string, object?>(StringComparer.Ordinal);
            var text = new System.Text.StringBuilder();
            for (var j = i + 1; j < i + length; j++)
            {
                var inner = frames.Array[j];
                if (inner.FrameType == RenderTreeFrameType.Attribute && j == i + 1 + attributes.Count)
                    attributes[inner.AttributeName] = inner.AttributeValue;
                else if (inner.FrameType == RenderTreeFrameType.Text)
                    text.Append(inner.TextContent);
                else if (inner.FrameType == RenderTreeFrameType.Markup)
                    text.Append(inner.MarkupContent);
            }
            elements.Add(new Element(isElement ? frame.ElementName : frame.ComponentType.Name, attributes, text.ToString().Trim()));
        }
        return elements;
    }

    private static Element Button(Action<RenderTreeBuilder> markup, string label) =>
        Assert.Single(Elements(markup), e => e.Name == "button" && e.Text == label);

    /// <summary>
    /// Fires the input event of the one box with this placeholder, carrying the text typed so far. A box that
    /// listens only for the change event has no such handler, and the typing reaches nothing until it loses focus.
    /// A ticket box is given the parameters the page gives it, and the event is fired on the input it draws.
    /// </summary>
    private static async Task Type(QuietRenderer renderer, Action<RenderTreeBuilder> markup, string placeholder, string text)
    {
        var box = Assert.Single(Elements(markup),
            e => e.Name is "input" or nameof(TicketBox) && e.Attributes.TryGetValue("placeholder", out var p) && (string?)p == placeholder);
        if (box.Name == nameof(TicketBox))
            box = Assert.Single(Elements((await Drawn(renderer, box.Attributes)).Markup), e => e.Name == "input");

        Assert.True(box.Attributes.ContainsKey("oninput"), $"the '{placeholder}' box has no input-event handler");
        await FireInput(renderer, box, text);
    }

    /// <summary>The input event of <paramref name="input"/>, as the render tree holds its handler.</summary>
    private static Task FireInput(QuietRenderer renderer, Element input, string text)
    {
        var typed = new ChangeEventArgs { Value = text };
        Func<Task> fire = input.Attributes["oninput"] switch
        {
            EventCallback handler => () => handler.InvokeAsync(typed),
            Func<ChangeEventArgs, Task> handler => () => handler(typed),
            var other => throw new InvalidOperationException($"the input handler is a {other?.GetType().Name}"),
        };
        return renderer.Dispatcher.InvokeAsync(fire);
    }

    /// <summary>A ticket box attached to the renderer and given <paramref name="parameters"/>, as a page's render gives them.</summary>
    private static async Task<QuietTicketBox> Drawn(QuietRenderer renderer, Dictionary<string, object?> parameters)
    {
        var box = new QuietTicketBox();
        renderer.Attach(box);
        await renderer.Dispatcher.InvokeAsync(() => box.SetParametersAsync(ParameterView.FromDictionary(parameters)));
        return box;
    }

    private sealed class QuietTicketBox : TicketBox
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) { }
        public void Markup(RenderTreeBuilder builder) => base.BuildRenderTree(builder);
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
