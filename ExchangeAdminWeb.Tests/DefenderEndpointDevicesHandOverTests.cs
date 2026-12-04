using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.DefenderEndpointDevices;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Defender for Endpoint Devices' CSV export writes its ExportCsv line when the file is sent. A browser that does not
/// answer leaves that line alone - no failure line, no error shown, the sent-not-confirmed sentence instead. A call that
/// faults as it is made leaves only the failure line it left before; a script error leaves two lines, sent then failed.
/// </summary>
public sealed class DefenderEndpointDevicesHandOverTests : HandOverPageTests<Page>
{
    private const string SafeError = "CSV export could not be completed. Try Download CSV again.";

    protected override string Route => "defender-endpoint-devices";

    protected override Page PageFor(HandOverScript js)
    {
        var store = Substitute.For<IConfigStore>();
        store.Read(Arg.Any<Func<SqliteConnection, Dictionary<string, string>>>())
            .Returns(_ => new Dictionary<string, string> { ["GraphDelineaSecretId"] = "1" });
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(Temp.Path);
        var moduleConfig = new ModuleConfigService(new ModuleCatalog(), env, new ModuleConfigRepository(store), NullLogger<ModuleConfigService>.Instance);

        var page = new Page();
        Set(page, "DeviceService", new DefenderEndpointDeviceService(moduleConfig, null!, null!, null!));
        Set(page, "Progress", Progress);
        Set(page, "Audit", Audit);
        Set(page, "Logger", NullLogger<Page>.Instance);
        Set(page, "JS", js);
        SetField(page, "authChecked", true);
        SetField(page, "currentUser", @"CONTOSO\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        IReadOnlyList<DefenderDevice> rows =
        [
            new DefenderDevice { Id = "m1", ComputerDnsName = "one.contoso.test" },
            new DefenderDevice { Id = "m2", ComputerDnsName = "two.contoso.test" },
        ];
        SetField(page, "result", DefenderDeviceListResult.CompleteRun(rows, rows.Count, 1, 1, 100,
            DefenderDiscoveryEnrichmentState.Succeeded, null, 1, 1));
        return page;
    }

    protected override Task Export(Page page) => Call(page, "DownloadCsvAsync");

    private static void AssertCommon(JsonElement row)
    {
        Assert.Equal("ExportCsv", Text(row, "action"));
        Assert.Equal("DefenderEndpointDevices", Text(row, "category"));
        Assert.Equal("operator", Text(row, "user"));
        Assert.Equal("10.0.0.5", Text(row, "ip"));
        Assert.Equal("Unknown", Text(row, "RequestFiltersEvaluation"));
    }

    protected override void AssertTheSentLine(JsonElement row)
    {
        AssertCommon(row);
        Assert.Equal("2 rows", Text(row, "target"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(2, row.GetProperty("Devices").GetInt32());
    }

    private static void AssertTheFailureLine(JsonElement row)
    {
        AssertCommon(row);
        Assert.Equal("Device inventory", Text(row, "target"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(SafeError, Text(row, "error"));
        Assert.Equal(2, row.GetProperty("SelectedDevices").GetInt32());
    }

    [Theory]
    [InlineData(HandOverAnswer.Answers)]
    [InlineData(HandOverAnswer.NeverAnswers)]
    public async Task AFileSent_IsRecordedOnce_WithTheLineItHad_AndNoFailure(HandOverAnswer answer)
    {
        var (page, shown) = await SentAndAnsweredOrNot(answer);

        Assert.Null(Field<string?>(page, "csvExportError"));
        Assert.DoesNotContain(SafeError, shown, StringComparison.Ordinal);
        Assert.Equal((true, answer == HandOverAnswer.Answers ? "2 device(s) exported." : FileHandOver.NotConfirmed),
            Assert.Single(Progress.Handles).Outcome);
        Assert.False(Field<bool>(page, "isDownloadingCsv"));
    }

    [Fact]
    public async Task AHandOverThatFaultsAtOnce_LeavesOnlyTheFailureLine_AsBefore()
    {
        var page = PageFor(new HandOverScript(HandOverAnswer.FaultsAtOnce));

        await Export(page);

        AssertTheFailureLine(Assert.Single(Rows()));
        var shown = Shown(page);
        Assert.Contains(SafeError, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
        Assert.False(Field<bool>(page, "isDownloadingCsv"));
    }

    [Fact]
    public async Task AScriptError_LeavesTheSentLineThenTheFailureLine()
    {
        var page = PageFor(new HandOverScript(HandOverAnswer.ScriptError));

        await Export(page);

        var rows = Rows();
        Assert.Equal(2, rows.Count);
        AssertTheSentLine(rows[0]);
        AssertTheFailureLine(rows[1]);
        var shown = Shown(page);
        Assert.Contains(SafeError, shown, StringComparison.Ordinal);
        Assert.DoesNotContain(FileHandOver.NotConfirmed, shown, StringComparison.Ordinal);
    }
}
