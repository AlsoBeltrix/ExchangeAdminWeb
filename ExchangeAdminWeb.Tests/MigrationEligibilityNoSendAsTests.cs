using System.Collections;
using System.Text;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components.Forms;
using NSubstitute;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The eligibility check has nothing to do with Send As. It sends no read of who holds it, to either side, and the page,
/// the record and the mail of a check say no word of it - single check and bulk.
/// </summary>
/// <remarks>
/// The real service over <see cref="MigrationStubExchange"/>, whose stand-ins for the two reads of Send As entries
/// answer nothing and log the call, and the page's handlers and render tree. No Exchange, no directory.
/// </remarks>
public sealed class MigrationEligibilityNoSendAsTests : IDisposable
{
    private const string Address = "shared.box@contoso.test";
    private const string Ticket = "INC0001";

    private readonly MigrationStubExchange _exchange = new() { OnPremConfigured = true };

    public MigrationEligibilityNoSendAsTests()
    {
        _exchange.Protection = new Hashtable { ["*"] = "clear" };
    }

    public void Dispose() => _exchange.Dispose();

    // The mailbox where it lives before the move: on-premises for a move to Exchange Online, in Exchange Online for a
    // move back on-premises.
    private void TheMailboxLivesWhereItMovesFrom(MigrationDirection direction)
    {
        if (direction == MigrationDirection.ToCloud)
            _exchange.OnPremMailboxes[Address] = Row(("Identity", Address));
        else
            _exchange.Mailboxes[Address] = CloudMailbox(Address);
    }

    // A read of Send As entries, on either side: Exchange Online's, or the on-premises account's.
    private static bool ReadsSendAs(string call) =>
        call.Contains("Get-RecipientPermission", StringComparison.OrdinalIgnoreCase)
        || call.Contains("Get-ADPermission", StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData(MigrationDirection.ToCloud)]
    [InlineData(MigrationDirection.ToOnPrem)]
    public async Task AnEligibilityCheck_OfAMailboxThatCanBeMoved_SendsNoSendAsRead(MigrationDirection direction)
    {
        TheMailboxLivesWhereItMovesFrom(direction);

        var result = await _exchange.Service().CheckMigrationEligibilityAsync(Address, direction);

        Assert.Equal(MigrationStatus.Eligible, result.Status);
        var calls = _exchange.CallList();
        Assert.NotEmpty(calls);
        Assert.DoesNotContain(calls, ReadsSendAs);

        // The on-premises session of a move to Exchange Online is the size read's: its two reads, and nothing else -
        // not the mailbox whose account's entries a Send As read would ask for.
        string[] onPremises = direction == MigrationDirection.ToCloud
            ? [$"OnPrem Get-MailboxStatistics {Address}", $"OnPrem Get-MailboxStatistics -Archive {Address}"]
            : [];
        Assert.Equal(onPremises, calls.Where(call => call.StartsWith("OnPrem ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(MigrationDirection.ToCloud)]
    [InlineData(MigrationDirection.ToOnPrem)]
    public async Task TheSingleCheck_ShowsRecordsAndMailsNothingOfSendAs(MigrationDirection direction)
    {
        TheMailboxLivesWhereItMovesFrom(direction);
        var email = _exchange.Email();
        var page = Page(email);
        Field("singleEmail").SetValue(page, Address);
        Field("singleTicketNumber").SetValue(page, Ticket);
        Field("singleMigrationDirection").SetValue(page, direction);

        await Call(page, "CheckSingleEligibility");

        Assert.Equal(MigrationStatus.Eligible, Assert.IsType<MigrationEligibilityResult>(Field("singleResult").GetValue(page)).Status);
        Assert.DoesNotContain("Send As", page.RenderText(), StringComparison.OrdinalIgnoreCase);

        var row = Assert.Single(_exchange.AuditEvents(), e => e.GetProperty("action").GetString() == "CheckMigrationEligibility");
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.DoesNotContain(row.EnumerateObject(), field => field.Name.Contains("sendAs", StringComparison.OrdinalIgnoreCase));

        var mail = Assert.Single(email.Mails);
        Assert.Equal([$"Mailbox={Address}", "Eligibility=Eligible"], mail.Rows);
        Assert.Null(mail.Error);

        Assert.DoesNotContain(_exchange.CallList(), ReadsSendAs);
    }

    [Theory]
    [InlineData(MigrationDirection.ToCloud)]
    [InlineData(MigrationDirection.ToOnPrem)]
    public async Task TheBulkCheck_ShowsNothingOfSendAs_AndSendsNoSendAsRead(MigrationDirection direction)
    {
        TheMailboxLivesWhereItMovesFrom(direction);
        var page = Page(_exchange.Email());
        Field("csvFile").SetValue(page, Csv("wave-a.csv", Address));
        Field("bulkTicketNumber").SetValue(page, Ticket);
        Field("migrationDirection").SetValue(page, direction);
        Field("tabIndex").SetValue(page, 1);

        await Call(page, "CheckBulkEligibility");

        var checkedRows = Assert.IsType<MigrationBatchResult>(Field("bulkResult").GetValue(page));
        Assert.Equal((1, 1, 0), (checkedRows.EligibleUsers, checkedRows.TotalUsers, checkedRows.UndeterminedUsers));
        Assert.DoesNotContain("Send As", page.RenderText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_exchange.CallList(), ReadsSendAs);
    }

    private RenderableMigration Page(RecordingEmail email)
    {
        var page = _exchange.Page(_exchange.Service());
        Set(page, "Email", email);
        Set(page, "Progress", new RecordingProgress());
        return page;
    }

    private static IBrowserFile Csv(string name, params string[] addresses)
    {
        var file = Substitute.For<IBrowserFile>();
        file.Name.Returns(name);
        file.OpenReadStream(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(_ => new MemoryStream(Encoding.UTF8.GetBytes("EmailAddress\n" + string.Join("\n", addresses) + "\n")));
        return file;
    }
}
