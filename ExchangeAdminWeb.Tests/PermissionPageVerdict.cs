using ExchangeAdminWeb.Components.Shared;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Calendar Permissions or Mailbox Permissions opened with its own check held (<see cref="HeldPageVerdict"/>): the real page
/// over its real service, validator and identity resolver on <see cref="ExchangeWriteHarness"/>'s stand-in Exchange, which
/// records every command it is sent, rendered by the real renderer with the recipient look-ahead's pool. The single form is
/// filled in, so a handler that is not stopped goes on to Exchange.
/// </summary>
internal sealed class PermissionPageVerdict : IDisposable
{
    private readonly ActivityProgressService _progress = new();

    public PermissionPageVerdict(ExchangeWriteHarness exchange, object page, string policy, string route, object service, string serviceProperty)
    {
        Exchange = exchange;
        Page = page;
        RecheckBeforeWriteHarness.SetProperty(page, serviceProperty, service);
        RecheckBeforeWriteHarness.SetProperty(page, "Audit", exchange.Audit);
        RecheckBeforeWriteHarness.SetProperty(page, "Email", Substitute.For<EmailService>(exchange.Config, NullLogger<EmailService>.Instance));
        RecheckBeforeWriteHarness.SetProperty(page, "Validator", exchange.NothingProtectedValidator(
            new ExchangeIdentityResolver(exchange.Pool, null!, NullLogger<ExchangeIdentityResolver>.Instance, exchange.Config)));
        RecheckBeforeWriteHarness.SetProperty(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        RecheckBeforeWriteHarness.SetProperty(page, "ClientInfo", new ClientInfoService { IpAddress = "10.0.0.5" });
        RecheckBeforeWriteHarness.SetProperty(page, "JS", Substitute.For<Microsoft.JSInterop.IJSRuntime>());
        RecheckBeforeWriteHarness.SetProperty(page, "Config", exchange.Config);
        RecheckBeforeWriteHarness.SetProperty(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        RecheckBeforeWriteHarness.SetProperty(page, "Logger",
            typeof(NullLogger<>).MakeGenericType(page.GetType()).GetField("Instance")!.GetValue(null)!);
        RecheckBeforeWriteHarness.SetProperty(page, "Progress", _progress);
        RecheckBeforeWriteHarness.SetField(page, "targetMailbox", "shared@contoso.test");
        RecheckBeforeWriteHarness.SetField(page, "affectedUser", "jdoe@contoso.test");
        RecheckBeforeWriteHarness.SetField(page, "ticketNumber", RecheckBeforeWriteHarness.Ticket);
        RecheckBeforeWriteHarness.SetField(page, "onPremTarget", "shared@contoso.test");
        RecheckBeforeWriteHarness.SetField(page, "onPremUser", "jdoe@contoso.test");
        RecheckBeforeWriteHarness.SetField(page, "onPremTicket", RecheckBeforeWriteHarness.Ticket);
        RecheckBeforeWriteHarness.SetField(page, "bulkTicketNumber", RecheckBeforeWriteHarness.Ticket);
        var csv = Substitute.For<Microsoft.AspNetCore.Components.Forms.IBrowserFile>();
        csv.Name.Returns("rows.csv");
        csv.OpenReadStream(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_ => new MemoryStream(
            System.Text.Encoding.UTF8.GetBytes("Target,User,AccessRight,FullAccess,SendAs\nshared@contoso.test,jdoe@contoso.test,Reviewer,true,false\n")));
        RecheckBeforeWriteHarness.SetField(page, "csvFile", csv);
        Verdict = new HeldPageVerdict(policy);
        Verdict.Inject(page, route);
        Opening = HeldPageVerdict.Open(page);
        Rendered = new RenderedPage((Microsoft.AspNetCore.Components.IComponent)page, route,
            services => services.AddSingleton(exchange.Pool));
    }

    public ExchangeWriteHarness Exchange { get; }

    public object Page { get; }

    public HeldPageVerdict Verdict { get; }

    public Task Opening { get; }

    public RenderedPage Rendered { get; }

    /// <summary>Whether the page now shows the recipient look-ahead, which reads Exchange as the operator types.</summary>
    public bool ShowsTheLookAhead() => Rendered.Children().Contains(typeof(RecipientAutocomplete));

    /// <summary>The single change, the on-premises confirmation and the CSV run, invoked as their buttons invoke them: Exchange is sent nothing.</summary>
    public async Task NothingIsSent()
    {
        await RecheckBeforeWriteHarness.Call(Page, "SubmitSingle");
        RecheckBeforeWriteHarness.SetField(Page, "onPremConfirmPending", true);
        await RecheckBeforeWriteHarness.Call(Page, "ConfirmOnPrem");
        RecheckBeforeWriteHarness.SetField(Page, "onPremConfirmPending", false);
        await RecheckBeforeWriteHarness.Call(Page, "ProcessBulk");
        Assert.Empty(Exchange.Calls);
    }

    public void Dispose()
    {
        Rendered.Dispose();
        _progress.Dispose();
    }
}
