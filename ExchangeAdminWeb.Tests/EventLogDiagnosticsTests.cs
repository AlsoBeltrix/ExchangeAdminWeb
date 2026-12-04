using System.Reflection;
using System.Text;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Serilog.Events;
using Page = ExchangeAdminWeb.Components.Pages.AdminEventLog;

namespace ExchangeAdminWeb.Tests;

#pragma warning disable BL0006
/// <summary>
/// aud-a46: the Admin Event Log's diagnostics. A read of the extended log that failed came back empty, so the page said
/// there were no diagnostics where it should have said they could not be read; and the extended log's count of the
/// entries it dropped was shown nowhere.
/// </summary>
/// <remarks>
/// The page's own LoadEvents, driven by reflection over a real JSONL writer and a real extended log on a temp root, and
/// its own BuildRenderTree into a builder - no renderer - as the aud-a26u page tests read theirs.
/// </remarks>
public sealed class EventLogDiagnosticsTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "eaw-a46-" + Guid.NewGuid().ToString("N"));
    private readonly JsonlLogService _jsonl;
    private readonly ExtendedLogService _extended;
    private readonly ActivityProgressService _progress = new();

    public EventLogDiagnosticsTests()
    {
        var appDir = Path.Combine(_root, "app");
        Directory.CreateDirectory(appDir);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _root,
        }).Build();
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(appDir);

        _jsonl = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        _extended = new ExtendedLogService(config, env, TestConfigStore.CreateAppSettings(appDir), NullLogger<ExtendedLogService>.Instance);
        _extended.SetLevel("Error");
    }

    public void Dispose()
    {
        _extended.Dispose();
        _progress.Dispose();

        // aud-a74. The pool of this test's own database only, so its pooled connection lets the folder go: the classes
        // running beside it hold connections of their own (the AttributeEditorHarness shape).
        SqliteConnection.ClearPool(new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, "app", "exchangeadmin.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString()));

        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    [Fact]
    public async Task AnExtendedLogThatCannotBeRead_IsShownAsUnreadable_NotAsNoDiagnostics()
    {
        WriteOneDiagnostic();
        var page = PageWithDiagnostics(shown: true);

        using (HoldExclusively(ExtendedFile()))
            await LoadEvents(page);

        var text = Rendered(page);
        Assert.Contains("could not be read", text, StringComparison.Ordinal);
        Assert.Contains(Path.GetFileName(ExtendedFile()), text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDroppedEntryCount_IsShownWithTheDiagnostics_OnlyWhenThereAreSome()
    {
        WriteOneDiagnostic();
        const string Dropped = "extended log has dropped";

        var nothingDropped = PageWithDiagnostics(shown: true);
        await LoadEvents(nothingDropped);
        Assert.DoesNotContain(Dropped, Rendered(nothingDropped), StringComparison.Ordinal);

        // A closed queue's refusal is one drop the service counts at once.
        _extended.Dispose();
        _extended.Write(LogEventLevel.Error, "an entry after the queue closed", "Test");
        Assert.Equal(1, _extended.DroppedEntryCount);

        var shown = PageWithDiagnostics(shown: true);
        await LoadEvents(shown);
        Assert.Contains("extended log has dropped 1 entry since it started", Rendered(shown), StringComparison.Ordinal);

        var hidden = PageWithDiagnostics(shown: false);
        await LoadEvents(hidden);
        Assert.DoesNotContain(Dropped, Rendered(hidden), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALogFileThatCannotBeRotated_IsShown_WithHowFarPastItsLimitItIs(bool diagnostics)
    {
        // aud-a65. A rotation that kept failing was one warning in the application log. This page, where the audit log is
        // read, said nothing while the file grew past its limit. It is shown whether diagnostics are on or not.
        var small = new JsonlLogService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _root,
            ["Audit:MaxFileBytes"] = "1024",
        }).Build(), NullLogger<JsonlLogService>.Instance);
        var active = small.GetAuditLogPaths(DateTime.Now).Last();
        while (!File.Exists(active) || new FileInfo(active).Length < 1024)
            Assert.Equal(JsonlWriteOutcome.Written, small.WriteAudit(AuditRecord("Filler-" + Guid.NewGuid().ToString("N"))));

        var page = PageWithDiagnostics(shown: diagnostics);
        SetProperty(page, "JsonlLog", small);
        long size;
        using (new FileStream(active, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            size = new FileInfo(active).Length;
            Assert.Equal(JsonlWriteOutcome.Written, small.WriteAudit(AuditRecord("Held")));
            await LoadEvents(page);
        }

        var text = Rendered(page);
        Assert.Contains($"cannot rotate its audit log file {Path.GetFileName(active)}", text, StringComparison.Ordinal);
        Assert.Contains($"the file is {size:N0} bytes, {size - 1024:N0} bytes past its limit of {1024:N0} bytes", text, StringComparison.Ordinal);

        // Once the rotation succeeds, the next load shows nothing.
        Assert.Equal(JsonlWriteOutcome.Written, small.WriteAudit(AuditRecord("Rotates")));
        await LoadEvents(page);
        Assert.DoesNotContain("cannot rotate", Rendered(page), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATraceFileThatCannotBeRead_IsShownAsUnreadable_NotAsNoDiagnostics()
    {
        // aud-a49. The trace files' read only logged a failure, so with diagnostics on the page looked complete.
        Assert.Equal(JsonlWriteOutcome.Written, _jsonl.WriteTrace(TraceRecord("a trace step")));
        var page = PageWithDiagnostics(shown: true);

        using (HoldExclusively(TraceFile()))
            await LoadEvents(page);

        var text = Rendered(page);
        Assert.Contains("could not be read", text, StringComparison.Ordinal);
        Assert.Contains(Path.GetFileName(TraceFile()), text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LinesThatCannotBeParsed_AreCountedPerLog_AndShownInOneMutedLine()
    {
        // aud-a49. Each parser dropped a line it could not parse and counted nothing - among them the cut line a writer
        // that died mid-write leaves, which the aud-a28z repair keeps on a line of its own.
        const string Notice = "could not be parsed and";
        Assert.Equal(JsonlWriteOutcome.Written, _jsonl.WriteAudit(AuditRecord("an audit row")));
        Assert.Equal(JsonlWriteOutcome.Written, _jsonl.WriteTrace(TraceRecord("a trace step")));
        WriteOneDiagnostic();

        var whole = PageWithDiagnostics(shown: true);
        await LoadEvents(whole);
        Assert.DoesNotContain(Notice, Rendered(whole), StringComparison.Ordinal);

        AppendCutLine(AuditFile());
        var auditOnly = PageWithDiagnostics(shown: false);
        await LoadEvents(auditOnly);
        Assert.Contains("1 line in the audit log could not be parsed and is not shown.", Rendered(auditOnly), StringComparison.Ordinal);

        AppendCutLine(AuditFile());
        AppendCutLine(TraceFile());
        AppendCutLine(ExtendedFile());
        var everyLog = PageWithDiagnostics(shown: true);
        await LoadEvents(everyLog);
        Assert.Contains(
            "2 lines in the audit log, 1 line in the trace log and 1 line in the extended diagnostic log could not be parsed and are not shown.",
            Rendered(everyLog), StringComparison.Ordinal);

        var withoutDiagnostics = PageWithDiagnostics(shown: false);
        await LoadEvents(withoutDiagnostics);
        Assert.Contains("2 lines in the audit log could not be parsed and are not shown.", Rendered(withoutDiagnostics), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("audit")]
    [InlineData("trace")]
    public async Task AFileThatCannotBeRead_WithALoggerThatThrows_DoesNotEndTheLoad(string stream)
    {
        // aud-a57. The audit and trace reads' catches reported through the page's logger with no guard, so a provider that
        // threw there ended LoadEvents with its exception, the rest of the range unread.
        Assert.Equal(JsonlWriteOutcome.Written, _jsonl.WriteAudit(AuditRecord("an audit row")));
        Assert.Equal(JsonlWriteOutcome.Written, _jsonl.WriteTrace(TraceRecord("a trace step")));
        var logger = new ThrowingLogger();
        var page = PageWithDiagnostics(shown: true, logger);

        using (HoldExclusively(stream == "audit" ? AuditFile() : TraceFile()))
            Assert.Null(await Record.ExceptionAsync(() => LoadEvents(page)));

        Assert.Equal(1, logger.Attempts);
        var text = Rendered(page);
        if (stream == "audit")
        {
            Assert.Contains("Error reading log", text, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("could not be read", text, StringComparison.Ordinal);
            Assert.Contains(Path.GetFileName(TraceFile()), text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AUsageReadThatFails_WithALoggerThatThrows_SaysSo_AndDoesNotEndTheLoad()
    {
        // aud-a64. LoadUsage's catch reported before it set the error, with no guard: a provider that threw left the Usage
        // view's tables empty with no error shown, and took its exception out of the load.
        var notADatabase = Path.Combine(_root, "usage-not-a-database.db");
        File.WriteAllText(notADatabase, "This file is not a SQLite database, so every read of it fails as it opens.");
        var logger = new ThrowingLogger();
        var page = PageWithDiagnostics(shown: false, logger);
        SetProperty(page, "UsageEvents", new UsageEventRepository(new SqliteConnectionFactory(notADatabase)));
        SetProperty(page, "Catalog", new ModuleCatalog());

        Assert.Null(await Record.ExceptionAsync(() => LoadUsage(page)));

        var error = (string?)typeof(Page).GetField("usageError", PrivateInstance)!.GetValue(page);
        Assert.NotNull(error);
        Assert.StartsWith("Could not read usage telemetry: ", error, StringComparison.Ordinal);
        Assert.Equal(1, logger.Attempts);
    }

    [Fact]
    public async Task ANotConfirmedOperation_ShowsItsTraceCompletionRow_AsUndetermined_NotAsFailed()
    {
        // An MFA reset whose delete was answered 202: its audit row is filed Undetermined. With diagnostics on, the trace's
        // completion row of the same operation says Undetermined in the warning badge the audit row has, never a red Failed,
        // and the Result filter files it with the audit row under Undetermined, not under Failed.
        var audit = new AuditService(_jsonl, new OperationTraceService(new ConfigurationBuilder().Build(), _jsonl));
        audit.LogMfaResetAction("admin", "10.0.0.1", "MfaReset_DeleteMethod", "user@contoso.test", success: false, "INC001",
            "The delete was accepted but not confirmed.", extra: new Dictionary<string, object?> { ["result"] = nameof(AuditResult.Undetermined) });

        var page = PageWithDiagnostics(shown: true);
        await LoadEvents(page);

        var completion = Assert.Single(Rows(page), row => row.Texts.Contains("Complete"));
        Assert.Contains("Undetermined", completion.Texts);
        Assert.DoesNotContain("Failed", completion.Texts);
        Assert.Contains("badge bg-warning text-dark", completion.Classes);
        Assert.DoesNotContain("badge bg-danger", completion.Classes);

        SetField(page, "selectedResult", "Failed");
        await LoadEvents(page);
        Assert.Empty(Filtered(page));

        SetField(page, "selectedResult", nameof(AuditResult.Undetermined));
        await LoadEvents(page);
        Assert.Equal(new[] { "Audit", "Trace" }, Filtered(page).Select(e => e.Source).Order());
        Assert.Contains(Filtered(page), e => e.Source == "Trace" && e.Action == "Complete");
    }

    [Fact]
    public async Task TheUsageView_CountsANotConfirmedAction_UnderNotConfirmed_NotUnderFailed()
    {
        // One MFA reset not confirmed, recorded through the audit writer into a usage database on the temp root: the Usage
        // view's row for the module shows it as an action, under "Not confirmed", with nothing under "Failed".
        var usageRepository = new UsageEventRepository(new SqliteConnectionFactory(Path.Combine(_root, "usage.db")));
        var catalog = new ModuleCatalog();
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(Path.Combine(_root, "app"));
        var moduleConfig = new ModuleConfigService(catalog, env,
            TestConfigStore.CreateModuleConfig(Path.Combine(_root, "app")), NullLogger<ModuleConfigService>.Instance);
        var usage = new StoringTelemetry(usageRepository, moduleConfig, catalog);
        var audit = new AuditService(_jsonl, new OperationTraceService(new ConfigurationBuilder().Build(), _jsonl), usage);
        audit.LogMfaResetAction("admin", "10.0.0.1", "MfaReset_DeleteMethod", "user@contoso.test", success: false, "INC001",
            "The delete was accepted but not confirmed.", extra: new Dictionary<string, object?> { ["result"] = nameof(AuditResult.Undetermined) });

        var page = PageWithDiagnostics(shown: false);
        SetProperty(page, "UsageEvents", usageRepository);
        SetProperty(page, "Catalog", catalog);
        SetField(page, "showUsage", true);
        await LoadUsage(page);

        var rows = Rows(page);
        Assert.Matches("<th[^>]*>Failed</th>\\s*<th[^>]*>Not confirmed</th>\\s*<th[^>]*>Sessions</th>", Rendered(page));
        var mfa = Assert.Single(rows, row => row.Texts.FirstOrDefault() == catalog.GetById("MfaReset")!.DisplayName);
        // Opens, Actions, Failed, Not confirmed, Sessions (none: the action came from no browser visit), Actions per open.
        Assert.Equal(new[] { "0", "1", "0", "1", "0", "0.00" }, mfa.Texts.Skip(1));
    }

    // ---- helpers ---------------------------------------------------------------------------------------

    /// <summary>Writes each usage event on the caller's thread, so the view reads it at once.</summary>
    private sealed class StoringTelemetry(UsageEventRepository repository, ModuleConfigService moduleConfig, ModuleCatalog catalog)
        : UsageTelemetryService(repository, moduleConfig, catalog, NullLogger<UsageTelemetryService>.Instance)
    {
        internal override void Enqueue(UsageEvent e) => InsertQueued(e);
    }

    /// <summary>The events the page's filters kept, as (source, action, result).</summary>
    private static List<(string Source, string Action, string Result)> Filtered(Page page)
    {
        var events = (System.Collections.IEnumerable)typeof(Page).GetField("filteredEvents", PrivateInstance)!.GetValue(page)!;
        var shown = new List<(string, string, string)>();
        foreach (var evt in events)
        {
            string Read(string name) => (string)evt.GetType().GetProperty(name)!.GetValue(evt)!;
            shown.Add((Read("Source"), Read("Action"), Read("Result")));
        }

        return shown;
    }

    /// <summary>Each table row the page's render tree carries: its texts and the class of every element in it.</summary>
    private static List<(List<string> Texts, List<string> Classes)> Rows(Page page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", PrivateInstance)!.Invoke(page, [builder]);
        var frames = builder.GetFrames();
        var rows = new List<(List<string>, List<string>)>();
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames.Array[i];
            if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "tr")
                continue;

            var texts = new List<string>();
            var classes = new List<string>();
            for (var j = i + 1; j < i + frame.ElementSubtreeLength; j++)
            {
                var inner = frames.Array[j];
                if (inner.FrameType == RenderTreeFrameType.Text && !string.IsNullOrWhiteSpace(inner.TextContent))
                    texts.Add(inner.TextContent.Trim());
                else if (inner.FrameType == RenderTreeFrameType.Attribute && inner.AttributeName == "class")
                    classes.Add(inner.AttributeValue?.ToString()?.Trim() ?? "");
            }

            rows.Add((texts, classes));
        }

        return rows;
    }

    private static Dictionary<string, object?> AuditRecord(string action) => new()
    {
        ["eventType"] = "audit",
        ["ts"] = DateTime.UtcNow.ToString("O"),
        ["action"] = action,
        ["category"] = "Test",
        ["result"] = "Success",
    };

    private static Dictionary<string, object?> TraceRecord(string stage) => new()
    {
        ["eventType"] = "operation.step",
        ["ts"] = DateTime.UtcNow.ToString("O"),
        ["module"] = "Test",
        ["stage"] = stage,
        ["result"] = "Success",
    };

    /// <summary>A line a writer that died mid-write leaves: the start of a record, ended by the next write's repair.</summary>
    private static void AppendCutLine(string path)
    {
        using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        file.Write(Encoding.UTF8.GetBytes("{\"eventType\":\"audit\",\"action\":\"cut off" + Environment.NewLine));
    }

    private string AuditFile() => _jsonl.GetAuditLogPaths(DateTime.Now).Last();

    private string TraceFile() => _jsonl.GetTraceLogPaths(DateTime.Now).Last();

    private void WriteOneDiagnostic()
    {
        _extended.Write(LogEventLevel.Error, "a diagnostic entry", "Test");
        Assert.True(SpinWait.SpinUntil(() => _extended.GetEntries(DateTime.Today).Entries.Count == 1, TimeSpan.FromSeconds(10)),
            "the extended log never wrote its entry");
    }

    /// <summary>
    /// Takes <paramref name="path"/> with no sharing, as another process can. The consumer that wrote it may still be
    /// closing its handle once the line is readable, so the open is retried for a moment.
    /// </summary>
    private static FileStream HoldExclusively(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(50);
            }
        }
    }

    private string ExtendedFile() =>
        Path.Combine(_root, "ExchangeAdminWeb", $"exchangeadmin_{DateTime.Now:yyyyMMdd}_extended.jsonl");

    private Page PageWithDiagnostics(bool shown, ILogger<Page>? logger = null)
    {
        var page = new Page();
        SetProperty(page, "JsonlLog", _jsonl);
        SetProperty(page, "ExtendedLog", _extended);
        SetProperty(page, "Progress", _progress);
        SetProperty(page, "Logger", logger ?? NullLogger<Page>.Instance);
        SetField(page, "authChecked", true);
        SetField(page, "showDiagnostics", shown);
        return page;
    }

    private static Task LoadEvents(Page page) =>
        (Task)typeof(Page).GetMethod("LoadEvents", PrivateInstance)!.Invoke(page, null)!;

    private static Task LoadUsage(Page page) =>
        (Task)typeof(Page).GetMethod("LoadUsage", PrivateInstance)!.Invoke(page, null)!;

    private static void SetProperty(Page page, string name, object value) =>
        typeof(Page).GetProperty(name, PrivateInstance)!.SetValue(page, value);

    private static void SetField(Page page, string name, object? value) =>
        typeof(Page).GetField(name, PrivateInstance)!.SetValue(page, value);

    /// <summary>The text the page's own render tree carries.</summary>
    private static string Rendered(Page page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", PrivateInstance)!.Invoke(page, [builder]);
        var frames = builder.GetFrames();
        var text = new StringBuilder();
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames.Array[i];
            if (frame.FrameType == RenderTreeFrameType.Text)
                text.Append(frame.TextContent).Append(' ');
            else if (frame.FrameType == RenderTreeFrameType.Markup)
                text.Append(frame.MarkupContent).Append(' ');
        }

        return text.ToString();
    }

    /// <summary>Counts every report and throws once it has, as a failing provider can (aud-a28u).</summary>
    private sealed class ThrowingLogger : ILogger<Page>
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Interlocked.Increment(ref _attempts);
            throw new InvalidOperationException("the logging provider failed");
        }
    }
}
#pragma warning restore BL0006
