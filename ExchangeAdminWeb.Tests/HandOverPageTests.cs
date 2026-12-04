using System.Text.Json;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// What every audited export page shares: a real audit writer under a temporary log root, a recording status frame,
/// and the page rendered by Blazor's own renderer. A page's tests say how to build it, which handler exports, and what
/// its sent line holds.
/// </summary>
public abstract class HandOverPageTests<TPage> : IDisposable where TPage : IComponent
{
    private protected readonly TempDir Temp = new();
    protected readonly AuditService Audit;
    private protected readonly RecordingProgress Progress = new();

    protected HandOverPageTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = Temp.Path,
        }).Build();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        Audit = new AuditService(log, new OperationTraceService(config, log));
    }

    public virtual void Dispose()
    {
        Temp.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>The page's route, without its leading slash.</summary>
    protected abstract string Route { get; }

    /// <summary>The page, its services set by hand and something to export loaded.</summary>
    protected abstract TPage PageFor(HandOverScript js);

    /// <summary>Runs the export handler.</summary>
    protected abstract Task Export(TPage page);

    /// <summary>Asserts the line that says the file was sent holds what it held before.</summary>
    protected abstract void AssertTheSentLine(JsonElement row);

    protected List<JsonElement> Rows() => AuditRows(Temp.Path);

    protected string Shown(TPage page)
    {
        using var rendered = new RenderedPage(page, Route);
        return rendered.Text();
    }

    /// <summary>
    /// Runs the export with a browser that answers or never answers: the sent line is written before the answer,
    /// once, and the handler ends normally. Returns the page and the rendered text for the page's own assertions.
    /// </summary>
    protected async Task<(TPage Page, string Shown)> SentAndAnsweredOrNot(HandOverAnswer answer)
    {
        var js = new HandOverScript(answer);
        var page = PageFor(js);
        js.AnswerWhen = () => HandOverRows.Count(Temp.Path) == 1;

        var handler = Export(page);
        await handler;

        Assert.True(handler.IsCompletedSuccessfully, "the export handler did not end normally");
        Assert.True(js.HeldAtAnswer, "the line was not written before the browser answered");
        Assert.Equal("downloadFile", Assert.Single(js.Calls).Identifier);
        AssertTheSentLine(Assert.Single(Rows()));
        var shown = Shown(page);
        if (answer == HandOverAnswer.Answers)
        {
            Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
            Assert.DoesNotContain("failed", shown, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("downloaded", shown, StringComparison.OrdinalIgnoreCase);
        }

        return (page, shown);
    }

    /// <summary>The page's method that loads its list again, as its Refresh button names it.</summary>
    protected virtual string ReloadMethod => throw new NotSupportedException("this page's tests do not reload its list");

    /// <summary>Clicks the button whose click runs <paramref name="method"/>, through the rendered tree.</summary>
    internal static Task ClickTheButtonThatRuns(RenderedPage rendered, string method) =>
        rendered.Dispatch((name, attributes, _) => name == "button"
                && attributes.TryGetValue("onclick", out var handler) && HandlerName(handler) == method,
            "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

    private static string? HandlerName(object? handler) => handler switch
    {
        Delegate d => d.Method.Name,
        Microsoft.AspNetCore.Components.EventCallback callback => (typeof(Microsoft.AspNetCore.Components.EventCallback)
            .GetField("Delegate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            ?.GetValue(callback) as Delegate)?.Method.Name,
        _ => null,
    };

    private protected Task Refresh(RenderedPage rendered) => ClickTheButtonThatRuns(rendered, ReloadMethod);

    /// <summary>
    /// An export the browser does not answer says "sent, not confirmed"; a reload of the list it was about takes the
    /// notice away. The reload here fails in its own service stand-in (nothing is read), which replaces what the page
    /// shows as any reload does.
    /// </summary>
    protected async Task TheNoticeGoesWithAReloadOfTheList()
    {
        var page = PageFor(new HandOverScript(HandOverAnswer.NeverAnswers));
        using var rendered = new RenderedPage(page, Route);
        await Export(page);
        Assert.Contains(FileHandOver.NotConfirmed, rendered.Text(), StringComparison.Ordinal);

        await Refresh(rendered);

        Assert.DoesNotContain(FileHandOver.NotConfirmed, rendered.Text(), StringComparison.Ordinal);
    }

    /// <summary>An export's answer that is lost only after the list has been reloaded says nothing over the new list.</summary>
    protected async Task AnAnswerLostAfterAReload_IsNotSaidOverTheNewList()
    {
        var js = new HandOverScript(HandOverAnswer.NeverAnswers);
        var page = PageFor(js);
        var reloaded = false;
        js.AnswerWhen = () => Volatile.Read(ref reloaded);
        using var rendered = new RenderedPage(page, Route);
        rendered.Text();

        var export = Export(page);
        await HandOverRows.WaitFor(Temp.Path, 1);
        await Refresh(rendered);
        Volatile.Write(ref reloaded, true);
        await export;

        Assert.True(js.HeldAtAnswer);
        Assert.DoesNotContain(FileHandOver.NotConfirmed, rendered.Text(), StringComparison.Ordinal);
    }
}
