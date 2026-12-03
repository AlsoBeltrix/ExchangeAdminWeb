using System.Net;
using System.Reflection;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static ExchangeAdminWeb.Tests.RecheckBeforeWriteHarness;
using Page = ExchangeAdminWeb.Components.Pages.M365GroupManagement;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Each M365 Group Management write - a group's create, update and delete, and a member's or owner's add and removal -
/// asks the operator's permission again as the last thing the service awaits before the request, with its Graph client
/// and token in hand and, for a membership change, after the member has been looked up and put through the
/// protected-principal check: an operator whose permission goes after the page's own ask sends nothing to Graph and is
/// refused as an operator without it is; one whose permission cannot be read at that moment is refused in the shared
/// piece's words; and a protected member's servicer grant is decided again there, from the servicer entry as it stands.
/// </summary>
/// <remarks>
/// The compiled page's handlers, driven by reflection over the real <see cref="M365GroupManagementService"/>, the real
/// Graph client factory with a stand-in vault, a scripted protection check and a stand-in Graph. What the administrator
/// is shown is read from the page's rendered markup.
/// </remarks>
public sealed class M365GroupManagementRecheckBeforeWriteTests : IDisposable
{
    private const string Policy = "M365GroupManagement";
    private const string GroupId = "5f0a1b2c-3d4e-5f60-7182-93a4b5c6d7e8";
    private const string MemberId = "0d1e2f30-4152-6374-8596-a7b8c9d0e1f2";
    private const string MemberUpn = "jo.doe@contoso.test";
    private const string ProtectedMemberRefusal = "This member is a protected principal. Operation not permitted.";

    private static readonly M365Group Group = new() { Id = GroupId, DisplayName = "Finance Team", Mail = "finance.team@contoso.test" };

    private static readonly M365GroupMember Member = new()
    {
        Id = MemberId,
        DisplayName = "Jo Doe",
        Mail = MemberUpn,
        UserPrincipalName = MemberUpn,
    };

    private readonly RecheckBeforeWriteHarness _h = new();

    public M365GroupManagementRecheckBeforeWriteTests()
    {
        _h.Graph["POST /groups"] = (HttpStatusCode.Created, $$"""{"id":"{{GroupId}}"}""");
        _h.Graph[$"PATCH /groups/{GroupId}"] = (HttpStatusCode.NoContent, "");
        _h.Graph[$"DELETE /groups/{GroupId}"] = (HttpStatusCode.NoContent, "");
        _h.Graph[$"GET /users/{MemberUpn}?$select=id"] = (HttpStatusCode.OK, $$"""{"id":"{{MemberId}}"}""");
        _h.Graph[$"GET /users/{MemberId}?$select=id"] = (HttpStatusCode.OK, $$"""{"id":"{{MemberId}}"}""");
        foreach (var relationship in new[] { "members", "owners" })
        {
            _h.Graph[$"POST /groups/{GroupId}/{relationship}/$ref"] = (HttpStatusCode.NoContent, "");
            _h.Graph[$"DELETE /groups/{GroupId}/{relationship}/{MemberId}/$ref"] = (HttpStatusCode.NoContent, "");
            _h.Graph[$"GET /groups/{GroupId}/{relationship}?$select=id,displayName,mail,userPrincipalName&$top=999"] =
                (HttpStatusCode.OK, """{"value":[]}""");
        }
    }

    public void Dispose() => _h.Dispose();

    public static TheoryData<string> Writes() =>
        new() { "Create", "Update", "Delete", "AddMember", "AddOwner", "RemoveMember", "RemoveOwner" };

    public static TheoryData<string> MembershipWrites() => new() { "AddMember", "AddOwner", "RemoveMember", "RemoveOwner" };

    public static TheoryData<string, bool> WritesAndWithdrawals()
    {
        var data = new TheoryData<string, bool>();
        foreach (var write in Writes())
        {
            data.Add(write, false);
            data.Add(write, true);
        }

        return data;
    }

