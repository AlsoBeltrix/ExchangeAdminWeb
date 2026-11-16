using System.Net;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging.Abstractions;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.MfaReset;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The MFA Reset permission is asked again after the protected-principal check, as the last thing the page awaits
/// before the reset: an operator whose permission is withdrawn while that check runs removes nothing and is refused
/// as an operator without the permission is.
/// </summary>
/// <remarks>
/// The compiled page's ExecuteReset, driven by reflection over the real <see cref="MfaResetService"/> and a stand-in
/// Graph that lists one phone method for the user and accepts its delete.
/// </remarks>
public sealed class MfaResetRecheckBeforeWriteTests : IDisposable
{
    private const string Target = "jo.doe@contoso.com";
    private const string ListMethods = $"GET /users/{Target}/authentication/methods";
    private const string DeleteThePhone = $"DELETE /users/{Target}/authentication/phoneMethods/m1";

    private readonly RecheckBeforeWriteHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task PermissionWithdrawnWhileTheProtectionCheckRan_RemovesNothing_AndRecordsTheRefusal()
    {
        var page = PageWithMethodsListed();
        _h.DuringTheProtectionCheck = () => _h.Permitted = false;

        await Call(page, "ExecuteReset");

        Assert.Empty(_h.Graph.Requests);
        Assert.Equal(["MfaReset", ProtectionCheck, "MfaReset"], _h.Asked);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("MfaReset_Execute", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Target, Text(row, "target"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied", Text(row, "error"));

        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal("Authorization denied.", shown.Message);
        Assert.Equal(0, _h.AdminNotifications());
    }

    [Fact]
    public async Task PermissionHeldThroughTheProtectionCheck_IsAskedAgainAfterIt_AndTheMethodIsRemoved()
    {
        var page = PageWithMethodsListed();

        await Call(page, "ExecuteReset");

        Assert.Equal(["MfaReset", ProtectionCheck, "MfaReset"], _h.Asked);
        Assert.Equal([ListMethods, DeleteThePhone], _h.Graph.Requests);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("MfaReset_Execute", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.Equal(1, _h.AdminNotifications());
    }

    private static MfaResetResult Shown(Page page) =>
        (MfaResetResult)typeof(Page).GetField("result", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(page)!;

    /// <summary>The page with the user's methods listed, a ticket typed and the confirmation accepted.</summary>
    private Page PageWithMethodsListed()
    {
        _h.Graph[ListMethods] = (HttpStatusCode.OK,
            """{"value":[{"@odata.type":"#microsoft.graph.phoneAuthenticationMethod","id":"m1","phoneNumber":"+1 555 0100"}]}""");
        _h.Graph[DeleteThePhone] = (HttpStatusCode.NoContent, "");

        var page = new Page();
        _h.Inject(page);
        SetProperty(page, "MfaService", new MfaResetService(NullLogger<MfaResetService>.Instance, _h.GraphClientsFor("MfaReset")));
        SetField(page, "listedUpn", Target);
        SetField(page, "ticketNumber", Ticket);
        SetField(page, "methods", new List<AuthMethod> { new() { Id = "m1", MethodType = "Phone", Detail = "+1 555 0100" } });
        SetField(page, "resetConfirmPending", true);
        return page;
    }
}
