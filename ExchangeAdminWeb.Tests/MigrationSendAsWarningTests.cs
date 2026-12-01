using System.Collections;
using System.Management.Automation;
using System.Text;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components.Forms;
using NSubstitute;
using static ExchangeAdminWeb.Tests.MigrationStubExchange;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A move does not carry Send As to the other side. The eligibility check of a mailbox that can be moved reads who holds
/// Send As where the mailbox lives today and shows it as a warning beside the verdict: it never changes the verdict, and
/// a read that fails is said as such, never as "no holders".
/// </summary>
/// <remarks>
/// The real service over <see cref="MigrationStubExchange"/> - Exchange Online in the pool, on-premises Exchange in the
/// service's own seams - and the page's handlers and render tree. No Exchange, no directory.
/// </remarks>
public sealed class MigrationSendAsWarningTests : IDisposable
{
    private const string Address = "shared.box@contoso.test";
    private const string Other = "other.box@contoso.test";
    private const string Ticket = "INC0001";
    private const string Refusal = "the account lacks the role that reads permissions";

    // The mailbox's own entry as this host's Windows names it - the name the service compares a row's with - so the
    // fixtures hold on a host of any language.
    private static readonly string Self = MailboxPermissionService.SelfAccountName ?? MailboxPermissionService.SelfSid;

    private readonly MigrationStubExchange _exchange = new() { OnPremConfigured = true };

    public MigrationSendAsWarningTests()
    {
        _exchange.Protection = new Hashtable { ["*"] = "clear" };
    }

    public void Dispose() => _exchange.Dispose();

    // A mailbox in Exchange Online, checked for the move back on-premises.
    private Task<MigrationEligibilityResult> ToOnPrem()
    {
        _exchange.Mailboxes[Address] = CloudMailbox(Address);
        return _exchange.Service().CheckMigrationEligibilityAsync(Address, MigrationDirection.ToOnPrem);
    }

    // A mailbox on-premises, not in Exchange Online, checked for the move there.
    private Task<MigrationEligibilityResult> ToCloud()
    {
        _exchange.OnPremMailboxes[Address] = Row(("Identity", Address));
        return _exchange.Service().CheckMigrationEligibilityAsync(Address, MigrationDirection.ToCloud);
    }

    private static PSObject CloudEntry(string trustee, bool inherited = false, string type = "Allow") =>
        Row(("Trustee", trustee), ("AccessControlType", type), ("AccessRights", new[] { "SendAs" }), ("IsInherited", inherited));

    private static PSObject OnPremEntry(string user, string right = "Send-As", bool inherited = false, bool deny = false, string applies = "All") =>
        Row(("User", user), ("ExtendedRights", new[] { right }), ("IsInherited", inherited), ("Deny", deny), ("InheritanceType", applies));

    // The holders a side's rows come to, as the warning lists them.
    private static string[] OnPremHolders(IEnumerable<PSObject> rows) => [.. MailboxPermissionService.OnPremSendAsHolders(rows).Select(holder => holder.Shown)];

    private static string[] OnPremHolders(IEnumerable<PSObject> rows, string? selfName) =>
        [.. MailboxPermissionService.OnPremSendAsHolders(rows, selfName).Select(holder => holder.Shown)];

    private static string[] CloudHolders(IEnumerable<PSObject> rows) => [.. MailboxPermissionService.ExchangeOnlineSendAsHolders(rows).Select(holder => holder.Shown)];

    private static string[] CloudHolders(IEnumerable<PSObject> rows, string? selfName) =>
        [.. MailboxPermissionService.ExchangeOnlineSendAsHolders(rows, selfName).Select(holder => holder.Shown)];

    // ---- the move back on-premises: Exchange Online's entries ------------------------------------

    [Fact]
    public async Task AMoveBackOnPremises_NamesWhoHoldsSendAsInExchangeOnline_AndStaysEligible()
    {
        _exchange.SendAsEntries[Address] = new ArrayList
        {
            CloudEntry(Self),
            CloudEntry("carol@contoso.test"),
            CloudEntry("dave@contoso.test"),
            CloudEntry("carol@contoso.test"),
            CloudEntry("erin@contoso.test", inherited: true),
            CloudEntry("frank@contoso.test", type: "Deny"),
            CloudEntry("S-1-5-10"),
        };

        var result = await ToOnPrem();

        Assert.Equal(MigrationStatus.Eligible, result.Status);
        Assert.Empty(result.IneligibilityReasons);
        var sendAs = Assert.IsType<MigrationSendAsHolders>(result.SendAs);
        Assert.Equal(["carol@contoso.test", "dave@contoso.test", "erin@contoso.test (inherited)"], sendAs.Holders);
        Assert.True(sendAs.NeedsAttention);
        Assert.Equal("Send As on this mailbox is held in Exchange Online by: carol@contoso.test; dave@contoso.test; erin@contoso.test (inherited). "
            + "A name listed may be a group, whose members hold Send As through it. Send As does not move with the mailbox: grant it again after the move with Mailbox Permissions.", sendAs.Notice);
        Assert.Contains($"Get-RecipientPermission {Address}", _exchange.CallList());
    }

    // A group or a service account granted Send As on the container that holds the mailboxes: every mailbox shows the
    // entry as inherited, its trustee can send today, and loses it at the move. It is a holder, never "no one".
    [Fact]
    public async Task AHolderWhoseOnlyEntryIsInherited_IsListedAndMarked_NeverSaidAsNoOne()
    {
        _exchange.OnPremPermissionEntries[Address] = new ArrayList { OnPremEntry(Self), OnPremEntry("CONTOSO\\helpdesk", inherited: true) };

        var result = await ToCloud();

        var sendAs = Assert.IsType<MigrationSendAsHolders>(result.SendAs);
        Assert.Equal(["CONTOSO\\helpdesk (inherited)"], sendAs.Holders);
        Assert.True(sendAs.NeedsAttention);
        Assert.Equal("Send As on this mailbox is held on-premises by: CONTOSO\\helpdesk (inherited). "
            + "A name listed may be a group, whose members hold Send As through it. Send As does not move with the mailbox: grant it again after the move with Mailbox Permissions.", sendAs.Notice);
        Assert.DoesNotContain("No one holds", sendAs.Notice, StringComparison.Ordinal);
    }

    // An entry of the trustee's own on the mailbox outranks an inherited one, in whichever order they are reported.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHolderWithAnEntryOfItsOwnAndAnInheritedOne_IsListedOnce_Unmarked(bool inheritedFirst)
    {
        PSObject[] rows = inheritedFirst
            ? [OnPremEntry("CONTOSO\\carol", inherited: true), OnPremEntry("CONTOSO\\carol")]
            : [OnPremEntry("CONTOSO\\carol"), OnPremEntry("CONTOSO\\carol", inherited: true)];

        Assert.Equal(["CONTOSO\\carol"], OnPremHolders(rows));
        Assert.Equal(["carol@contoso.test"], CloudHolders([CloudEntry("carol@contoso.test", inherited: inheritedFirst), CloudEntry("carol@contoso.test", inherited: !inheritedFirst)]));
    }