    // The permission goes after the page's own ask - while the service got its token, or while the member was put through
    // the protection check - and before the request: nothing is sent, and the refusal is the one an operator without the
    // permission gets, marked as found at the re-check, on the rendered page, with no mail.
    [Theory]
    [MemberData(nameof(WritesAndWithdrawals))]
    public async Task PermissionWithdrawnAfterTheEarlierChecks_SendsNothing_AndRecordsTheRefusal(string write, bool byRevokingTheCircuit)
    {
        var page = PageFor();
        BeforeTheSend(write, () => _h.Withdraw(byRevokingTheCircuit));

        await Run(page, write);

        Assert.DoesNotContain(RequestOf(write), _h.Graph.Requests);
        Assert.Equal(2, _h.Asked.Count(asked => asked == Policy));

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"M365GroupManagement_{write}", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(Ticket, Text(row, "ticket"));
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);

        Assert.Contains("Authorization denied.", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The page opened under another account and the click refused at its first ask: the refusal row names the account the
    // ask read, not the page-load account.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ARefusalAtTheFirstAsk_IsRecordedUnderTheAccountTheAskRead(string write)
    {
        var page = PageFor();
        SetField(page, "currentUser", "CONTOSO\\opened-the-page");
        _h.Permitted = false;

        await Run(page, write);

        Assert.DoesNotContain(RequestOf(write), _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal("operator", Text(row, "user"));
    }

    // The circuit's own revocation mark is set before the request, and the operator the circuit holds still passes the
    // policy: only a page and a service that read the circuit's mark refuse. Nothing is sent.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task TheCircuitMarkedRevokedAfterTheEarlierChecks_SendsNothing_WhileTheOperatorStillPasses(string write)
    {
        var page = PageFor();
        BeforeTheSend(write, _h.MarkTheCircuitRevoked);

        await Run(page, write);

        Assert.DoesNotContain(RequestOf(write), _h.Graph.Requests);
        Assert.True(_h.Permitted);

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"M365GroupManagement_{write}", Text(row, "action"));
        Assert.Equal("Authorization denied", Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: true);
        Assert.Contains("Authorization denied.", RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // ---- every row and mail of a write names the account its first ask read, with that account's address ------------

    // The page opened under one account and the write clicked under another, who is allowed: the row and the mail name the
    // account that clicked.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AnAllowedWrite_ClickedUnderAnotherAccount_IsRecordedAndMailedUnderTheAccountThatClicked(string write)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page);

        await Run(page, write);

        Assert.Contains(RequestOf(write), _h.Graph.Requests);
        Assert.Equal(1, _h.AdminNotifications());
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.CircuitAddress);
    }

    // With no circuit address, each account with an address of its own: the row, allowed or refused, carries the address
    // of the account that clicked; with no account read, Unknown, never the page-opener's.
    [Theory]
    [InlineData("Create", true, false)]
    [InlineData("AddMember", true, false)]
    [InlineData("Delete", false, false)]
    [InlineData("RemoveOwner", false, true)]
    public async Task AWriteWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(string write, bool allowed, bool readNoAccount)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        if (readNoAccount)
            _h.SignInWithoutAnAccountSid();
        _h.Permitted = allowed;

        await Run(page, write);

        Assert.Equal(allowed, _h.Graph.Requests.Contains(RequestOf(write)));
        ClickActorCases.AssertEveryRecordNames(_h, readNoAccount ? null : ClickActorCases.Clicker,
            readNoAccount ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    private const string SearchTerm = "Fin";

    private void AnswerTheSearch() =>
        _h.Graph[$"GET /groups?$filter=groupTypes/any(g:g eq 'Unified') and startsWith(displayName,'{SearchTerm}')&$select=id,displayName,mail,description,visibility,createdDateTime&$top=50"] =
            (HttpStatusCode.OK, """{"value":[]}""");

    // A successful save or delete runs the administrator's last search again. That search is the click's row too: it
    // names the account that clicked, with that account's address, beside the write's own row and mail.
    [Theory]
    [InlineData("Create")]
    [InlineData("Update")]
    [InlineData("Delete")]
    public async Task TheSearchAWriteRunsAgain_IsRecordedUnderTheAccountThatClicked(string write)
    {
        AnswerTheSearch();
        var page = PageFor();
        SetField(page, "hasSearched", true);
        SetField(page, "searchTerm", SearchTerm);
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);

        await Run(page, write);

        Assert.Contains(RequestOf(write), _h.Graph.Requests);
        var search = Assert.Single(_h.AuditRows(), row => Text(row, "action") == "M365GroupManagement_Search");
        Assert.Equal("Success", Text(search, "result"));
        Assert.Equal(2, _h.AuditRows().Count);
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A search the administrator asks for is no click's write: its row keeps the account and address the page knows.
    [Fact]
    public async Task ASearchTheAdministratorAsksFor_IsRecordedUnderThePagesOwnAccountAndAddress()
    {
        AnswerTheSearch();
        var page = PageFor();
        SetField(page, "searchTerm", SearchTerm);
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);

        await Call(page, "SearchGroups");

        var search = Assert.Single(_h.AuditRows());
        Assert.Equal("M365GroupManagement_Search", Text(search, "action"));
        Assert.Equal(ClickActorCases.RowUser(ClickActorCases.Opener), Text(search, "user"));
        Assert.Equal(ClickActorCases.OpenerAddress, Text(search, "ip"));
    }

    // The service's ask refuses after the circuit came to hold yet another account: the refusal is recorded under the
    // account that clicked, with its address.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ARefusalAtALaterAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(string write)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page, noCircuitAddress: true);
        BeforeTheSend(write, () => _h.SignInAs(ClickActorCases.Other, ClickActorCases.OtherSid));

        await Run(page, write);

        Assert.DoesNotContain(RequestOf(write), _h.Graph.Requests);
        AssertRefusalRow(Assert.Single(_h.AuditRows()), "AccountChanged", foundAtRecheck: true);
        ClickActorCases.AssertEveryRecordNames(_h, ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the write is sent as it would have been, nothing escapes the
    // handler, and its row and mail name no account rather than the page-opener.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AnAccountWhoseNameThrows_WritesAsItWouldHave_AndNamesNoAccount(string write)
    {
        var page = PageFor();
        ClickActorCases.OpenedByAnotherAccount(_h, page);
        _h.SignInWithANameThatThrows(ClickActorCases.ClickerSid);

        await Run(page, write);

        Assert.Contains(RequestOf(write), _h.Graph.Requests);
        ClickActorCases.AssertEveryRecordNames(_h, null, ClickActorCases.CircuitAddress);
    }

    // A permission that cannot be read is a refusal - nothing was sent - said as unreadable, not as a denial and not as a
    // failed write: one row, and no mail. At the page's ask or at the service's.
    [Theory]
    [MemberData(nameof(WritesAndWithdrawals))]
    public async Task APermissionThatCannotBeRead_IsRefused_SendsNothing_AndSaysSo(string write, bool atTheServicesAsk)
    {
        var page = PageFor();
        if (atTheServicesAsk)
            BeforeTheSend(write, () => _h.PermissionStoreUnreadable = true);
        else
            _h.PermissionStoreUnreadable = true;

        await Run(page, write);

        Assert.DoesNotContain(RequestOf(write), _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"M365GroupManagement_{write}", Text(row, "action"));
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: atTheServicesAsk);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The order is the rule: the second ask comes after everything else the write waits for - the token, the member's
    // lookup and protection check - and only the request follows it.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task PermissionHeldThroughout_IsAskedLast_AndTheWriteIsSent(string write)
    {
        var page = PageFor();

        await Run(page, write);

        var sent = _h.Sequence.IndexOf(RequestOf(write));
        Assert.True(sent > 0, $"the write was not sent: {string.Join(", ", _h.Sequence)}");
        Assert.Equal($"ask {Policy}", _h.Sequence[sent - 1]);
        Assert.Equal(2, _h.Sequence.Take(sent).Count(step => step == $"ask {Policy}"));
        Assert.Contains(StandInGraph.TokenRequest, _h.Sequence.Take(sent - 1));
        if (IsMembership(write))
            Assert.Contains(ProtectionCheck, _h.Sequence.Take(sent - 1));

        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"M365GroupManagement_{write}", Text(row, "action"));
        Assert.Equal("Success", Text(row, "result"));
        Assert.False(row.TryGetProperty("refusedAt", out _));
        Assert.Equal(1, _h.AdminNotifications());
    }

    // A protected member is changed only while the operator may service it, decided again at the re-check from the
    // servicer entry as it stands then. The success row carries the note of the grant the write went under.
    [Theory]
    [MemberData(nameof(MembershipWrites))]
    public async Task AProtectedMemberTheOperatorMayService_IsWritten_WithTheNoteOfTheGrant(string write)
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageFor();

        await Run(page, write);

        Assert.Contains(RequestOf(write), _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Success", Text(row, "result"));
        Assert.Equal(ServicedBy(ServicerGroup), Text(row, ProtectedPrincipalServicing.AuditKey));
    }

    // The servicer entry is edited after the protection check let the write through and before the request: the operator
    // still holds every policy, and only an ask that decides the grant again refuses - in the protected member's words,
    // recorded as that member's refusal and announced to the administrators as it is at the first check.
    [Theory]
    [MemberData(nameof(MembershipWrites))]
    public async Task TheServicerGrantWithdrawnAfterTheProtectionCheck_SendsNothing_AndIsRefusedAsTheProtectedMember(string write)
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageFor();
        AtTheServicesToken(() => _h.SetServicers(Policy));

        await Run(page, write);

        Assert.DoesNotContain(RequestOf(write), _h.Graph.Requests);
        Assert.True(_h.Permitted);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal("Failed", Text(row, "result"));
        Assert.Equal($"Protected principal (directory-unresolved) - matched rules: {ProtectionRule}", Text(row, "error"));
        AssertRefusalRow(row, "ProtectedPrincipalCheck", foundAtRecheck: true);
        Assert.False(row.TryGetProperty(ProtectedPrincipalServicing.AuditKey, out _));
        Assert.Contains(ProtectedMemberRefusal, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(new List<(bool, string?)> { (false, ProtectedMemberRefusal) }, _h.AdminNotices());
    }

    // A servicer entry that cannot be read says nothing of the grant: at the re-check, or at the protection check itself,
    // the write is refused as a check that could not be made - never as the protected member's refusal - and nobody is
    // mailed.
    [Theory]
    [InlineData("AddMember", false)]
    [InlineData("AddMember", true)]
    [InlineData("RemoveOwner", false)]
    [InlineData("RemoveOwner", true)]
    public async Task AServicerEntryThatCannotBeRead_IsRefusedAsACheckThatCouldNotBeMade(string write, bool atTheRecheck)
    {
        _h.UserIsProtected = true;
        _h.SetServicers(Policy, ServicerGroup);
        var page = PageFor();
        if (atTheRecheck)
            AtTheServicesToken(() => _h.SectionStore.ReadsFail = true);
        else
            _h.SectionStore.ReadsFail = true;

        await Run(page, write);

        Assert.DoesNotContain(RequestOf(write), _h.Graph.Requests);
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Text(row, "error"));
        AssertRefusalRow(row, "Authorization", foundAtRecheck: atTheRecheck);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, RenderedText(page), StringComparison.Ordinal);
        Assert.Equal(0, _h.AdminNotifications());
    }

    // The refusal is rendered whatever the availability check finds at the next render: a refusal because the permission
    // store could not be read can meet a module configuration that cannot be read either, which reads as no Secret ID.
    [Fact]
    public async Task ARefusal_IsShown_WhenTheModuleReadsAsNotConfiguredAtTheNextRender()
    {
        var page = PageFor();
        BeforeTheSend("Create", () => _h.PermissionStoreUnreadable = true);

        await Run(page, "Create");
        Assert.DoesNotContain(RequestOf("Create"), _h.Graph.Requests);

        using var dir = new TempDir();
        var env = Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.ContentRootPath.Returns(dir.Path);
        var unreadable = new ModuleConfigService(new ExchangeAdminWeb.Modules.ModuleCatalog(), env,
            new ExchangeAdminWeb.Services.Storage.ModuleConfigRepository(new UnreadableConfigStore()), NullLogger<ModuleConfigService>.Instance);
        SetProperty(page, "GroupService", new M365GroupManagementService(
            new GraphClientFactory(unreadable, null!, Substitute.For<IHttpClientFactory>()), _h.Protection, _h.Servicers,
            NullLogger<M365GroupManagementService>.Instance));

        // A configuration that cannot be read is said as that - never as a Secret ID to set.
        var shown = RenderedText(page);
        Assert.Contains("M365 Group Management module configuration could not be read. Try again shortly.", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("is not configured", shown, StringComparison.Ordinal);
        Assert.Contains(AuthorizationRecheck.UnreadableNothingWritten, shown, StringComparison.Ordinal);
    }

    // A configuration that was read and holds no Secret ID says which field to set.
    [Fact]
    public void AModuleWithNoSecretId_SaysWhichFieldToSet()
    {
        var page = PageFor();
        using var dir = new TempDir();
        var env = Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.ContentRootPath.Returns(dir.Path);
        var unset = new ModuleConfigService(new ExchangeAdminWeb.Modules.ModuleCatalog(), env,
            TestConfigStore.CreateModuleConfig(dir.Path), NullLogger<ModuleConfigService>.Instance);
        SetProperty(page, "GroupService", new M365GroupManagementService(
            new GraphClientFactory(unset, null!, Substitute.For<IHttpClientFactory>()), _h.Protection, _h.Servicers,
            NullLogger<M365GroupManagementService>.Instance));

        var shown = RenderedText(page);
        Assert.Contains("M365 Group Management module is not configured. Set ", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be read", shown, StringComparison.Ordinal);
    }

    // An answer that does not show whether Graph applied the write - a gateway time-out - is never said as not done.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AGatewayTimeOut_IsSaidAsAnOutcomeNotKnown_NeverAsNotDone(string write)
    {
        _h.Graph[RequestOf(write)] = (HttpStatusCode.GatewayTimeout, "");
        var page = PageFor();

        await Run(page, write);

        Assert.Contains(RequestOf(write), _h.Graph.Requests);
        var shown = RenderedText(page);
        Assert.Contains("does not show whether", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed to", shown, StringComparison.Ordinal);
        AssertRecordedAndMailedAsNotKnown(write);
    }

    // The request went and its answer was lost - the connection dropped, or the client timed out: Graph may have acted on
    // it, so it is never said as failed, and the administrator is told to check the group before trying again.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ALostAnswer_IsSaidAsAnOutcomeNotKnown_NeverAsFailed(string write)
    {
        _h.Graph.Faults[RequestOf(write)] = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing.");
        var page = PageFor();

        await Run(page, write);

        Assert.Contains(RequestOf(write), _h.Graph.Requests);
        var shown = RenderedText(page);
        Assert.Contains("was not received, so whether it was applied is not known. Check the group before trying again.", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed to", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("canceled", shown, StringComparison.Ordinal);
        AssertRecordedAndMailedAsNotKnown(write);
    }

    // A write whose outcome is not known is filed Undetermined and mailed NOT CONFIRMED - never Failed, never FAILED.
    private void AssertRecordedAndMailedAsNotKnown(string write)
    {
        var row = Assert.Single(_h.AuditRows());
        Assert.Equal($"M365GroupManagement_{write}", Text(row, "action"));
        Assert.Equal("Undetermined", Text(row, "result"));
        Assert.False(row.TryGetProperty("refusedAt", out _));

        var mail = Assert.Single(_h.AdminMails());
        Assert.Contains("NOT CONFIRMED", mail.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("FAILED", mail.Subject, StringComparison.Ordinal);
        Assert.Contains(StatusRow("NOT CONFIRMED"), mail.Body, StringComparison.Ordinal);
    }

    // A request that provably never left - the connection to Graph was never made - is a failure, and says nothing was sent.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ARequestThatNeverLeft_IsAFailure_ThatSaysNothingWasSent(string write)
    {
        _h.Graph.Faults[RequestOf(write)] = new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made.");
        var page = PageFor();

        await Run(page, write);

        var shown = RenderedText(page);
        Assert.Contains(M365GroupManagementService.GraphNotReached, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("not known", shown, StringComparison.Ordinal);
    }

    // 202 Accepted takes a request without confirming it, for any write: never said as done, nor as failed.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AnAcceptedAnswer_IsSaidAsNotConfirmed_NeverAsDoneOrFailed(string write)
    {
        _h.Graph[RequestOf(write)] = (HttpStatusCode.Accepted, "");
        var page = PageFor();

        await Run(page, write);

        var shown = RenderedText(page);
        Assert.Contains("(202 Accepted) but did not confirm it was applied. Check the group before trying again.", shown, StringComparison.Ordinal);
        foreach (var done in new[] { "Created M365 group", "Updated '", "Deleted '", "Added member", "Added owner", "Removed member", "Removed owner", "Failed to" })
            Assert.DoesNotContain(done, shown, StringComparison.Ordinal);
        AssertRecordedAndMailedAsNotKnown(write);
    }

    // A create is confirmed by Graph's 201 Created, not by any other success - and one so answered may exist, so it is not
    // known, not failed.
    [Fact]
    public async Task ACreateAnsweredWithoutCreated_IsNotReportedAsCreated_NorAsFailed()
    {
        _h.Graph["POST /groups"] = (HttpStatusCode.OK, "{}");
        var page = PageFor();

        await Run(page, "Create");

        var shown = RenderedText(page);
        Assert.DoesNotContain("Created M365 group", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed to", shown, StringComparison.Ordinal);
        AssertRecordedAndMailedAsNotKnown("Create");
    }

    /// <summary>A config store that cannot be read.</summary>
    private sealed class UnreadableConfigStore : ExchangeAdminWeb.Services.Storage.IConfigStore
    {
        public long GetChangeToken() => throw new InvalidOperationException("store unreadable");

        public T Read<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, T> read) => throw new InvalidOperationException("store unreadable");

        public T Write<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction, T> write) =>
            throw new InvalidOperationException("store unreadable");

        public void Write(Action<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction> write) =>
            throw new InvalidOperationException("store unreadable");
    }

    // ---- where the permission is withdrawn ------------------------------------------------------------------------

    // After the page's ask and before the request: for a group's own write, while the service takes its token - nothing
    // else stands between the page's ask and it; for a membership change, while the member is put through the protection
    // check, which follows the member's lookup.
    private void BeforeTheSend(string write, Action withdraw)
    {
        if (IsMembership(write))
            _h.DuringTheProtectionCheck = withdraw;
        else
            _h.Graph.OnTokenRequest = withdraw;
    }

    // After the protection check let the write through: at the token the service takes for the request. Every request
    // renews its token here, so that is the second token of a membership change (the first is the member's lookup).
    private void AtTheServicesToken(Action withdraw)
    {
        _h.Graph.TokenLifetimeSeconds = 60;
        var tokens = 0;
        _h.Graph.OnTokenRequest = () =>
        {
            if (++tokens == 2)
                withdraw();
        };
    }

    // ---- the page ---------------------------------------------------------------------------------------------------

    private static bool IsMembership(string write) => write is "AddMember" or "AddOwner" or "RemoveMember" or "RemoveOwner";

    private static string RequestOf(string write) => write switch
    {
        "Create" => "POST /groups",
        "Update" => $"PATCH /groups/{GroupId}",
        "Delete" => $"DELETE /groups/{GroupId}",
        "AddMember" => $"POST /groups/{GroupId}/members/$ref",
        "AddOwner" => $"POST /groups/{GroupId}/owners/$ref",
        "RemoveMember" => $"DELETE /groups/{GroupId}/members/{MemberId}/$ref",
        _ => $"DELETE /groups/{GroupId}/owners/{MemberId}/$ref",
    };

    private Page PageFor()
    {
        var page = new Page();
        _h.Inject(page, checksPrincipals: false);
        SetProperty(page, "GroupService", new M365GroupManagementService(
            _h.GraphClientsFor("M365GroupManagement"), _h.Protection, _h.Servicers, NullLogger<M365GroupManagementService>.Instance));
        SetField(page, "authChecked", true);
        SetField(page, "formTicketNumber", Ticket);
        SetField(page, "memberTicketNumber", Ticket);
        SetField(page, "selectedGroup", Group);
        SetField(page, "members", new List<M365GroupMember> { Member });
        SetField(page, "owners", new List<M365GroupMember> { Member });
        return page;
    }

    private static Task Run(Page page, string write)
    {
        switch (write)
        {
            case "Create":
                SetField(page, "editingGroup", null);
                SetField(page, "formDisplayName", Group.DisplayName);
                SetField(page, "formMailNickname", "financeteam");
                return Call(page, "SaveGroup");
            case "Update":
                SetField(page, "editingGroup", Group);
                SetField(page, "formDisplayName", Group.DisplayName);
                return Call(page, "SaveGroup");
            case "Delete":
                return Call(page, "DeleteGroup", Group);
            case "AddMember":
                SetField(page, "addMemberIdentity", MemberUpn);
                return Call(page, "AddMember");
            case "AddOwner":
                SetField(page, "addOwnerIdentity", MemberUpn);
                return Call(page, "AddOwner");
            case "RemoveMember":
                return Call(page, "RemoveMember", Member);
            default:
                return Call(page, "RemoveOwner", Member);
        }
    }

#pragma warning disable BL0006 // the page's render tree read back as text, the Comms10kOwnedJobsPageTests pattern
    private static string RenderedText(Page page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        // The check the renderer itself makes of a component's output: a tree left with an element open is refused.
        (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
            .Invoke(builder, [page]);
        var frames = builder.GetFrames();
        return string.Join(" ", frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
        {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }
#pragma warning restore BL0006
}
