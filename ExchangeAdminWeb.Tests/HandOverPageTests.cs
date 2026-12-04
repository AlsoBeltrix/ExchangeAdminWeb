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
        Assert.Equal(FileHandOver.ScriptFunction, Assert.Single(js.Calls).Identifier);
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
}
