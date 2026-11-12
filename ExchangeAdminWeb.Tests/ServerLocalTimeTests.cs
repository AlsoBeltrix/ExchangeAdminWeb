using System.Reflection;
using ExchangeAdminWeb.Components.Pages;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The one place a stored time becomes the text a page shows: this server's clock, year to minute, blank for no time.
/// </summary>
public class ServerLocalTimeTests
{
    private static readonly DateTime Instant = new(2026, 1, 2, 10, 30, 45, DateTimeKind.Utc);

    /// <summary>The expected text, built from the parts of the server-clock time and not by the format string under test.</summary>
    private static string OnTheServersClock(DateTime utc)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.Local);
        return $"{local.Year:D4}-{local.Month:D2}-{local.Day:D2} {local.Hour:D2}:{local.Minute:D2}";
    }

    [Fact]
    public void NoTime_IsBlank()
    {
        Assert.Equal("", ServerLocalTime.ToMinute(null));
    }

    [Fact]
    public void AUtcTime_IsShownOnTheServersClock_ToTheMinute()
    {
        Assert.Equal(OnTheServersClock(Instant), ServerLocalTime.ToMinute(Instant));
    }

    [Fact]
    public void ATimeThatNamesNoZone_IsReadAsUtc()
    {
        var unspecified = DateTime.SpecifyKind(Instant, DateTimeKind.Unspecified);

        Assert.Equal(OnTheServersClock(Instant), ServerLocalTime.ToMinute(unspecified));
    }

    [Fact]
    public void ATimeAlreadyOnTheServersClock_IsNotMovedAgain()
    {
        var local = new DateTime(2026, 1, 2, 10, 30, 45, DateTimeKind.Local);

        Assert.Equal("2026-01-02 10:30", ServerLocalTime.ToMinute(local));
    }

    [Fact]
    public void TheEventLogsRotationWarning_NamesWhenItBegan_OnTheServersClock()
    {
        var text = (string)typeof(AdminEventLog)
            .GetMethod("RotationFailureText", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [new LogRotationFailure("audit", "audit.jsonl", Instant, 2048, 1024)])!;

        Assert.Contains($"has not since {OnTheServersClock(Instant)}: the file is", text, StringComparison.Ordinal);
    }
}
