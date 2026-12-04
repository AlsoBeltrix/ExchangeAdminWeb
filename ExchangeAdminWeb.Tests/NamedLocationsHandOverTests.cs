using System.Text.Json;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using NSubstitute;
using static ExchangeAdminWeb.Tests.SubmittedValueHarness;
using Page = ExchangeAdminWeb.Components.Pages.NamedLocations;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Named Locations' CSV export writes its ExportCsv line when the file is sent: one line whether the browser answers
/// or not, none when the call faults as it is made, and the one line when the browser's script fails. The service is
/// configured over a stand-in store and nothing reaches Graph.
/// </summary>
public sealed class NamedLocationsHandOverTests : HandOverPageTests<Page>
{
    protected override string Route => "named-locations";

    private NamedLocationsService ConfiguredService()
    {
        var repository = new ModuleConfigRepository(TestConfigStore.Create(Temp.Path));
        repository.SaveModule("NamedLocations", new Dictionary<string, string> { ["GraphDelineaSecretId"] = "42" });
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(Temp.Path);
        var moduleConfig = new ModuleConfigService(new ModuleCatalog(), env, repository, NullLogger<ModuleConfigService>.Instance);
        return new NamedLocationsService(NullLogger<NamedLocationsService>.Instance,
            new GraphClientFactory(moduleConfig, null!, Substitute.For<IHttpClientFactory>()));
    }

    private static NamedLocation Location(string name) => new()
    {
        DisplayName = name,
        LocationType = NamedLocationType.Ip,
        IsTrusted = true,
        IpRanges = ["10.0.0.0/8"],
        CountryCodes = [],
        IncludeUnknownCountries = false,
        CreatedDateTime = "2026-01-01T00:00:00Z",
        ModifiedDateTime = null!,
    };

    protected override Page PageFor(HandOverScript js)
    {
        var page = new Page();
        Set(page, "LocationService", ConfiguredService());
        Set(page, "Progress", Progress);
        Set(page, "Audit", Audit);
        Set(page, "Logger", NullLogger<Page>.Instance);
        Set(page, "JS", js);
        SetField(page, "authChecked", true);
        SetField(page, "currentUser", @"CONTOSO\operator");
        SetField(page, "clientIpAddress", "10.0.0.5");
        SetField(page, "locations", new List<NamedLocation> { Location("Head office"), Location("Branch") });
        return page;
    }

    protected override Task Export(Page page) => Call(page, "DownloadCsvAsync");

    protected override void AssertTheSentLine(JsonElement row)
    {
        Assert.Equal("ExportCsv", Text(row, "action"));
        Assert.Equal("NamedLocations", Text(row, "category"));
        Assert.Equal("2 rows", Text(row, "target"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal("operator", Text(row, "user"));
        Assert.Equal("10.0.0.5", Text(row, "ip"));
    }

    [Theory]
    [InlineData(HandOverAnswer.Answers)]
    [InlineData(HandOverAnswer.NeverAnswers)]
    public async Task AFileSent_IsRecordedOnce_WithTheLineItHad(HandOverAnswer answer)
    {
        var (page, _) = await SentAndAnsweredOrNot(answer);

        Assert.Equal((true, answer == HandOverAnswer.Answers ? "2 location(s) exported." : FileHandOver.NotConfirmed),
            Assert.Single(Progress.Handles).Outcome);
        Assert.False(Field<bool>(page, "isDownloadingCsv"));
    }

    [Fact]
    public async Task AHandOverThatFaultsAtOnce_RecordsNothing_AndFaultsTheHandlerAsBefore()
    {
        var page = PageFor(new HandOverScript(HandOverAnswer.FaultsAtOnce));

        await Assert.ThrowsAsync<JSDisconnectedException>(() => Export(page));

        Assert.Empty(Rows());
        Assert.False(Field<bool>(page, "isDownloadingCsv"));
        Assert.DoesNotContain(FileHandOver.NotConfirmed, Shown(page), StringComparison.Ordinal);
    }

    protected override string ReloadMethod => "LoadLocations";

    // The service's credential source is absent here, so the reload fails before any request and reads nothing. Refresh
    // is disabled while an export runs; the click is the one a browser sent before the disabled button rendered.
    [Fact]
    public Task TheNotConfirmedNotice_GoesWithAReloadOfTheList() => TheNoticeGoesWithAReloadOfTheList();

    [Fact]
    public Task AnExportsAnswerLostAfterAReload_IsNotSaidOverTheNewList() => AnAnswerLostAfterAReload_IsNotSaidOverTheNewList();

    [Fact]
    public async Task AScriptError_LeavesTheOneSentLine_AndFaultsTheHandlerAsBefore()
    {
        var page = PageFor(new HandOverScript(HandOverAnswer.ScriptError));

        await Assert.ThrowsAsync<JSException>(() => Export(page));

        AssertTheSentLine(Assert.Single(Rows()));
        Assert.False(Field<bool>(page, "isDownloadingCsv"));
        Assert.DoesNotContain(FileHandOver.NotConfirmed, Shown(page), StringComparison.Ordinal);
    }
}
