using System.Reflection;
using ExchangeAdminWeb.Components.Pages;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The completion time typed for "Schedule completion" is read in the operator's own time zone - the browser's - named
/// beside the box before anything is typed. A zone the browser does not give, or the server cannot resolve, is refused in
/// plain words in place of the box: no time can be confirmed, and the server's zone is never used instead.
/// </summary>
/// <remarks>
/// The page's own zone read over a stand-in browser, its confirm step's compiled render tree (checked by the renderer's own
/// tree check), and the UTC instant its Confirm gate reads. Asia/Kolkata has no daylight saving and is UTC+05:30, so the
/// expected instant does not depend on the date or on the zone of the machine the test runs on. No Exchange.
/// </remarks>
public sealed class MigrationScheduleZoneTests : IDisposable
{
    private const string Kolkata = "Asia/Kolkata";

    private readonly MigrationStubExchange _exchange = new();

    public void Dispose() => _exchange.Dispose();

    /// <summary>The browser, as far as the page asks it anything: its time zone, or a failure to give one.</summary>
    private sealed class Browser(string? zone) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            identifier == "getBrowserTimeZone" && zone is not null
                ? ValueTask.FromResult((TValue)(object)zone)
                : ValueTask.FromException<TValue>(new JSException($"{identifier} could not answer"));
    }

    /// <summary>The page with "Schedule completion" staged, after it has read the zone the browser answers (null: the call fails).</summary>
    private RenderableMigration StagedSchedule(string? browserZone)
    {
        var page = _exchange.Page(_exchange.Service());
        Set(page, "JS", new Browser(browserZone));
        Set(page, "Logger", NullLogger<Migration>.Instance);
        var read = (Task)typeof(Migration).GetMethod("ReadScheduleZoneAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, null)!;
        Assert.True(read.IsCompletedSuccessfully, "The page's time-zone read must finish without a renderer.");
        Field("pendingBatchAction").SetValue(page, MigrationBatchAction.Schedule);
        Field("pendingActionLabel").SetValue(page, "Schedule completion");
        Field("pendingActionTicket").SetValue(page, "INC0042");
        return page;
    }

    private static void Type(Migration page, string value) => Field("pendingScheduleAtLocal").SetValue(page, value);

    private static DateTime? ConfirmedInstant(Migration page) =>
        (DateTime?)typeof(Migration).GetProperty("PendingScheduleUtc", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page);

#pragma warning disable BL0006 // the confirm step's compiled render tree is read directly; no renderer is involved
    /// <summary>The confirm step's text, and whether it renders a time box; its tree checked as the renderer checks it.</summary>
    private static (string Text, bool HasTimeBox) RenderConfirmStep(Migration page)
    {
        var fragment = (RenderFragment)typeof(Migration).GetProperty("PendingActionConfirm", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(page)!;
        using var builder = new RenderTreeBuilder();
        fragment(builder);
        (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - test stale"))
            .Invoke(builder, [page]);
        var frames = builder.GetFrames();
        var all = frames.Array.Take(frames.Count).ToList();
        var text = string.Concat(all.Select(frame => frame.FrameType switch
        {
            RenderTreeFrameType.Text => frame.TextContent,
            RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
        var timeBox = all.Any(frame => frame.FrameType == RenderTreeFrameType.Attribute
            && frame.AttributeName == "type" && Equals(frame.AttributeValue, "datetime-local"));
        return (text, timeBox);
    }
#pragma warning restore BL0006

    [Fact]
    public void TheTypedTime_IsReadInTheBrowsersZone_WhichIsNamedBesideTheBox()
    {
        var page = StagedSchedule(Kolkata);

        // Before anything is typed, the zone is already named.
        var (before, hasBox) = RenderConfirmStep(page);
        Assert.True(hasBox);
        Assert.Contains($"Times are in your browser's time zone, {Kolkata}.", before, StringComparison.Ordinal);

        Type(page, "2099-01-15T09:00");

        var expected = new DateTime(2099, 1, 15, 3, 30, 0, DateTimeKind.Utc);
        var instant = ConfirmedInstant(page);
        Assert.Equal(expected, instant);
        Assert.Equal(DateTimeKind.Utc, instant!.Value.Kind);
        Assert.Contains("= 2099-01-15 03:30 UTC", RenderConfirmStep(page).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "Your browser's time zone could not be read, so a schedule cannot be set here: its times would name no moment. The other batch actions still work; reload the page to try again.")]
    [InlineData("", "Your browser's time zone could not be read, so a schedule cannot be set here: its times would name no moment. The other batch actions still work; reload the page to try again.")]
    [InlineData("Not/AZone", "Your browser reports its time zone as 'Not/AZone', but this server cannot resolve that name, so a schedule cannot be set here, and reloading the page will not change that.")]
    public void AZoneThatCannotBeRead_IsRefusedInPlainWords_AndNoTimeCanBeConfirmed(string? browserZone, string refusal)
    {
        var page = StagedSchedule(browserZone);
        // A time typed before the box went away (or raced in) is still not read in any zone.
        Type(page, "2099-01-15T09:00");

        var (text, hasBox) = RenderConfirmStep(page);

        Assert.Contains(refusal, text, StringComparison.Ordinal);
        Assert.False(hasBox);
        Assert.DoesNotContain("UTC", text, StringComparison.Ordinal);
        Assert.Null(ConfirmedInstant(page));
    }

    [Fact]
    public void ATimeTheClocksSkipInTheBrowsersZone_NamesNoMoment_AndIsRefused()
    {
        var page = StagedSchedule("America/New_York");
        Type(page, "2099-03-08T02:30");

        Assert.Null(ConfirmedInstant(page));
        Assert.Contains("That time, 2099-03-08 02:30, does not exist in America/New_York: the clocks skip it.",
            RenderConfirmStep(page).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void APastTime_IsStillRefused()
    {
        var page = StagedSchedule(Kolkata);
        Type(page, "2001-01-15T09:00");

        Assert.Null(ConfirmedInstant(page));
        Assert.Contains("That time has already passed.", RenderConfirmStep(page).Text, StringComparison.Ordinal);
    }
}
