using System.Reflection;
using System.Security.Claims;
using System.Text;
using ExchangeAdminWeb.Components.Pages;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Runs the CSV handler of the Mailbox Permissions or the Calendar Permissions page through its compiled code: the
/// page is made, its injected services and the bulk form's fields are set by reflection, and <c>ProcessBulk</c> is
/// invoked - so what the page asks of the authorization service per row, and what it hands its service, is executed
/// rather than read off its source.
/// </summary>
/// <remarks>
/// The service, the validator and the mail service are the caller's - a service over <see cref="ExchangeWriteHarness"/>'s
/// stand-in cmdlets, a real validator, a substitute mail service - and the authorization service is a stand-in that
/// answers each policy as the caller says and keeps every policy it was asked, in order. Nothing reaches Exchange, a
/// directory, a vault or a mail relay.
/// </remarks>
internal static class PermissionPagesCsvRunner
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public const string FileName = "rows.csv";

    /// <summary>What a run left on the page, and what it asked.</summary>
    /// <param name="Bulk">The page's bulk result, or null when the run was refused before the file was read.</param>
    /// <param name="Banner">The page's banner, set only when the run was refused or its summary could not be recorded or mailed.</param>
    /// <param name="PoliciesAsked">Every policy the page, and the delegates it handed its service, asked - in order.</param>
    public sealed record Run(BulkOperationResult? Bulk, PermissionResult? Banner, IReadOnlyList<string> PoliciesAsked);

    /// <param name="service">A <see cref="MailboxPermissionService"/> runs the Mailbox Permissions page, a <see cref="CalendarPermissionService"/> the Calendar Permissions page.</param>
    /// <param name="grant">Add (or Set) when true, Remove when false.</param>
    /// <param name="holds">Whether the operator holds a policy, given its name and how many times it has been asked before.</param>
    /// <param name="opened">
    /// The page as another account opened it: that account's name, the address the page read for it, and the client info
    /// the page asks for a click's address. Null, the default, opens the page under the harness's operator with
    /// <paramref name="ip"/> as the circuit's own address.
    /// </param>
    public static async Task<Run> ProcessBulkAsync(ExchangeWriteHarness h, ExchangeServiceBase service, PermissionValidator validator, EmailService email,
        bool grant, Func<string, int, bool> holds, string csv, string ip = "10.0.0.5", string ticket = "INC100",
        (string By, string Address, ClientInfoService ClientInfo)? opened = null)
    {
        var mailbox = service is MailboxPermissionService;
        var asked = new List<string>();
        var auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(new AuthenticationState(h.Operator));
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call =>
            {
                var policy = call.ArgAt<string>(2);
                int before;
                lock (asked)
                {
                    before = asked.Count(name => name == policy);
                    asked.Add(policy);
                }
                return holds(policy, before) ? AuthorizationResult.Success() : AuthorizationResult.Failed();
            });
        var file = Substitute.For<IBrowserFile>();
        file.Name.Returns(FileName);
        file.OpenReadStream(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_ => new MemoryStream(Encoding.UTF8.GetBytes(csv)));

        ComponentBase page = mailbox ? new MailboxPermissions() : new CalendarPermissions();
        void Set(string property, object? value) => page.GetType().GetProperty(property, Members)!.SetValue(page, value);
        void SetField(string field, object? value) => page.GetType().GetField(field, Members)!.SetValue(page, value);
        T? Field<T>(string field) => (T?)page.GetType().GetField(field, Members)!.GetValue(page);

        Set("AuthStateProvider", auth);
        Set("AuthorizationService", authorization);
        Set("Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        Set("Tickets", new TicketGate(new ServiceNowService(h.Config, NullLogger<ServiceNowService>.Instance, Substitute.For<IHttpClientFactory>())));
        Set("Validator", validator);
        Set("Audit", h.Audit);
        Set("Email", email);
        // The circuit's own address is the one the page read when it opened.
        Set("ClientInfo", opened?.ClientInfo ?? new ClientInfoService { IpAddress = ip });
        Set("Logger", mailbox ? NullLogger<MailboxPermissions>.Instance : NullLogger<CalendarPermissions>.Instance);
        Set("Progress", new ActivityProgressService());
        Set(mailbox ? "MailboxService" : "CalendarService", service);
        SetField("currentUser", opened?.By ?? ExchangeWriteHarness.OperatorLogonName);
        SetField("authChecked", true); // the page's own check passed when it opened; the run is what is driven
        SetField("clientIpAddress", opened?.Address ?? ip);
        SetField(mailbox ? "bulkIsAdd" : "bulkIsSet", grant);
        SetField("bulkTicketNumber", ticket);
        SetField("csvFile", file);

        await (Task)page.GetType().GetMethod("ProcessBulk", Members)!.Invoke(page, null)!;

        Assert.False(Field<bool>("isLoading"));
        return new Run(Field<BulkOperationResult>("bulkResult"), Field<PermissionResult>("result"), asked);
    }
}
