using System.Reflection;
using ExchangeAdminWeb.Models.AccountLockoutRemediation;
using ExchangeAdminWeb.Modules;
using Xunit;
using Page = ExchangeAdminWeb.Components.Pages.AccountLockoutRemediation;

namespace ExchangeAdminWeb.Tests;

public sealed class AccountLockoutRemediationTests
{
    [Fact]
    public void ModuleDescriptor_IsFailClosedAndDisabledByDefault()
    {
        var catalog = new ModuleCatalog();
        var module = catalog.GetById("AccountLockoutRemediation");

        Assert.NotNull(module);
        Assert.False(module!.EnabledByDefault);
        Assert.True(module.MainPermission.FailClosed);
        Assert.Equal("account-lockout-remediation", module.Route);
        Assert.Equal("AccountLockoutRemediation", module.MainPermission.PolicyAlias);
    }

    [Fact]
    public void ModuleDescriptor_ExposesLogoffGranularPermission()
    {
        var module = new ModuleCatalog().GetById("AccountLockoutRemediation");

        var permission = Assert.Single(module!.GranularPermissions);
        Assert.Equal("AccountLockoutRemediationLogoff", permission.PolicyAlias);
        Assert.True(permission.FailClosed);
    }

    // Both execute buttons are enabled by the rule of the check behind them - TicketGate, on the ticket
    // sanitized - so a ticket of only a zero-width space leaves them disabled, and one carrying a zero-width space inside
    // a real ticket enables them (it is recorded as "INC0042").
    [Theory]
    [InlineData("\u200B", false)]
    [InlineData("INC\u200B0042", true)]
    public void ExecuteButtons_AreEnabledByTheSanitizedTicket(string ticket, bool enabled)
    {
        var page = PageReadyToExecute(ticket);

        Assert.Equal(enabled, Read(page, "CanExecuteSource"));
        Assert.Equal(enabled, Read(page, "CanExecuteSweep"));
    }

    private static Page PageReadyToExecute(string ticket)
    {
        var page = new Page();
        Set(page, "discoveryResult", new AccountLockoutDiscoveryResult(true, "", [], ["PC1"], []));
        Set(page, "sweepUsers", "jdoe");
        Set(page, "searchBase", "OU=Test,DC=x");
        Set(page, "typedConfirmation", "LOG OFF");
        Set(page, "ticketNumber", ticket);
        return page;
    }

    // The typed confirmation is the phrase in any case, the spaces around it ignored - as Intune Devices reads its own -
    // and nothing else: both execute buttons, as the page renders them, are enabled by it.
    [Theory]
    [InlineData("LOG OFF", true)]
    [InlineData("log off", true)]
    [InlineData("  Log Off  ", true)]
    [InlineData("LOG  OFF", false)]
    [InlineData("LOGOFF", false)]
    [InlineData("LOG OFF NOW", false)]
    [InlineData("", false)]
    public void ExecuteButtons_AsRendered_AreEnabledByThePhraseInAnyCase_Trimmed(string typed, bool enabled)
    {
        var page = PageReadyToExecute("INC0042");
        Set(page, "typedConfirmation", typed);
        Set(page, "authChecked", true);

        var buttons = RenderedButtons(page);

        Assert.Equal(!enabled, buttons["Log Off Source Sessions"]);
        Assert.Equal(!enabled, buttons["Log Off Scoped Sweep"]);
    }

#pragma warning disable BL0006 // the render tree is read as the renderer reads it
    /// <summary>Each button the page renders, by its label: whether it is rendered disabled. The tree is checked as the renderer checks it.</summary>
    private static Dictionary<string, bool> RenderedButtons(Page page)
    {
        using var builder = new Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        (typeof(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
            .Invoke(builder, [page]);
        var frames = builder.GetFrames();
        var all = frames.Array.Take(frames.Count).ToArray();
        var buttons = new Dictionary<string, bool>();
        for (var i = 0; i < all.Length; i++)
        {
            if (all[i].FrameType != Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Element || all[i].ElementName != "button")
                continue;
            var end = i + all[i].ElementSubtreeLength;
            var disabled = false;
            var label = new System.Text.StringBuilder();
            for (var j = i + 1; j < end; j++)
            {
                if (all[j].FrameType == Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Attribute && all[j].AttributeName == "disabled")
                    disabled = all[j].AttributeValue is not false;
                else if (all[j].FrameType == Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text)
                    label.Append(all[j].TextContent);
                else if (all[j].FrameType == Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup)
                    label.Append(all[j].MarkupContent);
            }
            buttons[label.ToString().Trim()] = disabled;
        }
        return buttons;
    }
#pragma warning restore BL0006

    private static void Set(Page page, string field, object value) =>
        typeof(Page).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);

    private static bool Read(Page page, string property) =>
        (bool)typeof(Page).GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
}
