using System.Globalization;
using System.Reflection;
using ExchangeAdminWeb.Services;
using AdminSettingsPage = ExchangeAdminWeb.Components.Pages.AdminSettings;
using ModuleConfigPage = ExchangeAdminWeb.Components.Pages.ModuleConfig;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The line under a Verify button: what the three panes say for a Verify stored from an earlier session, and for the
/// report of a Verify run in this one. Each page test calls the page's own summary method on a page holding that state.
/// </summary>
public sealed class VerifySummaryTests
{
    private const string StoredAt = "2026-11-03T14:05:09.1234567+00:00";

    private static readonly VerifyLastEntry Last = new(StoredAt, @"CONTOSO\alice", 12, 3, 1, 2);

    private static readonly VerifyReport Report = new(DateTimeOffset.Parse(StoredAt, CultureInfo.InvariantCulture), [], []);

    private static string OnTheServersClock =>
        DateTimeOffset.Parse(StoredAt, CultureInfo.InvariantCulture).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string StoredSentence =>
        $@"Last verified {OnTheServersClock} by CONTOSO\alice: 12 entries, 3 findings, 1 ignored, 2 could not be verified.";

    private static string ReportSentence =>
        $"Verified 0 entries at {OnTheServersClock}: 0 findings, 0 ignored, 0 could not be verified.";

    // ---- the two shared members ----

    [Fact]
    public void AStoredVerify_SaysWhenOnTheServersClock_ByWhom_AndItsCounts() =>
        Assert.Equal(StoredSentence, Last.Summary());

    [Fact]
    public void AStoredVerify_WhoseTimeCannotBeRead_ShowsTheTimeAsStored() =>
        Assert.Equal(
            @"Last verified some time ago by CONTOSO\alice: 12 entries, 3 findings, 1 ignored, 2 could not be verified.",
            (Last with { At = "some time ago" }).Summary());

    [Fact]
    public void AReport_GivesItsTimeOnTheServersClock_ToTheMinute() =>
        Assert.Equal(OnTheServersClock, Report.LocalTime());

    // ---- the panes ----

    [Fact]
    public void AdminSettings_ProtectedPrincipals_ShowsTheStoredVerify() =>
        Assert.Equal(StoredSentence, Summary(new AdminSettingsPage(), "VerifySummaryText", ("ppVerifyLast", Last)));

    [Fact]
    public void AdminSettings_ProtectedPrincipals_ShowsThisSessionsReport() =>
        Assert.Equal(ReportSentence, Summary(new AdminSettingsPage(), "VerifySummaryText", ("ppVerifyReport", Report), ("ppVerifyLast", Last)));

    [Theory]
    [InlineData(VerifyIgnoreList.SectionAccessStore, "accessVerifyLast")]
    [InlineData(VerifyIgnoreList.ModuleAdminsStore, "adminsVerifyLast")]
    public void ModuleConfig_Groups_ShowTheStoredVerify(string store, string field) =>
        Assert.Equal(StoredSentence, Summary(new ModuleConfigPage(), "GroupVerifySummaryText", [store], (field, Last)));

    [Theory]
    [InlineData(VerifyIgnoreList.SectionAccessStore, "accessVerifyReport")]
    [InlineData(VerifyIgnoreList.ModuleAdminsStore, "adminsVerifyReport")]
    public void ModuleConfig_Groups_ShowThisSessionsReport(string store, string field) =>
        Assert.Equal(ReportSentence, Summary(new ModuleConfigPage(), "GroupVerifySummaryText", [store], (field, Report)));

    [Fact]
    public void ModuleConfig_Settings_ShowTheStoredVerify() =>
        Assert.Equal(StoredSentence, Summary(new ModuleConfigPage(), "ConfigVerifySummaryText", ("configVerifyLast", Last)));

    [Fact]
    public void ModuleConfig_Settings_ShowThisSessionsReport() =>
        Assert.Equal(ReportSentence, Summary(new ModuleConfigPage(), "ConfigVerifySummaryText", ("configVerifyReport", Report)));

    private static string Summary(object page, string method, params (string Field, object Value)[] state) =>
        Summary(page, method, [], state);

    private static string Summary(object page, string method, object[] arguments, params (string Field, object Value)[] state)
    {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (var (field, value) in state)
            page.GetType().GetField(field, Private)!.SetValue(page, value);
        return (string)page.GetType().GetMethod(method, Private)!.Invoke(page, arguments)!;
    }
}
