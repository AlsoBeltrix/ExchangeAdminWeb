using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using NSubstitute;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.BitLockerRecovery;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// BitLocker Recovery's key export writes its audit line when the file is sent: one line, with the action and fields
/// it had, whether the browser answers or not; none when the call faults as it is made. A browser that never answers
/// is told on the page as sent and not confirmed, and the click handler ends normally.
/// </summary>
public sealed class BitLockerRecoveryHandOverTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly AuditService _audit;
    private readonly RecordingProgress _progress = new();

    public BitLockerRecoveryHandOverTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _temp.Path,
        }).Build();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        _audit = new AuditService(log, new OperationTraceService(config, log));
    }

    public void Dispose() => _temp.Dispose();

    private Page PageFor(HandOverScript js)
    {
        var page = new Page();
        Set(page, "Progress", _progress);
        Set(page, "Audit", _audit);
        Set(page, "Logger", NullLogger<Page>.Instance);
        Set(page, "JS", js);
        SetField(page, "authChecked", true);
        SetField(page, "currentUser", @"CONTOSO\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "searched", true);
        SetField(page, "searchTicket", "INC0001");
        SetField(page, "results", new List<BitLockerRecoveryKey>
        {
            new() { RowId = 1, ComputerName = "PC-01", RecoveryPassword = "111111-222222-333333-444444-555555-666666-777777-888888", KeyId = "KEY-1",
                FirstSeenSource = "archive", ResultSource = BitLockerRecoveryKeySource.Archive },
            new() { RowId = 2, ComputerName = "PC-02", RecoveryPassword = "211111-222222-333333-444444-555555-666666-777777-888888", KeyId = "KEY-2",
                FirstSeenSource = "archive", ResultSource = BitLockerRecoveryKeySource.Archive },
        });
        return page;
    }

    private void AssertTheSentLine(System.Text.Json.JsonElement row)
    {
        Assert.Equal("ExportRecoveryKeysCsv", Text(row, "action"));
        Assert.Equal("BitLockerRecovery", Text(row, "category"));
        Assert.Equal("2 keys", Text(row, "target"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("INC0001", Text(row, "ticket"));
        Assert.Equal("operator", Text(row, "user"));
        Assert.Equal("10.0.0.5", Text(row, "ip"));
    }

    private static string Shown(Page page)
    {
        using var rendered = new RenderedPage(page, "bitlocker-recovery");
        return rendered.Text();
    }

    [Theory]
    [InlineData(HandOverAnswer.Answers)]
    [InlineData(HandOverAnswer.NeverAnswers)]
    public async Task AFileSent_IsRecordedOnce_WithTheLineItHad(HandOverAnswer answer)
    {
        var js = new HandOverScript(answer);
        var page = PageFor(js);
        js.AnswerWhen = () => HandOverRows.Count(_temp.Path) == 1;

        var handler = Call(page, "DownloadCsvAsync");
        await handler;

        Assert.True(handler.IsCompletedSuccessfully);
        Assert.True(js.HeldAtAnswer, "the line was not written before the browser answered");
        Assert.Equal("downloadFile", Assert.Single(js.Calls).Identifier);
        AssertTheSentLine(Assert.Single(AuditRows(_temp.Path)));
        var shown = Shown(page);
        if (answer == HandOverAnswer.Answers)
        {
            Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
            Assert.Equal((true, "2 recovery key(s) exported."), Assert.Single(_progress.Handles).Outcome);
        }
        else
        {
            Assert.Contains(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
            Assert.DoesNotContain("failed", shown, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("downloaded", shown, StringComparison.OrdinalIgnoreCase);
            Assert.Equal((true, FileHandOver.NotConfirmed), Assert.Single(_progress.Handles).Outcome);
        }
    }

    /// <summary>
    /// The real service over a local archive file in the test's folder holding one key, for PC-03: a search finds it,
    /// and live Active Directory is never asked.
    /// </summary>
    private BitLockerRecoveryService SearchFindingOneKey()
    {
        var archivePath = Path.Combine(_temp.Path, "archive.db");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = archivePath,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE recovery_keys (
                    short_computer_name TEXT NOT NULL COLLATE NOCASE,
                    recovery_password   TEXT NOT NULL,
                    key_guid            TEXT,
                    volume_guid         TEXT,
                    created_utc         TEXT,
                    computer_dn         TEXT,
                    first_seen_source   TEXT NOT NULL,
                    first_seen_utc      TEXT NOT NULL,
                    last_seen_utc       TEXT NOT NULL,
                    last_seen_in_ad_utc TEXT,
                    PRIMARY KEY (short_computer_name, recovery_password)
                );
                INSERT INTO recovery_keys (short_computer_name, recovery_password, key_guid, created_utc,
                    first_seen_source, first_seen_utc, last_seen_utc, last_seen_in_ad_utc)
                VALUES ('PC-03', '311111-222222-333333-444444-555555-666666-777777-888888', 'KEY-3',
                    '2024-01-01T00:00:00.0000000Z', 'Export', '2024-01-01T00:00:00.0000000Z', '2024-01-01T00:00:00.0000000Z', NULL);
                """;
            command.ExecuteNonQuery();
        }

        var env = NSubstitute.Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.ContentRootPath.Returns(_temp.Path);
        var moduleConfig = new ModuleConfigService(new ExchangeAdminWeb.Modules.ModuleCatalog(), env,
            TestConfigStore.CreateModuleConfig(_temp.Path), NullLogger<ModuleConfigService>.Instance);
        moduleConfig.SaveModuleConfig("BitLockerRecovery", new Dictionary<string, string> { ["ArchiveDatabasePath"] = archivePath });
        var gate = NSubstitute.Substitute.For<ITicketValidator>();
        gate.ValidateAsync(NSubstitute.Arg.Any<string>(), NSubstitute.Arg.Any<string?>())
            .Returns(Task.FromResult(new TicketGateResult(TicketGateOutcome.Accepted, null)));
        return new BitLockerRecoveryService(moduleConfig, NSubstitute.Substitute.For<IBitLockerLiveDirectorySearch>(), gate,
            NullLogger<BitLockerRecoveryService>.Instance);
    }

    private Page SearchablePageFor(HandOverScript js)
    {
        var page = PageFor(js);
        Set(page, "RecoveryService", SearchFindingOneKey());
        SetField(page, "searchTerm", "PC-03");
        SetField(page, "ticketNumber", "INC0002");
        return page;
    }

    private static Task Search(RenderedPage rendered) =>
        HandOverPageTests<Page>.ClickTheButtonThatRuns(rendered, "SearchAsync");

    // The notice is about the keys that were sent; a new search replaces them, and the notice goes with them.
    [Fact]
    public async Task TheNotConfirmedNotice_GoesWhenANewSearchReplacesTheKeys()
    {
        var page = SearchablePageFor(new HandOverScript(HandOverAnswer.NeverAnswers));
        using var rendered = new RenderedPage(page, "bitlocker-recovery");
        await Call(page, "DownloadCsvAsync");
        Assert.Contains(FileHandOver.NotConfirmed, rendered.Text(), StringComparison.Ordinal);

        await Search(rendered);

        var shown = rendered.Text();
        Assert.Contains("PC-03", shown, StringComparison.Ordinal); // the new search's key is on the page
        Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
    }

    // An export's answer that is lost only after a new search has replaced the keys says nothing over the new search.
    [Fact]
    public async Task AnExportsAnswerLostAfterANewSearch_IsNotSaidOverTheNewSearch()
    {
        var js = new HandOverScript(HandOverAnswer.NeverAnswers);
        var page = SearchablePageFor(js);
        var searched = false;
        js.AnswerWhen = () => Volatile.Read(ref searched);
        using var rendered = new RenderedPage(page, "bitlocker-recovery");
        rendered.Text();

        var export = Call(page, "DownloadCsvAsync");
        await HandOverRows.WaitFor(_temp.Path, 1);
        await Search(rendered);
        Volatile.Write(ref searched, true);
        await export;

        Assert.True(js.HeldAtAnswer);
        var shown = rendered.Text();
        Assert.Contains("PC-03", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHandOverThatFaultsAtOnce_RecordsNothing_AndFaultsTheHandlerAsBefore()
    {
        var js = new HandOverScript(HandOverAnswer.FaultsAtOnce);
        var page = PageFor(js);

        await Assert.ThrowsAsync<JSDisconnectedException>(() => Call(page, "DownloadCsvAsync"));

        Assert.Empty(AuditRows(_temp.Path));
        Assert.DoesNotContain(FileHandOver.NotConfirmed, Shown(page), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AScriptError_LeavesTheOneSentLine_AndFaultsTheHandlerAsBefore()
    {
        var js = new HandOverScript(HandOverAnswer.ScriptError);
        var page = PageFor(js);

        await Assert.ThrowsAsync<JSException>(() => Call(page, "DownloadCsvAsync"));

        AssertTheSentLine(Assert.Single(AuditRows(_temp.Path)));
        Assert.DoesNotContain(FileHandOver.NotConfirmed, Shown(page), StringComparison.Ordinal);
    }
}