    // Neither side's entries say what a trustee is, so wherever a name is listed the warning says it may be a group -
    // and says nothing of the kind where no name is.
    [Fact]
    public void WhereverAHolderIsListed_TheWarningSaysItMayBeAGroup()
    {
        const string group = " A name listed may be a group, whose members hold Send As through it.";
        Assert.Equal(group, MigrationSendAsHolders.MayBeAGroup);

        Assert.Contains(group, MigrationSendAsHolders.Read("on-premises", ["CONTOSO\\helpdesk"]).Notice, StringComparison.Ordinal);
        Assert.Contains(group, MigrationSendAsHolders.Read("on-premises", [], ["CONTOSO\\ops"]).Notice, StringComparison.Ordinal);
        Assert.DoesNotContain(group, MigrationSendAsHolders.Read("on-premises", []).Notice, StringComparison.Ordinal);
        Assert.DoesNotContain(group, MigrationSendAsHolders.NotRead("on-premises", "the read failed").Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoHolders_IsSaidAsNone_AndAsksNothingOfTheOperator()
    {
        _exchange.SendAsEntries[Address] = new ArrayList { CloudEntry(Self) };

        var result = await ToOnPrem();

        var sendAs = Assert.IsType<MigrationSendAsHolders>(result.SendAs);
        Assert.Empty(sendAs.Holders!);
        Assert.False(sendAs.NeedsAttention);
        Assert.Equal("No one holds Send As on this mailbox in Exchange Online.", sendAs.Notice);
    }

    // The two ways a cmdlet fails: a terminating error, and an error it writes. Neither is "no holders", and neither
    // changes the verdict.
    [Theory]
    [InlineData("throw")]
    [InlineData("error")]
    public async Task ASendAsReadThatFails_IsSaidAsNotRead_NeverAsNoHolders_AndDoesNotBlock(string how)
    {
        if (how == "throw")
            _exchange.Failures["Get-RecipientPermission"] = Refusal;
        else
            _exchange.Failures["Get-RecipientPermission"] = Refused(Refusal);

        var result = await ToOnPrem();

        Assert.Equal(MigrationStatus.Eligible, result.Status);
        Assert.Empty(result.IneligibilityReasons);
        var sendAs = Assert.IsType<MigrationSendAsHolders>(result.SendAs);
        Assert.Null(sendAs.Holders);
        Assert.True(sendAs.NeedsAttention);
        Assert.Equal($"Who holds Send As on this mailbox in Exchange Online could not be read: Get-RecipientPermission failed: {Refusal}. "
            + "Send As does not move with the mailbox: check it by hand, and grant it again after the move with Mailbox Permissions.", sendAs.Notice);
        Assert.DoesNotContain("No one holds", sendAs.Notice, StringComparison.Ordinal);
    }

    // ---- a cancellation-type failure of the read is the read's failure ---------------------------

    // Exchange and remoting raise cancellation-type exceptions of their own - a request that timed out - and no caller's
    // token is in play on this path. Such a failure is "could not be read" for that mailbox, never a changed verdict.
    public static TheoryData<string, MigrationDirection> CancellationTypes()
    {
        var data = new TheoryData<string, MigrationDirection>();
        // The two a stand-in can raise as themselves. A PipelineStoppedException thrown from a stand-in does not arrive as
        // one, so a case for it would pass whatever the catch did; the catch has no filter, which covers it.
        foreach (var type in new[] { nameof(OperationCanceledException), nameof(TaskCanceledException) })
        {
            data.Add(type, MigrationDirection.ToOnPrem);
            data.Add(type, MigrationDirection.ToCloud);
        }
        return data;
    }

    private static Exception CancellationOf(string type) => type == nameof(TaskCanceledException)
        ? new TaskCanceledException("the request timed out")
        : new OperationCanceledException("the request was cancelled by the transport");

    private void TheSendAsReadRaises(Exception failure, MigrationDirection direction) =>
        _exchange.Behaviour[direction == MigrationDirection.ToCloud ? "OnPremSendAsReadThrows" : "SendAsReadThrows"] = failure;

    [Theory]
    [MemberData(nameof(CancellationTypes))]
    public async Task ACancellationTypeRaisedByTheSendAsRead_IsNotRead_AndTheMailboxStaysEligible(string type, MigrationDirection direction)
    {
        TheSendAsReadRaises(CancellationOf(type), direction);

        var result = direction == MigrationDirection.ToCloud ? await ToCloud() : await ToOnPrem();

        Assert.Equal(MigrationStatus.Eligible, result.Status);
        Assert.Empty(result.IneligibilityReasons);
        var sendAs = Assert.IsType<MigrationSendAsHolders>(result.SendAs);
        Assert.Null(sendAs.Holders);
        Assert.StartsWith($"Who holds Send As on this mailbox {sendAs.Where} could not be read: ", sendAs.Notice, StringComparison.Ordinal);
    }

    // The bulk check has no catch around a row: a throw out of one row's check loses every row of the file.
    [Theory]
    [MemberData(nameof(CancellationTypes))]
    public async Task ACancellationTypeRaisedByTheSendAsRead_LosesNoRowOfABulkFile(string type, MigrationDirection direction)
    {
        foreach (var address in new[] { Address, Other })
        {
            if (direction == MigrationDirection.ToCloud)
                _exchange.OnPremMailboxes[address] = Row(("Identity", address));
            else
                _exchange.Mailboxes[address] = CloudMailbox(address);
        }
        TheSendAsReadRaises(CancellationOf(type), direction);

        using var csv = new MemoryStream(Encoding.UTF8.GetBytes($"EmailAddress\n{Address}\n{Other}\n"));
        var checkedRows = await _exchange.Service().CheckBulkMigrationEligibilityAsync(csv, direction);

        Assert.Equal((2, 2, 0), (checkedRows.TotalUsers, checkedRows.EligibleUsers, checkedRows.UndeterminedUsers));
        Assert.All(checkedRows.EligibilityResults, row => Assert.Null(Assert.IsType<MigrationSendAsHolders>(row.SendAs).Holders));
    }

    [Fact]
    public async Task TheSingleCheck_WhoseSendAsReadRaisesACancellationType_StaysEligible_AndSaysTheReadFailed()
    {
        _exchange.Mailboxes[Address] = CloudMailbox(Address);
        TheSendAsReadRaises(new TaskCanceledException("the request timed out"), MigrationDirection.ToOnPrem);
        var page = Page(_exchange.Email());
        Field("singleEmail").SetValue(page, Address);
        Field("singleTicketNumber").SetValue(page, Ticket);
        Field("singleMigrationDirection").SetValue(page, MigrationDirection.ToOnPrem);

        await Call(page, "CheckSingleEligibility");

        Assert.Equal(MigrationStatus.Eligible, Assert.IsType<MigrationEligibilityResult>(Field("singleResult").GetValue(page)).Status);
        var text = page.RenderText();
        Assert.Contains("Who holds Send As on this mailbox in Exchange Online could not be read: ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be determined", text, StringComparison.OrdinalIgnoreCase);
    }

    // A cancel of the caller's own token, if one is ever passed, is still a cancel.
    [Fact]
    public async Task ACancelOfTheCallersOwnToken_StillCancels()
    {
        _exchange.Mailboxes[Address] = CloudMailbox(Address);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _exchange.Service().ReadSendAsHoldersAsync(Address, MigrationDirection.ToOnPrem, cancelled.Token));
    }

    // ---- a list read in part is not the list ----------------------------------------------------

    private const string CutShort = "There are more results available than are currently displayed. To view them, increase the value for the ResultSize parameter.";

    // Past its default result size the cmdlet cuts the list with a warning and no error: every entry is asked for.
    [Fact]
    public async Task EveryEntryIsAskedFor_SoALongListIsNotCutAtTheDefaultSize()
    {
        _exchange.Behaviour["SendAsDefaultResultSize"] = 2;
        _exchange.SendAsEntries[Address] = new ArrayList { CloudEntry("carol@contoso.test"), CloudEntry("dave@contoso.test"), CloudEntry("erin@contoso.test") };

        var sendAs = Assert.IsType<MigrationSendAsHolders>((await ToOnPrem()).SendAs);

        Assert.Equal(["carol@contoso.test", "dave@contoso.test", "erin@contoso.test"], sendAs.Holders);
        Assert.Null(sendAs.Incomplete);
    }

    // A read that answered with a warning all the same is not taken as the whole list: what it read is listed, and the
    // warning says the list may not be complete, in the read's own words.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadThatAnswersWithAWarning_IsListedAsPossiblyIncomplete_NeverAsNoOne(bool anyRead)
    {
        _exchange.Behaviour["SendAsReadWarns"] = CutShort;
        if (anyRead)
            _exchange.SendAsEntries[Address] = new ArrayList { CloudEntry("carol@contoso.test") };

        var result = await ToOnPrem();

        Assert.Equal(MigrationStatus.Eligible, result.Status);
        var sendAs = Assert.IsType<MigrationSendAsHolders>(result.SendAs);
        var reason = $"the read answered with a warning ({CutShort.TrimEnd('.')})";
        Assert.Equal(reason, sendAs.Incomplete);
        Assert.True(sendAs.NeedsAttention);
        Assert.Equal(anyRead
            ? $"Send As on this mailbox is held in Exchange Online by: carol@contoso.test. The list may not be complete: {reason}. Check Send As by hand as well. "
                + "A name listed may be a group, whose members hold Send As through it. Send As does not move with the mailbox: grant it again after the move with Mailbox Permissions."
            : $"No holder of Send As on this mailbox in Exchange Online was read, but the list may not be complete: {reason}. "
                + "Send As does not move with the mailbox: check it by hand, and grant it again after the move with Mailbox Permissions.", sendAs.Notice);
        Assert.DoesNotContain("No one holds", sendAs.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOnPremisesReadThatAnswersWithAWarning_IsListedAsPossiblyIncomplete()
    {
        _exchange.Behaviour["OnPremSendAsReadWarns"] = "the directory answered in part";
        _exchange.OnPremPermissionEntries[Address] = new ArrayList { OnPremEntry("CONTOSO\\carol") };

        var sendAs = Assert.IsType<MigrationSendAsHolders>((await ToCloud()).SendAs);

        Assert.Equal(["CONTOSO\\carol"], sendAs.Holders);
        Assert.Equal("the read answered with a warning (the directory answered in part)", sendAs.Incomplete);
    }

    // A list read in part, with holders through the account and none by name: "no one is granted Send As by name" is an
    // absolute claim, and is not made of a list that may not be whole.
    [Fact]
    public async Task AListReadInPart_WithNoHolderByName_NeverSaysNoOneIsGrantedIt()
    {
        _exchange.Behaviour["OnPremSendAsReadWarns"] = "the directory answered in part";
        _exchange.OnPremPermissionEntries[Address] = new ArrayList { AccountEntry("CONTOSO\\ops", new[] { "GenericAll" }) };

        var sendAs = Assert.IsType<MigrationSendAsHolders>((await ToCloud()).SendAs);

        Assert.Empty(sendAs.Holders!);
        Assert.True(sendAs.NeedsAttention);
        Assert.Equal("No holder granted Send As by name on this mailbox on-premises was read, but the list may not be complete: "
            + "the read answered with a warning (the directory answered in part). Check Send As by hand as well. "
            + "Send As also comes with full control of its account, held by: CONTOSO\\ops. "
            + "A name listed may be a group, whose members hold Send As through it. "
            + "It does not move with the mailbox: after the move, grant Send As with Mailbox Permissions to anyone listed who sends as this mailbox.", sendAs.Notice);
        Assert.DoesNotContain("No one is granted", sendAs.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASessionWithoutTheCmdlet_IsNotRead_AndDoesNotBlock()
    {
        _exchange.Missing.Add("Get-RecipientPermission");

        var result = await ToOnPrem();

        Assert.Equal(MigrationStatus.Eligible, result.Status);
        Assert.Null(Assert.IsType<MigrationSendAsHolders>(result.SendAs).Holders);
    }

    [Fact]
    public async Task AMailboxThatCannotBeMoved_IsNotAskedForItsHolders()
    {
        // No cloud mailbox at the address: not eligible to move back, so there is no move to warn about.
        var result = await _exchange.Service().CheckMigrationEligibilityAsync(Address, MigrationDirection.ToOnPrem);

        Assert.Equal(MigrationStatus.Ineligible, result.Status);
        Assert.Null(result.SendAs);
        Assert.DoesNotContain(_exchange.CallList(), call => call.StartsWith("Get-RecipientPermission", StringComparison.Ordinal));
    }

    // ---- the move to Exchange Online: the on-premises account's entries --------------------------

    [Fact]
    public async Task AMoveToExchangeOnline_NamesWhoHoldsSendAsOnPremises_FromTheAccountsOwnEntries()
    {
        _exchange.OnPremPermissionEntries[Address] = new ArrayList
        {
            OnPremEntry(Self),
            OnPremEntry("CONTOSO\\carol"),
            OnPremEntry("CONTOSO\\dave", right: "Send As"),
            OnPremEntry("CONTOSO\\erin", inherited: true),
            OnPremEntry("CONTOSO\\frank", deny: true),
            OnPremEntry("CONTOSO\\gina", right: "Receive-As"),
            OnPremEntry("CONTOSO\\henry", applies: "Descendents"),
            OnPremEntry("BUILTIN\\Administrators"),
            OnPremEntry("S-1-5-21-1-2-3-1104"),
        };
        // Another mailbox's entries, which the read of this one must not be answered with.
        _exchange.OnPremPermissionEntries[Other] = new ArrayList { OnPremEntry("CONTOSO\\zed") };

        var result = await ToCloud();

        Assert.Equal(MigrationStatus.Eligible, result.Status);
        var sendAs = Assert.IsType<MigrationSendAsHolders>(result.SendAs);
        Assert.Equal(["CONTOSO\\carol", "CONTOSO\\dave", "CONTOSO\\erin (inherited)", "BUILTIN\\Administrators", "S-1-5-21-1-2-3-1104"], sendAs.Holders);
        Assert.StartsWith("Send As on this mailbox is held on-premises by: CONTOSO\\carol; CONTOSO\\dave; CONTOSO\\erin (inherited); BUILTIN\\Administrators; S-1-5-21-1-2-3-1104. ", sendAs.Notice, StringComparison.Ordinal);
        Assert.Contains($"OnPrem Get-Mailbox {Address}", _exchange.CallList());
        Assert.Contains($"OnPrem Get-ADPermission {Address}", _exchange.CallList()); // the stand-in logs the mailbox the pipeline was asked for
    }

    // Two mailboxes in one file, each with entries of its own: each row is answered with its own, never the other's.
    [Fact]
    public async Task TwoMailboxesInOneFile_AreEachAnsweredWithTheirOwnEntries()
    {
        _exchange.OnPremMailboxes[Address] = Row(("Identity", Address));
        _exchange.OnPremMailboxes[Other] = Row(("Identity", Other));
        _exchange.OnPremPermissionEntries[Address] = new ArrayList { OnPremEntry("CONTOSO\\carol") };
        _exchange.OnPremPermissionEntries[Other] = new ArrayList { OnPremEntry("CONTOSO\\zed") };

        using var csv = new MemoryStream(Encoding.UTF8.GetBytes($"EmailAddress\n{Address}\n{Other}\n"));
        var checkedRows = await _exchange.Service().CheckBulkMigrationEligibilityAsync(csv, MigrationDirection.ToCloud);

        Assert.Equal(["CONTOSO\\carol"], checkedRows.EligibilityResults[0].SendAs!.Holders);
        Assert.Equal(["CONTOSO\\zed"], checkedRows.EligibilityResults[1].SendAs!.Holders);
    }

    // The Send As read failing the ways a read fails - the cmdlet refuses, the session has no such cmdlet, on-premises
    // Exchange holds no such mailbox - is its own answer, beside sizes that were read and stand.
    [Theory]
    [InlineData("refused")]
    [InlineData("no such cmdlet")]
    [InlineData("no such mailbox")]
    public async Task AnOnPremisesSendAsReadThatFails_IsSaidAsNotRead_DoesNotBlock_AndLosesNoSize(string how)
    {
        if (how == "refused")
            _exchange.Failures["OnPrem Get-ADPermission"] = Refusal;
        else if (how == "no such cmdlet")
            _exchange.Missing.Add("OnPrem Get-ADPermission");

        var result = how == "no such mailbox"
            ? await _exchange.Service().CheckMigrationEligibilityAsync(Address, MigrationDirection.ToCloud)
            : await ToCloud();

        Assert.Equal(MigrationStatus.Eligible, result.Status);
        Assert.Empty(result.IneligibilityReasons);
        Assert.Null(result.MailboxSizeUnreadable);
        Assert.Null(result.ArchiveSizeUnreadable);
        Assert.Equal((2.5, 0.5), (result.MailboxSizeGB, result.ArchiveSizeGB));
        var sendAs = Assert.IsType<MigrationSendAsHolders>(result.SendAs);
        Assert.Null(sendAs.Holders);
        Assert.StartsWith("Who holds Send As on this mailbox on-premises could not be read: the on-premises read failed: ", sendAs.Notice, StringComparison.Ordinal);
        if (how == "refused")
            Assert.Contains(Refusal, sendAs.Notice, StringComparison.Ordinal);
    }

    // ---- one on-premises session for a mailbox's sizes and its Send As ---------------------------

    [Fact]
    public async Task AMoveToExchangeOnline_ReadsItsSizesAndItsSendAs_InOneOnPremisesSession()
    {
        _exchange.OnPremPermissionEntries[Address] = new ArrayList { OnPremEntry("CONTOSO\\carol") };

        var result = await ToCloud();

        Assert.Equal(1, _exchange.OnPremSessions);
        Assert.Equal(["CONTOSO\\carol"], result.SendAs!.Holders);
        Assert.Equal(
            [$"OnPrem Get-MailboxStatistics {Address}", $"OnPrem Get-MailboxStatistics -Archive {Address}", $"OnPrem Get-Mailbox {Address}", $"OnPrem Get-ADPermission {Address}"],
            _exchange.CallList().Where(call => call.StartsWith("OnPrem ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ABulkFile_OpensOneOnPremisesSessionPerMailbox()
    {
        _exchange.OnPremMailboxes[Address] = Row(("Identity", Address));
        _exchange.OnPremMailboxes[Other] = Row(("Identity", Other));

        using var csv = new MemoryStream(Encoding.UTF8.GetBytes($"EmailAddress\n{Address}\n{Other}\n"));
        var checkedRows = await _exchange.Service().CheckBulkMigrationEligibilityAsync(csv, MigrationDirection.ToCloud);

        Assert.Equal(2, checkedRows.EligibleUsers);
        Assert.Equal(2, _exchange.OnPremSessions);
    }

    // A size that could not be read does not lose a Send As read that is wanted, made in the same session after it.
    [Theory]
    [InlineData("OnPrem Get-MailboxStatistics")]
    [InlineData("OnPrem Get-MailboxStatistics -Archive")]
    public async Task ASizeThatCouldNotBeRead_DoesNotLoseASendAsReadThatIsWanted(string sizeRead)
    {
        _exchange.OnPremMailboxes[Address] = Row(("Identity", Address));
        _exchange.OnPremPermissionEntries[Address] = new ArrayList { OnPremEntry("CONTOSO\\carol") };
        _exchange.Failures[sizeRead] = Refusal;

        var (sizes, sendAs) = await _exchange.Service().ReadOnPremSizesAndSendAsAsync(Address, _ => true, TestContext.Current.CancellationToken);

        Assert.NotNull(sizes.MailboxUnreadable ?? sizes.ArchiveUnreadable);
        Assert.Equal(["CONTOSO\\carol"], Assert.IsType<MigrationSendAsHolders>(sendAs).Holders);
        Assert.Equal(1, _exchange.OnPremSessions);
    }

    // No session, so neither read: the Send As answer says so, with the reason the sizes give, and is never "no one".
    [Fact]
    public async Task WhenNoOnPremisesSessionCouldBeOpened_TheSendAsAnswerSaysSo()
    {
        _exchange.OnPremMailboxes[Address] = Row(("Identity", Address));
        _exchange.Failures["OnPrem Connect"] = Refusal;

        var (sizes, read) = await _exchange.Service().ReadOnPremSizesAndSendAsAsync(Address, _ => true, TestContext.Current.CancellationToken);

        var sendAs = Assert.IsType<MigrationSendAsHolders>(read);
        Assert.Equal(Refusal, sizes.MailboxUnreadable);
        Assert.Null(sendAs.Holders);
        Assert.Equal($"the on-premises session it is read in was not opened: {Refusal}", sendAs.Unreadable);
        Assert.DoesNotContain(_exchange.CallList(), call => call.StartsWith("OnPrem Get-ADPermission", StringComparison.Ordinal));
    }

    // ---- the Send As read is made only for a mailbox its sizes leave eligible --------------------

    // A mailbox the sizes make ineligible, or leave undetermined, shows no Send As warning: its verdict does not wait on
    // a read it does not show. The session is asked, once the sizes are in, whether the read is wanted at all.
    [Theory]
    [InlineData("over the limit")]
    [InlineData("archive over the limit")]
    [InlineData("a size that could not be read")]
    public async Task AMailboxItsSizesDoNotLeaveEligible_IsNotAskedForItsSendAsHolders(string how)
    {
        _exchange.OnPremPermissionEntries[Address] = new ArrayList { OnPremEntry("CONTOSO\\carol") };
        if (how == "over the limit")
            _exchange.Behaviour["OnPremMailboxSize"] = "150 GB (161,061,273,600 bytes)";
        else if (how == "archive over the limit")
            _exchange.Behaviour["OnPremArchiveSize"] = "150 GB (161,061,273,600 bytes)";
        else
            _exchange.Failures["OnPrem Get-MailboxStatistics"] = Refusal;

        var result = await ToCloud();

        Assert.Equal(how == "a size that could not be read" ? MigrationStatus.Undetermined : MigrationStatus.Ineligible, result.Status);
        Assert.Null(result.SendAs);
        Assert.DoesNotContain(_exchange.CallList(), call => call.StartsWith("OnPrem Get-Mailbox ", StringComparison.Ordinal) || call.StartsWith("OnPrem Get-ADPermission", StringComparison.Ordinal));
        Assert.Equal(1, _exchange.OnPremSessions);
        // The verdict is the sizes' own, as it was.
        Assert.Equal(how switch
        {
            "over the limit" => "Primary mailbox size (150.00 GB) exceeds the per-mailbox limit (99 GB)",
            "archive over the limit" => "Archive size (150.00 GB) exceeds the per-mailbox limit (99 GB)",
            _ => $"Could not be determined: the on-premises mailbox size could not be read: Get-MailboxStatistics failed: {Refusal}",
        }, Assert.Single(result.IneligibilityReasons));
    }

    // ---- what the rows say: nothing named for an environment ------------------------------------

    // Windows weighs an object's entries in this order: a Deny written on it, an allow written on it, an inherited Deny,
    // an inherited allow. The three tests below are that order.

    // A Deny written on the mailbox itself comes first: its trustee cannot send, whatever allows they have and wherever
    // the rows are reported, so they are not a holder.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void ADenyWrittenOnTheMailbox_RemovesItsTrustee_WhateverTheirAllows(bool allowInherited, bool denyFirst)
    {
        var allow = OnPremEntry("CONTOSO\\frank", inherited: allowInherited);
        var deny = OnPremEntry("contoso\\FRANK", deny: true);
        PSObject[] rows = denyFirst ? [deny, allow, OnPremEntry("CONTOSO\\carol")] : [allow, OnPremEntry("CONTOSO\\carol"), deny];

        Assert.Equal(["CONTOSO\\carol"], OnPremHolders(rows));

        var cloudAllow = CloudEntry("frank@contoso.test", inherited: allowInherited);
        var cloudDeny = CloudEntry("frank@contoso.test", type: "Deny");
        Assert.Equal(["carol@contoso.test"], CloudHolders(denyFirst ? [cloudDeny, cloudAllow, CloudEntry("carol@contoso.test")] : [cloudAllow, CloudEntry("carol@contoso.test"), cloudDeny]));
    }

    // "Deny broadly on the container, allow the exception on the mailbox": the allow written on the mailbox comes before
    // the inherited Deny, so its trustee can send today, loses it at the move, and is a holder like any other.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAllowWrittenOnTheMailbox_BeatsAnInheritedDeny_AndItsTrusteeIsAHolder(bool denyFirst)
    {
        var allow = OnPremEntry("CONTOSO\\frank");
        var deny = OnPremEntry("contoso\\FRANK", inherited: true, deny: true);

        Assert.Equal(["CONTOSO\\frank"], OnPremHolders(denyFirst ? [deny, allow] : [allow, deny]));

        var cloudAllow = CloudEntry("frank@contoso.test");
        var cloudDeny = CloudEntry("frank@contoso.test", inherited: true, type: "Deny");
        Assert.Equal(["frank@contoso.test"], CloudHolders(denyFirst ? [cloudDeny, cloudAllow] : [cloudAllow, cloudDeny]));
    }

    // An inherited Deny against allows that are all inherited too: which wins is decided by which container is nearer
    // the mailbox, and the rows do not say. The trustee is listed, with the doubt - never dropped on a guess.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnInheritedDenyBesideAllowsThatAreAllInherited_ListsTheTrustee_WithTheDoubt(bool denyFirst)
    {
        var allow = OnPremEntry("CONTOSO\\frank", inherited: true);
        var deny = OnPremEntry("contoso\\FRANK", inherited: true, deny: true);

        Assert.Equal(["CONTOSO\\frank (inherited; an inherited Deny may override it)"], OnPremHolders(denyFirst ? [deny, allow] : [allow, deny]));

        var cloudAllow = CloudEntry("frank@contoso.test", inherited: true);
        var cloudDeny = CloudEntry("frank@contoso.test", inherited: true, type: "Deny");
        Assert.Equal(["frank@contoso.test (inherited; an inherited Deny may override it)"], CloudHolders(denyFirst ? [cloudDeny, cloudAllow] : [cloudAllow, cloudDeny]));
    }

    // The whole check: an allow on the mailbox beside an inherited Deny is said as a holder, never as "no one".
    [Fact]
    public async Task AnExceptionAllowedOnTheMailbox_UnderADenyOnItsContainer_IsListedByTheCheck()
    {
        _exchange.OnPremPermissionEntries[Address] = new ArrayList
        {
            OnPremEntry("CONTOSO\\frank", inherited: true, deny: true),
            OnPremEntry("CONTOSO\\frank"),
        };

        var sendAs = Assert.IsType<MigrationSendAsHolders>((await ToCloud()).SendAs);

        Assert.Equal(["CONTOSO\\frank"], sendAs.Holders);
        Assert.True(sendAs.NeedsAttention);
        Assert.StartsWith("Send As on this mailbox is held on-premises by: CONTOSO\\frank. ", sendAs.Notice, StringComparison.Ordinal);
        Assert.DoesNotContain("No one", sendAs.Notice, StringComparison.Ordinal);
    }

    // An entry whose row carries no IsInherited is taken for neither kind. Such a Deny may be written on the mailbox,
    // where it beats every allow, or inherited, where an allow on the mailbox beats it: its trustee is listed with
    // that doubt, never dropped. Such an allow is not known to be written on the mailbox, so it does not clear the
    // doubt an inherited Deny leaves; with no Deny it is a holder like any other.
    private static PSObject OnPremEntryOfUnreportedInheritance(string user, bool deny = false) =>
        Row(("User", user), ("ExtendedRights", new[] { "Send-As" }), ("Deny", deny), ("InheritanceType", "All"));

    private static PSObject CloudEntryOfUnreportedInheritance(string trustee, string type = "Allow") =>
        Row(("Trustee", trustee), ("AccessControlType", type), ("AccessRights", new[] { "SendAs" }));

    [Fact]
    public void AnEntryWhoseInheritanceIsNotReported_DropsNoHolder_AndHidesNoDoubt()
    {
        const string notPlaced = "a Deny whose inheritance was not reported may override it";

        // A Deny of unreported inheritance: beside an allow written on the mailbox, and beside an inherited one.
        Assert.Equal([$"CONTOSO\\frank ({notPlaced})"],
            OnPremHolders([OnPremEntry("CONTOSO\\frank"), OnPremEntryOfUnreportedInheritance("contoso\\FRANK", deny: true)]));
        Assert.Equal([$"CONTOSO\\frank (inherited; {notPlaced})"],
            OnPremHolders([OnPremEntryOfUnreportedInheritance("CONTOSO\\frank", deny: true), OnPremEntry("CONTOSO\\frank", inherited: true)]));
        Assert.Equal([$"frank@contoso.test ({notPlaced})"],
            CloudHolders([CloudEntry("frank@contoso.test"), CloudEntryOfUnreportedInheritance("frank@contoso.test", type: "Deny")]));

        // An allow of unreported inheritance: beside an inherited Deny it is in doubt, and says why; alone, or beside
        // nothing that denies, it is a holder.
        Assert.Equal(["CONTOSO\\frank (inheritance not reported; an inherited Deny may override it)"],
            OnPremHolders([OnPremEntryOfUnreportedInheritance("CONTOSO\\frank"), OnPremEntry("CONTOSO\\frank", inherited: true, deny: true)]));
        Assert.Equal(["CONTOSO\\carol"], OnPremHolders([OnPremEntryOfUnreportedInheritance("CONTOSO\\carol")]));
        Assert.Equal(["carol@contoso.test"], CloudHolders([CloudEntryOfUnreportedInheritance("carol@contoso.test")]));

        // A Deny known to be written on the mailbox still removes its trustee, whatever the allow's row says.
        Assert.Empty(OnPremHolders([OnPremEntryOfUnreportedInheritance("CONTOSO\\frank"), OnPremEntry("CONTOSO\\frank", deny: true)]));
    }

    // Mailbox Permissions' read-back of a grant and this listing read the same rows the same way: one weighing. For one
    // trustee's allow and Deny, each written on the mailbox, inherited or of unreported inheritance - the read-back
    // says the grant is in effect exactly when the listing names the trustee without a doubt, both say the same doubt,
    // and the listing drops the trustee only for a Deny written on the mailbox.
    [Theory]
    [InlineData(false, "none")]
    [InlineData(true, "none")]
    [InlineData(null, "none")]
    [InlineData(false, "written on the mailbox")]
    [InlineData(true, "written on the mailbox")]
    [InlineData(null, "written on the mailbox")]
    [InlineData(false, "inherited")]
    [InlineData(true, "inherited")]
    [InlineData(null, "inherited")]
    [InlineData(false, "not reported")]
    [InlineData(true, "not reported")]
    [InlineData(null, "not reported")]
    public void TheReadBackOfAGrant_AndTheListingOfHolders_ReadTheSameRowsTheSameWay(bool? allowInherited, string deny)
    {
        const string trustee = "CONTOSO\\frank";

        // The Deny by each way it can carry Send As: naming it, denying full control of the account, denying every
        // extended right on it. The read-back and the listing count all three alike.
        PSObject[] denies = deny switch
        {
            "none" => [],
            "not reported" =>
            [
                OnPremEntryOfUnreportedInheritance(trustee, deny: true),
                Row(("User", trustee), ("AccessRights", new[] { "GenericAll" }), ("ExtendedRights", null), ("Deny", true), ("InheritanceType", "All")),
                Row(("User", trustee), ("AccessRights", new[] { "ExtendedRight" }), ("ExtendedRights", null), ("Deny", true), ("InheritanceType", "All")),
            ],
            _ =>
            [
                OnPremEntry(trustee, inherited: deny == "inherited", deny: true),
                AccountEntry(trustee, new[] { "GenericAll" }, inherited: deny == "inherited", deny: true),
                AccountEntry(trustee, new[] { "ExtendedRight" }, inherited: deny == "inherited", deny: true),
            ],
        };

        foreach (var denying in denies.Length == 0 ? [null] : denies.Cast<PSObject?>())
        {
            var rows = new List<PSObject>
            {
                allowInherited is { } inherited ? OnPremEntry(trustee, inherited: inherited) : OnPremEntryOfUnreportedInheritance(trustee),
            };
            if (denying is not null)
                rows.Add(denying);

            var reading = MailboxPermissionService.OnPremReading(rows);
            var listed = MailboxPermissionService.OnPremSendAsHolders(rows).SingleOrDefault();

            Assert.Equal(reading.Grants, listed is { Doubt: null });
            Assert.Equal(reading.Doubt, listed?.Doubt);
            Assert.Equal(deny == "written on the mailbox", listed is null);

            // And the order itself: only an allow written on the mailbox beats an inherited Deny.
            if (deny == "inherited")
                Assert.Equal(allowInherited == false, reading.Grants);
        }
    }

    // The record's word for whether anyone holds Send As by name is "yes" only for a holder listed without a doubt:
    // when every holder by name may be overridden by a Deny, nobody is known to hold it, and the record says so.
    [Fact]
    public async Task TheRecord_SaysNotKnown_WhenEveryHolderByNameIsListedWithADoubt()
    {
        _exchange.OnPremPermissionEntries[Address] = new ArrayList
        {
            OnPremEntry("CONTOSO\\frank", inherited: true),
            OnPremEntry("CONTOSO\\frank", inherited: true, deny: true),
        };

        var sendAs = Assert.IsType<MigrationSendAsHolders>((await ToCloud()).SendAs);

        Assert.Equal(["CONTOSO\\frank (inherited; an inherited Deny may override it)"], sendAs.Holders);
        Assert.Equal(1, sendAs.HoldersInDoubt);
        Assert.Equal("not known", sendAs.HeldByName);
        Assert.Equal("not known", MigrationService.SendAsAuditExtra(sendAs)!["sendAsHeldByName"]);
        // Still a warning, recorded and mailed as one.
        Assert.True(sendAs.NeedsAttention);
        Assert.True(MigrationService.SendAsAuditExtra(sendAs)!.ContainsKey("sendAsWarning"));

        // One holder without a doubt beside it, and it is "yes".
        MailboxPermissionService.SendAsHolder[] mixed =
        [
            new("CONTOSO\\frank", Inherited: true) { Doubt = MailboxPermissionService.InheritedDenyMayOverride },
            new("CONTOSO\\carol", Inherited: false),
        ];
        Assert.Equal("yes", MigrationService.HoldersRead("on-premises", mixed, listThroughTheAccount: true).HeldByName);
    }

    // A Deny that names nobody cannot be matched with an allow that names nobody: they may be two principals, so the
    // allow is still listed. A Deny that does not apply to the account denies nothing on it.
    [Fact]
    public void ADenyThatCannotBeMatched_OrDoesNotApplyToTheAccount_RemovesNoHolder()
    {
        Assert.Equal([MailboxPermissionService.UnnamedSendAsHolder], OnPremHolders([OnPremEntry(""), OnPremEntry("", deny: true)]));
        Assert.Equal(["CONTOSO\\carol"], OnPremHolders([OnPremEntry("CONTOSO\\carol"), OnPremEntry("CONTOSO\\carol", deny: true, applies: "Descendents")]));
    }

    // ---- Send As without an entry that names it: a right over the whole account -------------------

    // An entry that names no extended right: what it grants is in its AccessRights alone.
    private static PSObject AccountEntry(string user, object rights, bool inherited = false, bool deny = false, string applies = "All") =>
        Row(("User", user), ("AccessRights", rights), ("ExtendedRights", null), ("IsInherited", inherited), ("Deny", deny), ("InheritanceType", applies));

    [Fact]
    public async Task FullControlOfTheAccount_CarriesSendAs_AndItsHoldersAreListedApart()
    {
        _exchange.OnPremPermissionEntries[Address] = new ArrayList
        {
            AccountEntry(Self, new[] { "GenericAll" }),
            OnPremEntry("CONTOSO\\carol"),
            AccountEntry("CONTOSO\\ops", new[] { "GenericAll" }),
            AccountEntry("CONTOSO\\Domain Admins", new[] { "GenericAll" }, inherited: true),
            AccountEntry("CONTOSO\\auditors", new[] { "ReadProperty, ExtendedRight" }),
            AccountEntry("CONTOSO\\readers", new[] { "ReadProperty, WriteProperty" }),
            OnPremEntry("CONTOSO\\resetters", right: "User-Force-Change-Password"),
            AccountEntry("CONTOSO\\below", new[] { "GenericAll" }, applies: "Descendents"),
        };

        var result = await ToCloud();

        Assert.Equal(MigrationStatus.Eligible, result.Status);
        var sendAs = Assert.IsType<MigrationSendAsHolders>(result.SendAs);
        Assert.Equal(["CONTOSO\\carol"], sendAs.Holders);
        Assert.Equal(["CONTOSO\\ops", "CONTOSO\\Domain Admins (inherited)", "CONTOSO\\auditors (all extended rights)"], sendAs.ThroughTheAccount);
        Assert.Equal("Send As on this mailbox is held on-premises by: CONTOSO\\carol. "
            + "Send As also comes with full control of its account, held by: CONTOSO\\ops; CONTOSO\\Domain Admins (inherited); CONTOSO\\auditors (all extended rights). "
            + "A name listed may be a group, whose members hold Send As through it. Send As does not move with the mailbox: grant it again after the move with Mailbox Permissions.", sendAs.Notice);
    }

    // Nobody is granted Send As by name, yet someone can send: it is said as that, never as "no one holds Send As",
    // and without the word Warning - the holders of full control are the account's administrators more often than not.
    [Fact]
    public async Task HoldersThroughTheAccountAlone_AreSaid_NeverAsNoOne()
    {
        _exchange.OnPremPermissionEntries[Address] = new ArrayList { AccountEntry("CONTOSO\\ops", new[] { "GenericAll" }) };

        var result = await ToCloud();

        var sendAs = Assert.IsType<MigrationSendAsHolders>(result.SendAs);
        Assert.Empty(sendAs.Holders!);
        Assert.False(sendAs.NeedsAttention);
        Assert.True(sendAs.HasSomethingToSay);
        Assert.Equal("No one is granted Send As by name on this mailbox on-premises. "
            + "Send As also comes with full control of its account, held by: CONTOSO\\ops. "
            + "A name listed may be a group, whose members hold Send As through it. It does not move with the mailbox: after the move, grant Send As with Mailbox Permissions to anyone listed who sends as this mailbox.", sendAs.Notice);
        Assert.DoesNotContain("No one holds Send As", sendAs.Notice, StringComparison.Ordinal);
    }

    [Flags]
    public enum RemoteRights { ReadProperty = 0x10, WriteProperty = 0x20, ExtendedRight = 0x100, GenericAll = 0xF01FF }

    // The access is read by its name, as a remoted flags value carries it, or by its number.
    [Fact]
    public void TheAccessAnEntryGrants_IsReadByNameOrByNumber()
    {
        var remoted = Remoted(Row(("User", new RemotePrincipal("CONTOSO\\ops")), ("AccessRights", new[] { RemoteRights.GenericAll }), ("ExtendedRights", null),
            ("IsInherited", false), ("Deny", false), ("InheritanceType", RemoteInheritance.All)));
        var holders = MailboxPermissionService.OnPremSendAsHolders(
            [remoted, AccountEntry("CONTOSO\\byNumber", 983551), AccountEntry("CONTOSO\\extended", 256), AccountEntry("CONTOSO\\reader", 0x30)], SelfElsewhere);

        Assert.Equal(
            [("CONTOSO\\ops", MailboxPermissionService.SendAsRoute.FullControl), ("CONTOSO\\byNumber", MailboxPermissionService.SendAsRoute.FullControl),
                ("CONTOSO\\extended", MailboxPermissionService.SendAsRoute.AllExtendedRights)],
            holders.Select(holder => (holder.Name, holder.Route)));
    }

    // A trustee who holds it both ways is listed both ways, each listing marked by its own entries: an inherited Send As
    // entry stays "inherited" whatever the trustee holds through the account, and the reverse.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATrusteeWhoHoldsItBothWays_IsListedBothWays_EachMarkedByItsOwnEntries(bool byNameIsTheInheritedOne)
    {
        var holders = MailboxPermissionService.OnPremSendAsHolders(
            [OnPremEntry("CONTOSO\\carol", inherited: byNameIsTheInheritedOne), AccountEntry("CONTOSO\\carol", new[] { "GenericAll" }, inherited: !byNameIsTheInheritedOne)],
            SelfElsewhere);

        Assert.Equal(
            [
                new MailboxPermissionService.SendAsHolder("CONTOSO\\carol", Inherited: byNameIsTheInheritedOne, MailboxPermissionService.SendAsRoute.ByName),
                new MailboxPermissionService.SendAsHolder("CONTOSO\\carol", Inherited: !byNameIsTheInheritedOne, MailboxPermissionService.SendAsRoute.FullControl),
            ],
            holders);
        Assert.Equal(byNameIsTheInheritedOne ? ["CONTOSO\\carol (inherited)", "CONTOSO\\carol"] : new[] { "CONTOSO\\carol", "CONTOSO\\carol (inherited)" },
            holders.Select(holder => holder.Shown));
    }

    // The check lists them so: the inherited Send As entry in the first sentence, marked, and the full control written
    // on the mailbox in the second, unmarked.
    [Fact]
    public async Task AnInheritedSendAsEntry_StaysMarkedInherited_WhateverItsTrusteeHoldsThroughTheAccount()
    {
        _exchange.OnPremPermissionEntries[Address] = new ArrayList
        {
            AccountEntry("CONTOSO\\carol", new[] { "GenericAll" }),
            OnPremEntry("CONTOSO\\carol", inherited: true),
        };

        var sendAs = Assert.IsType<MigrationSendAsHolders>((await ToCloud()).SendAs);

        Assert.Equal(["CONTOSO\\carol (inherited)"], sendAs.Holders);
        Assert.Equal(["CONTOSO\\carol"], sendAs.ThroughTheAccount);
    }

    // Within one way, an entry written on the mailbox outranks an inherited one and full control outranks every extended
    // right, in whichever order they are reported.
    [Fact]
    public void WithinOneWay_TheEntryOnTheMailbox_AndTheWiderRight_AreTheOnesListed()
    {
        Assert.Equal(["CONTOSO\\ops"], OnPremHolders(
            [AccountEntry("CONTOSO\\ops", new[] { "ExtendedRight" }, inherited: true), AccountEntry("CONTOSO\\ops", new[] { "GenericAll" })], SelfElsewhere));
        Assert.Equal(["CONTOSO\\ops (all extended rights)"], OnPremHolders(
            [AccountEntry("CONTOSO\\ops", new[] { "GenericAll" }, inherited: true), AccountEntry("CONTOSO\\ops", new[] { "ExtendedRight" })], SelfElsewhere));
        Assert.Equal(["CONTOSO\\ops (inherited)"], OnPremHolders(
            [AccountEntry("CONTOSO\\ops", new[] { "ExtendedRight" }, inherited: true), AccountEntry("CONTOSO\\ops", new[] { "GenericAll" }, inherited: true)], SelfElsewhere));
    }

    // A Deny written on the mailbox, of either kind - of Send As, or of the whole account - removes its trustee from
    // both ways. An inherited Deny is a doubt only for a trustee with no allow written on the mailbox by either way.
    [Fact]
    public void ADenyOfEitherKind_CountsAgainstBothWays()
    {
        Assert.Empty(OnPremHolders([OnPremEntry("CONTOSO\\frank"), AccountEntry("CONTOSO\\frank", new[] { "GenericAll" }, deny: true)], SelfElsewhere));
        Assert.Empty(OnPremHolders([AccountEntry("CONTOSO\\frank", new[] { "GenericAll" }), OnPremEntry("CONTOSO\\frank", deny: true)], SelfElsewhere));

        // Full control written on the mailbox beats the inherited Deny, so the inherited Send As entry carries no doubt.
        Assert.Equal(["CONTOSO\\frank (inherited)", "CONTOSO\\frank"], OnPremHolders(
            [OnPremEntry("CONTOSO\\frank", inherited: true), AccountEntry("CONTOSO\\frank", new[] { "GenericAll" }), OnPremEntry("CONTOSO\\frank", inherited: true, deny: true)],
            SelfElsewhere));
        // Every allow inherited: the doubt is on each listing.
        Assert.Equal(["CONTOSO\\frank (inherited; an inherited Deny may override it)", "CONTOSO\\frank (inherited; an inherited Deny may override it)"], OnPremHolders(
            [OnPremEntry("CONTOSO\\frank", inherited: true), AccountEntry("CONTOSO\\frank", new[] { "GenericAll" }, inherited: true), AccountEntry("CONTOSO\\frank", new[] { "GenericAll" }, inherited: true, deny: true)],
            SelfElsewhere));
    }

    // The name a server whose Windows is not English gives the mailbox's own entry, as a stand-in: no name is written
    // in the reading, so this one is as good as any.
    private const string SelfElsewhere = "NT-AUTORITAET\\SELBST";

    // The mailbox's own entry is the one trustee that is not a holder. It is told by the SID Windows reserves for it,
    // whatever name the server gives it.
    [Fact]
    public void TheMailboxsOwnEntry_IsToldByItsSid_WhateverItIsNamed()
    {
        var cloud = Row(("Trustee", SelfElsewhere), ("TrusteeSidString", "S-1-5-10"), ("AccessControlType", "Allow"), ("IsInherited", false));
        var onPrem = Remoted(Row(("User", new RemotePrincipal(SelfElsewhere, "S-1-5-10")), ("ExtendedRights", new[] { new RemoteRight("Send-As") }),
            ("IsInherited", false), ("Deny", false), ("InheritanceType", RemoteInheritance.All)));
        var unresolved = OnPremEntry("S-1-5-10");

        Assert.Empty(CloudHolders([cloud], selfName: null));
        Assert.Empty(OnPremHolders([onPrem, unresolved], selfName: null));
    }

    // Where a row gives a name and no SID, the name is compared with the one the SID goes by, obtained at run time -
    // never with a name written in the code. A name that cannot be told is listed, not dropped.
    [Fact]
    public void WhereOnlyANameArrives_ItIsComparedWithTheNameTheSelfSidGoesBy_AndAnUnknownNameIsListed()
    {
        PSObject[] rows = [OnPremEntry(SelfElsewhere), OnPremEntry("NT AUTHORITY\\SELF"), OnPremEntry("CONTOSO\\carol")];

        Assert.Equal(["NT AUTHORITY\\SELF", "CONTOSO\\carol"], OnPremHolders(rows, SelfElsewhere));
        Assert.Equal([SelfElsewhere, "CONTOSO\\carol"], OnPremHolders(rows, "nt authority\\self"));
        Assert.Equal([SelfElsewhere, "NT AUTHORITY\\SELF", "CONTOSO\\carol"], OnPremHolders(rows, selfName: null));
    }

    // The name is this host's own translation of the SID: it yields one, and an entry carrying it is the mailbox's own.
    [Fact]
    public void ThisHostNamesTheSelfSid_AndAnEntryOfThatNameIsTheMailboxsOwn()
    {
        var self = Assert.IsType<string>(MailboxPermissionService.SelfAccountName);
        Assert.False(string.IsNullOrWhiteSpace(self));
        Assert.Equal("S-1-5-10", MailboxPermissionService.SelfSid);

        Assert.Equal(["CONTOSO\\carol"], OnPremHolders([OnPremEntry(self), OnPremEntry("CONTOSO\\carol")]));
    }

    // A grant to one of Windows' own groups is a grant: its members can send as the mailbox, and lose it at the move.
    [Theory]
    [InlineData("BUILTIN\\Administrators")]
    [InlineData("NT AUTHORITY\\Authenticated Users")]
    [InlineData("Everyone")]
    [InlineData("S-1-5-32-544")]
    [InlineData("S-1-5-11")]
    public void AGrantToOneOfWindowsOwnGroups_IsAHolder(string trustee)
    {
        Assert.Equal([trustee], OnPremHolders([OnPremEntry(trustee)], SelfElsewhere));
        Assert.Equal([trustee], CloudHolders([CloudEntry(trustee)], SelfElsewhere));
    }

    [Fact]
    public void AnEntryThatNamesNoHolder_IsStillListed()
    {
        var holders = CloudHolders(
            [CloudEntry(""), CloudEntry("carol@contoso.test")]);

        Assert.Equal([MailboxPermissionService.UnnamedSendAsHolder, "carol@contoso.test"], holders);
    }

    // ---- rows as remoting delivers them -----------------------------------------------------------

    // What a remoted row's values are made from: an object with a text of its own, and the two enums by their numbers.
    public sealed class RemotePrincipal(string name, string? securityIdentifier = null)
    {
        public string? SecurityIdentifier { get; } = securityIdentifier;

        public override string ToString() => name;
    }

    public sealed class RemoteRight(string name)
    {
        public override string ToString() => name;
    }

    public enum RemoteInheritance { None, All, Descendents, SelfAndChildren, Children }

    public enum RemoteAccess { Allow, Deny }

    // A row serialized and deserialized, as a remoting boundary does to it: an object arrives as a property bag whose
    // own text is the original's, and an enum as its number whose own text is its name.
    private static PSObject Remoted(PSObject row) => (PSObject)PSSerializer.Deserialize(PSSerializer.Serialize(row, 3));

    private static PSObject RemotedOnPremEntry(string user, RemoteInheritance applies = RemoteInheritance.All, bool deny = false) =>
        Remoted(Row(("User", new RemotePrincipal(user)), ("ExtendedRights", new[] { new RemoteRight("Send-As") }),
            ("IsInherited", false), ("Deny", deny), ("InheritanceType", applies)));

    [Fact]
    public void ARemotedRow_IsReadByItsValuesOwnText_NotByTheirBaseObjects()
    {
        var carol = RemotedOnPremEntry("CONTOSO\\carol");
        var childOnly = RemotedOnPremEntry("CONTOSO\\henry", RemoteInheritance.Descendents);
        var childrenOnly = RemotedOnPremEntry("CONTOSO\\ivy", RemoteInheritance.Children);

        // The shapes are remoting's: the trustee is no longer its type, and the enum is a number.
        var user = Assert.IsType<PSObject>(carol.Properties["User"].Value);
        Assert.IsNotType<RemotePrincipal>(user.BaseObject);
        Assert.NotEqual("CONTOSO\\carol", user.BaseObject.ToString());
        Assert.IsType<int>(Assert.IsType<PSObject>(childOnly.Properties["InheritanceType"].Value).BaseObject);

        Assert.Equal(["CONTOSO\\carol"], OnPremHolders([carol, childOnly, childrenOnly]));
        // The module's own reading is the same reading: an entry for the objects below the account grants nothing on it.
        Assert.True(MailboxPermissionService.OnPremReading([carol]).Allows);
        Assert.False(MailboxPermissionService.OnPremReading([childOnly]).Allows);
        Assert.False(MailboxPermissionService.OnPremReading([childrenOnly]).Allows);
    }

    // Where only the number of an enum arrives, the number is read: 2 and 4 are the two child-only inheritance values,
    // and 1 is Deny.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void AnInheritanceTypeThatArrivesAsItsNumber_IsReadByItsNumber(int inheritance, bool appliesToTheAccount)
    {
        var row = Row(("User", "CONTOSO\\carol"), ("ExtendedRights", new[] { "Send-As" }), ("IsInherited", false), ("Deny", false), ("InheritanceType", inheritance));

        Assert.Equal(appliesToTheAccount, MailboxPermissionService.OnPremReading([row]).Allows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnExchangeOnlineDeny_IsReadWhetherItArrivesAsItsNameOrItsNumber(bool asNumber)
    {
        var remoted = Remoted(Row(("Trustee", "carol@contoso.test"), ("AccessControlType", RemoteAccess.Deny), ("IsInherited", false)));
        var row = asNumber ? Row(("Trustee", "carol@contoso.test"), ("AccessControlType", 1), ("IsInherited", false)) : remoted;

        Assert.Empty(CloudHolders([row]));
    }

    // ---- the page: shown, recorded, mailed -------------------------------------------------------

    [Fact]
    public async Task TheSingleCheck_ShowsTheWarning_RecordsIt_AndMailsIt_AndTheMailboxStaysEligible()
    {
        _exchange.Mailboxes[Address] = CloudMailbox(Address);
        _exchange.SendAsEntries[Address] = new ArrayList { CloudEntry("carol@contoso.test") };
        var email = _exchange.Email();
        var page = Page(email);
        Field("singleEmail").SetValue(page, Address);
        Field("singleTicketNumber").SetValue(page, Ticket);
        Field("singleMigrationDirection").SetValue(page, MigrationDirection.ToOnPrem);

        await Call(page, "CheckSingleEligibility");

        const string notice = "Send As on this mailbox is held in Exchange Online by: carol@contoso.test. "
            + "A name listed may be a group, whose members hold Send As through it. Send As does not move with the mailbox: grant it again after the move with Mailbox Permissions.";
        var text = page.RenderText();
        Assert.Contains($"{Address} IS eligible to migrate to On-Premises", text, StringComparison.Ordinal);
        Assert.Contains("Warning: ", text, StringComparison.Ordinal);
        Assert.Contains(notice, text, StringComparison.Ordinal);

        var mail = Assert.Single(email.Mails);
        Assert.True(mail.Success);
        Assert.Equal([$"Mailbox={Address}", "Eligibility=Eligible", $"Send As={notice}"], mail.Rows);
        Assert.Null(mail.Error);

        var row = Assert.Single(_exchange.AuditEvents(), e => e.GetProperty("action").GetString() == "CheckMigrationEligibility");
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal(notice, row.GetProperty("sendAsWarning").GetString());
        Assert.Equal("yes", row.GetProperty("sendAsHeldByName").GetString());
        Assert.False(row.TryGetProperty("sendAsThroughTheAccount", out _));
    }

    [Fact]
    public async Task TheSingleCheck_WhoseSendAsReadFailed_SaysSo_AndTheMailboxStaysEligible()
    {
        _exchange.Mailboxes[Address] = CloudMailbox(Address);
        _exchange.Failures["Get-RecipientPermission"] = Refusal;
        var page = Page(_exchange.Email());
        Field("singleEmail").SetValue(page, Address);
        Field("singleTicketNumber").SetValue(page, Ticket);
        Field("singleMigrationDirection").SetValue(page, MigrationDirection.ToOnPrem);

        await Call(page, "CheckSingleEligibility");

        var text = page.RenderText();
        Assert.Contains($"{Address} IS eligible to migrate to On-Premises", text, StringComparison.Ordinal);
        Assert.Contains($"Who holds Send As on this mailbox in Exchange Online could not be read: Get-RecipientPermission failed: {Refusal}.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("No one holds Send As", text, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be determined", text, StringComparison.OrdinalIgnoreCase);
    }

    // Holders through the account alone: shown, recorded and mailed, without the word Warning - and under a field and a
    // row of their own, so that the record's sendAsWarning and the mail's "Send As" row still mean a holder by name, or a
    // read that could not say.
    [Fact]
    public async Task TheSingleCheck_WithHoldersThroughTheAccountAlone_ShowsRecordsAndMailsThem_ApartFromTheWarning()
    {
        _exchange.OnPremMailboxes[Address] = Row(("Identity", Address));
        _exchange.OnPremPermissionEntries[Address] = new ArrayList { AccountEntry("CONTOSO\\ops", new[] { "GenericAll" }) };
        var email = _exchange.Email();
        var page = Page(email);
        Field("singleEmail").SetValue(page, Address);
        Field("singleTicketNumber").SetValue(page, Ticket);
        Field("singleMigrationDirection").SetValue(page, MigrationDirection.ToCloud);

        await Call(page, "CheckSingleEligibility");

        const string notice = "No one is granted Send As by name on this mailbox on-premises. "
            + "Send As also comes with full control of its account, held by: CONTOSO\\ops. "
            + "A name listed may be a group, whose members hold Send As through it. It does not move with the mailbox: after the move, grant Send As with Mailbox Permissions to anyone listed who sends as this mailbox.";
        var text = page.RenderText();
        Assert.Contains(notice, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Warning: ", text, StringComparison.Ordinal);
        Assert.Equal([$"Mailbox={Address}", "Eligibility=Eligible", $"Send As through the account={notice}"], Assert.Single(email.Mails).Rows);
        var row = Assert.Single(_exchange.AuditEvents(), e => e.GetProperty("action").GetString() == "CheckMigrationEligibility");
        Assert.False(row.TryGetProperty("sendAsWarning", out _));
        Assert.Equal("no", row.GetProperty("sendAsHeldByName").GetString());
        Assert.Equal(notice, row.GetProperty("sendAsThroughTheAccount").GetString());
    }

    // The record's word for whether anyone holds it by name, and where each kind of answer is recorded and mailed.
    [Fact]
    public void TheRecordAndTheMail_SayWhetherAHolderByNameExists()
    {
        static (string HeldByName, bool Warning, bool ThroughTheAccount, string? MailRow) Of(MigrationSendAsHolders sendAs)
        {
            var extra = MigrationService.SendAsAuditExtra(sendAs)!;
            return ((string)extra["sendAsHeldByName"]!, extra.ContainsKey("sendAsWarning"), extra.ContainsKey("sendAsThroughTheAccount"), MigrationService.SendAsMailRow(sendAs)?.Key);
        }

        Assert.Equal(("yes", true, false, "Send As"), Of(MigrationSendAsHolders.Read("on-premises", ["CONTOSO\\carol"], ["CONTOSO\\ops"])));
        Assert.Equal(("no", false, true, "Send As through the account"), Of(MigrationSendAsHolders.Read("on-premises", [], ["CONTOSO\\ops"])));
        Assert.Equal(("no", false, false, null), Of(MigrationSendAsHolders.Read("in Exchange Online", [])));
        Assert.Equal(("not known", true, false, "Send As"), Of(MigrationSendAsHolders.NotRead("on-premises", "the read failed")));
        Assert.Equal(("not known", true, false, "Send As"), Of(MigrationSendAsHolders.Read("on-premises", [], ["CONTOSO\\ops"]) with { Incomplete = "a warning" }));
        Assert.Null(MigrationService.SendAsAuditExtra(null));
        Assert.Null(MigrationService.SendAsMailRow(null));
    }

    // The page note says what the check lists - accounts and groups granted Send As, a group's members not expanded, and
    // apart from them, when they are listed, the holders of the two rights that list is made of: full control of the
    // account, and every extended right on it - never "everyone who can send". It keeps to the note's limits whichever
    // way the switch stands: three sentences, under 350 characters.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePageNote_SaysWhatIsListed_WithinTheNotesLimits(bool listsHoldersThroughTheAccount)
    {
        var note = MigrationService.SendAsPageNote(listsHoldersThroughTheAccount);

        Assert.Contains("names each account or group granted Send As where it lives today, by its own or an inherited entry", note, StringComparison.Ordinal);
        Assert.Contains("a group's members are not listed", note, StringComparison.Ordinal);
        Assert.Equal(listsHoldersThroughTheAccount, note.Contains("apart from them who holds full control or all extended rights of its account", StringComparison.Ordinal));
        Assert.Equal(listsHoldersThroughTheAccount, note.Contains("full control", StringComparison.Ordinal));
        Assert.DoesNotContain("everyone", note, StringComparison.OrdinalIgnoreCase);
        Assert.True(note.Length < 350, $"the note is {note.Length} characters");
        Assert.Equal(3, note.Split(". ", StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void ThePage_ShowsTheNote_ForTheSwitchAsItStands()
    {
        var page = Page(_exchange.Email());

        Assert.Contains(MigrationService.SendAsPageNote(MigrationService.ListsHoldersThroughTheAccount), page.RenderText(), StringComparison.Ordinal);
    }

    // Listing the holders through the account is one switch. On, as it is left: they are listed apart. Off: they are not
    // listed, the answer is of holders by name only and says so - never "no one holds Send As", which nobody looked for.
    [Fact]
    public void ListingTheHoldersThroughTheAccount_IsOneSwitch()
    {
        Assert.True(MigrationService.ListsHoldersThroughTheAccount);
        MailboxPermissionService.SendAsHolder[] holders =
        [
            new("CONTOSO\\carol", Inherited: true),
            new("CONTOSO\\ops", Inherited: false, MailboxPermissionService.SendAsRoute.FullControl),
        ];

        var listed = MigrationService.HoldersRead("on-premises", holders, listThroughTheAccount: true);
        Assert.Equal(["CONTOSO\\carol (inherited)"], listed.Holders);
        Assert.Equal(["CONTOSO\\ops"], listed.ThroughTheAccount);

        var byNameOnly = MigrationService.HoldersRead("on-premises", holders, listThroughTheAccount: false);
        Assert.Equal(["CONTOSO\\carol (inherited)"], byNameOnly.Holders);
        Assert.Empty(byNameOnly.ThroughTheAccount);
        Assert.DoesNotContain("full control", byNameOnly.Notice, StringComparison.Ordinal);
        // A list with holders says it is of holders by name only, as a list with none does.
        Assert.Equal("Send As on this mailbox is granted by name on-premises to: CONTOSO\\carol (inherited). Only holders granted it by name are listed. "
            + "A name listed may be a group, whose members hold Send As through it. Send As does not move with the mailbox: grant it again after the move with Mailbox Permissions.",
            byNameOnly.Notice);
        Assert.DoesNotContain("is held", byNameOnly.Notice, StringComparison.Ordinal);

        var none = MigrationService.HoldersRead("on-premises", [holders[1]], listThroughTheAccount: false);
        Assert.Equal("No one is granted Send As by name on this mailbox on-premises.", none.Notice);
        Assert.False(none.HasSomethingToSay);
        Assert.Equal("no", none.HeldByName);

        // And of a list read in part with none: what was not read is a holder by name, the only kind looked for.
        var inPart = none with { Incomplete = "a warning" };
        Assert.StartsWith("No holder granted Send As by name on this mailbox on-premises was read, but the list may not be complete: a warning.", inPart.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBulkCheck_ShowsEachRowsWarning_AndCountsTheRowEligible()
    {
        _exchange.Mailboxes[Address] = CloudMailbox(Address);
        _exchange.SendAsEntries[Address] = new ArrayList { CloudEntry("carol@contoso.test") };
        var page = Page(_exchange.Email());
        Field("csvFile").SetValue(page, Csv("wave-a.csv", Address));
        Field("bulkTicketNumber").SetValue(page, Ticket);
        Field("migrationDirection").SetValue(page, MigrationDirection.ToOnPrem);
        Field("tabIndex").SetValue(page, 1);

        await Call(page, "CheckBulkEligibility");

        var checkedRows = Assert.IsType<MigrationBatchResult>(Field("bulkResult").GetValue(page));
        Assert.Equal((1, 1, 0), (checkedRows.EligibleUsers, checkedRows.TotalUsers, checkedRows.UndeterminedUsers));
        Assert.Contains("Send As on this mailbox is held in Exchange Online by: carol@contoso.test.", page.RenderText(), StringComparison.Ordinal);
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
