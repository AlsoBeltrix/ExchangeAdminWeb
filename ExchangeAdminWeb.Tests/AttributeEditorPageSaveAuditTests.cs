using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Progress;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.ADAttributeEditor;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// aud-a28g: the editor page's own save refusals and its catch wrote no audit record.
/// </summary>
/// <remarks>
/// ConfirmSave is driven itself - the compiled page's handler, invoked by reflection with its
/// injected services set, the Comms10k and Defender handler pattern; no renderer is needed because
/// the handler never renders. Behind it is <see cref="AttributeEditorHarness"/>'s real service, so
/// what the page leaves to SaveAsync is recorded by SaveAsync. Each attempt must leave exactly one
/// record, whichever of the two wrote it. Conditions are asserted, not wording.
/// </remarks>
public sealed class AttributeEditorPageSaveAuditTests : IDisposable
{
    private const string Operator = "EXAMPLE\\operator";
    private const string Ip = "10.0.0.5";
    private const string Ticket = "CHG0200";
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly AttributeEditorHarness _h = new();
    private readonly ActivityProgressService _progress = new();
    private readonly IAuthorizationService _authorization = Substitute.For<IAuthorizationService>();
    private readonly HashSet<string> _granted = new(StringComparer.Ordinal) { "ADAttributeEditor", "ADAttributeEditorLevel1" };
    private Exception? _authorizationFailure;

    /// <summary>The operator the circuit holds now: the signed-in operator, until the circuit is revoked.</summary>
    private ClaimsPrincipal _operator = AttributeEditorHarness.Operator();

    public AttributeEditorPageSaveAuditTests()
    {
        // Answers for the principal it is handed: a check made on a principal captured before the circuit was revoked
        // would still pass here.
        _authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call => _authorizationFailure is { } failure
                ? Task.FromException<AuthorizationResult>(failure)
                : _levelsUnreadable && call.ArgAt<string>(2).StartsWith("ADAttributeEditorLevel", StringComparison.Ordinal)
                    ? Task.FromResult(AuthorizationResult.Failed(AuthorizationFailure.Failed(
                        [new ExchangeAdminWeb.Authorization.AuthorizationStoreUnreadable(
                            Substitute.For<IAuthorizationHandler>(), "The groups allowed for the level could not be read.")])))
                : Task.FromResult(_granted.Contains(call.ArgAt<string>(2)) && call.ArgAt<ClaimsPrincipal>(0).Identity?.IsAuthenticated == true
                    ? AuthorizationResult.Success()
                    : AuthorizationResult.Failed()));
    }

    /// <summary>The store that decides the level permissions cannot be read; the module permission still answers.</summary>
    private bool _levelsUnreadable;

    /// <summary>The circuit's client info, as the page is handed it: its own address is the one the page read when it opened.</summary>
    private readonly ExchangeAdminWeb.Services.ClientInfoService _clientInfo = new() { IpAddress = Ip };

    public void Dispose()
    {
        _progress.Dispose();
        _h.Dispose();
    }

    private static AttributeChange Title() => new("title", "Job Title", "Analyst", "Lead Analyst");

    /// <summary>The page as it stands when the operator confirms the diff preview.</summary>
    private Page PageShowing(LocalAd.User? user, params AttributeChange[] changes)
    {
        var page = new Page();
        SetProperty(page, "EditorService", _h.Service);
        SetProperty(page, "Progress", _progress);
        var authState = Substitute.For<AuthenticationStateProvider>();
        authState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(_operator)));
        SetProperty(page, "AuthStateProvider", authState);
        SetProperty(page, "AuthorizationService", _authorization);
        SetProperty(page, "Revocation", new ExchangeAdminWeb.Authorization.CircuitRevocation());
        SetProperty(page, "Tickets", new TicketGate(TestServiceNow.Dormant()));
        SetProperty(page, "Email", _h.Email);
        SetProperty(page, "Logger", NullLogger<Page>.Instance);
        SetProperty(page, "ClientInfo", _clientInfo);
        SetField(page, "currentUser", Operator);
        SetField(page, "clientIpAddress", Ip);
        SetField(page, "ticketNumber", Ticket);
        if (user is not null)
        {
            SetField(page, "lookupResult", new AttributeLookupResult(
                true, null, AttributeEditorHarness.PrincipalFor(user), "OnPremAD", false, null, null));
        }

        SetField(page, "pendingChanges", changes.ToList());
        return page;
    }

    private static void SetProperty(Page page, string name, object value) =>
        typeof(Page).GetProperty(name, PrivateInstance)!.SetValue(page, value);

    private static void SetField(Page page, string name, object? value) =>
        typeof(Page).GetField(name, PrivateInstance)!.SetValue(page, value);

    private static Task ConfirmSave(Page page) =>
        (Task)typeof(Page).GetMethod("ConfirmSave", PrivateInstance)!.Invoke(page, null)!;

    /// <summary>What the page told the operator.</summary>
    private static (bool Success, string Message) Shown(Page page) =>
        ((bool, string))typeof(Page).GetField("operationResult", PrivateInstance)!.GetValue(page)!;

    private static string Text(JsonElement record, string property) =>
        record.GetProperty(property).GetString() ?? "";

    /// <summary>One refusal record, saying where it refused, that nothing was tried, and what the operator saw.</summary>
    private static void AssertRefusal(JsonElement record, string refusedAt, string target, string shown)
    {
        Assert.Equal("ADAttributeEdit_Refused", Text(record, "action"));
        Assert.Equal("ADAttributeEditor", Text(record, "category"));
        Assert.Equal("Failed", Text(record, "result"));
        Assert.Equal(refusedAt, Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(shown, Text(record, "error"));
        Assert.Equal(target, Text(record, "target"));
        Assert.Equal("operator", Text(record, "user"));
        Assert.Equal(Ip, Text(record, "ip"));
        Assert.Equal(Ticket, Text(record, "ticket"));
    }

    // ---- refusals the page makes itself --------------------------------------------------------

    // The level permissions' store cannot be read once the module permission has passed: nothing is known of the
    // operator's level. The save is refused as a check that could not be made - not as an attribute above their level,
    // which would be recorded and announced as one.
    [Fact]
    public async Task ALevelPermissionThatCannotBeRead_IsACheckThatCouldNotBeMade_NotAnAttributeAboveTheOperatorsLevel()
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        _levelsUnreadable = true;

        await ConfirmSave(page);

        Assert.Empty(_h.Ad.Sets);
        Assert.Equal((false, AuthorizationRecheck.UnreadableNothingWritten), Shown(page));
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusal(record, WriteRefusal.AuthorizationStep, alex.Upn, AuthorizationRecheck.UnreadableNothingWritten);
        Assert.Empty(_h.Notices);
    }

    // The page opened under another account and the save refused at its first ask: the refusal row names the account the
    // ask read, not the page-load account; and one that read no usable account says Unknown.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveRefusedAtItsFirstAsk_IsRecordedUnderTheAccountTheAskRead(bool readNoAccount)
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        SetField(page, "currentUser", "EXAMPLE\\opened-the-page");
        if (readNoAccount)
            _operator = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "EXAMPLE\\no-account-sid")], "TestAuth"));
        else
            _granted.Remove("ADAttributeEditor");

        await ConfirmSave(page);

        Assert.Empty(_h.Ad.Sets);
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("ADAttributeEdit_Refused", Text(record, "action"));
        Assert.Equal(WriteRefusal.AuthorizationStep, Text(record, "refusedAt"));
        Assert.Equal(readNoAccount ? "Unknown" : "operator", Text(record, "user"));
    }

    // ---- every row and notice of a save names the account its first ask read, with that account's address ----------

    /// <summary>A signed-in principal of <paramref name="account"/> holding the module's access group.</summary>
    private static ClaimsPrincipal SignedIn(string account, string accountSid) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, account), new Claim(ClaimTypes.PrimarySid, accountSid), new Claim(ClaimTypes.Role, AttributeEditorHarness.OperatorSid)],
        "TestAuth"));

    /// <summary>The page opened under one account, the circuit holding another now, as <see cref="ClickActorCases"/> sets them.</summary>
    private void OpenedByAnotherAccount(Page page, bool noCircuitAddress = false) =>
        ClickActorCases.OpenedByAnotherAccount(_clientInfo, page, noCircuitAddress,
            () => _operator = SignedIn(ClickActorCases.Clicker, ClickActorCases.ClickerSid));

    /// <summary>There is a row, and every row and notice of the save names the account (Unknown when null) and carries the address.</summary>
    private void AssertEveryRecordNames(string? account, string address)
    {
        var rows = _h.AuditEvents();
        Assert.NotEmpty(rows);
        foreach (var row in rows)
        {
            Assert.Equal(account is null ? "Unknown" : ClickActorCases.RowUser(account), Text(row, "user"));
            Assert.Equal(address, Text(row, "ip"));
        }

        foreach (var notice in _h.Notices)
        {
            Assert.Equal(account ?? "Unknown", notice.PerformedBy);
            Assert.Equal(address, notice.Ip);
        }
    }

    // The page opened under one account and the save clicked under another, who is allowed: its row and its notice name
    // the account that clicked.
    [Fact]
    public async Task AnAllowedSave_ClickedUnderAnotherAccount_IsRecordedAndAnnouncedUnderTheAccountThatClicked()
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        OpenedByAnotherAccount(page);

        await ConfirmSave(page);

        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.Single(_h.Ad.Sets);
        Assert.Single(_h.Notices);
        AssertEveryRecordNames(ClickActorCases.Clicker, Ip);
    }

    // With no circuit address, each account with an address of its own: the save's row, allowed or refused at the
    // page's level check, carries the address of the account that clicked; with no account read, Unknown, never the
    // page-opener's.
    [Theory]
    [InlineData("allowed")]
    [InlineData("level unreadable")]
    [InlineData("no account")]
    public async Task ASaveWithNoCircuitAddress_CarriesTheAddressOfTheAccountItNames(string how)
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        OpenedByAnotherAccount(page, noCircuitAddress: true);
        if (how == "level unreadable")
            _levelsUnreadable = true;
        if (how == "no account")
            _operator = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, ClickActorCases.Clicker)], "TestAuth"));

        await ConfirmSave(page);

        Assert.Equal(how == "allowed", _h.Ad.Sets.Count == 1);
        AssertEveryRecordNames(how == "no account" ? null : ClickActorCases.Clicker,
            how == "no account" ? "Unknown" : ClickActorCases.ClickerAddress);
    }

    // The save's own ask before the write refuses after the circuit came to hold yet another account, or was revoked:
    // the refusal is recorded under the account that clicked, with its address.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalAtTheSavesAsk_AfterTheAccountChangedAgain_IsRecordedUnderTheAccountThatClicked(bool byRevokingTheCircuit)
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        OpenedByAnotherAccount(page, noCircuitAddress: true);
        _h.Ad.ReadsAs = (_, stored) =>
        {
            _operator = byRevokingTheCircuit
                ? new ClaimsPrincipal(new ClaimsIdentity())
                : SignedIn(ClickActorCases.Other, ClickActorCases.OtherSid);
            return stored;
        };

        await ConfirmSave(page);

        Assert.Empty(_h.Ad.Sets);
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal(byRevokingTheCircuit ? WriteRefusal.AuthorizationStep : WriteRefusal.AccountChangedStep, Text(record, "refusedAt"));
        AssertEveryRecordNames(ClickActorCases.Clicker, ClickActorCases.ClickerAddress);
    }

    // A signed-in account whose name throws when read: the save writes as it would have, nothing escapes the handler,
    // and its row and notice name no account rather than the page-opener.
    [Fact]
    public async Task AnAccountWhoseNameThrows_SavesAsItWouldHave_AndNamesNoAccount()
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        OpenedByAnotherAccount(page);
        _operator = RecheckBeforeWriteHarness.SignedInWithANameThatThrows(ClickActorCases.ClickerSid);

        await ConfirmSave(page);

        Assert.True(Shown(page).Success, Shown(page).Message);
        Assert.Single(_h.Ad.Sets);
        AssertEveryRecordNames(null, Ip);
    }

    // Sweep item 41. The ticket was gated only by the Save button's markup, and SaveAsync has no ticket step: it is now checked
    // behind the button - presence by the shared rule, then ServiceNow where enabled - before the authorization re-check.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u200B")]
    public async Task ASaveWithNoUsableTicket_IsRefusedAndRecorded_BeforeTheAuthorizationCheck(string ticket)
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        SetField(page, "ticketNumber", ticket);

        await ConfirmSave(page);

        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal(TicketGate.RequiredMessage, shown.Message);
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("ADAttributeEdit_Refused", Text(record, "action"));
        Assert.Equal("TicketValidation", Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(shown.Message, Text(record, "error"));
        Assert.Empty(_authorization.ReceivedCalls());
        Assert.Equal(0, _h.Service.SessionsOpened);
        Assert.Empty(_h.Ad.Sets);
    }

    [Fact]
    public async Task ASaveWithATicketServiceNowRejects_IsRefusedAndRecorded_BeforeTheAuthorizationCheck()
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        var (serviceNow, requests) = TestServiceNow.Enabled("""{"result":[]}""");
        SetProperty(page, "Tickets", new TicketGate(serviceNow));

        await ConfirmSave(page);

        var shown = Shown(page);
        Assert.Equal($"Ticket validation failed: Ticket {Ticket} not found in ServiceNow", shown.Message);
        AssertRefusal(Assert.Single(_h.AuditEvents()), "TicketValidation", alex.Upn, shown.Message);
        Assert.Single(requests);
        Assert.Empty(_authorization.ReceivedCalls());
        Assert.Empty(_h.Ad.Sets);
    }

    // Decision 2026-11-09: a ticket pasted with a zero-width space is not refused for it - ServiceNow is asked about, and the
    // record carries, the ticket with the character removed.
    [Fact]
    public async Task ASaveWithATicketTypedWithAZeroWidthSpace_IsCheckedAndRecordedSanitized()
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        SetField(page, "ticketNumber", TicketPresenceTests.WithZeroWidthSpace(Ticket));
        var (serviceNow, requests) = TestServiceNow.Enabled("""{"result":[]}""");
        SetProperty(page, "Tickets", new TicketGate(serviceNow));

        await ConfirmSave(page);

        var shown = Shown(page);
        Assert.Equal($"Ticket validation failed: Ticket {Ticket} not found in ServiceNow", shown.Message);
        AssertRefusal(Assert.Single(_h.AuditEvents()), "TicketValidation", alex.Upn, shown.Message);
        Assert.Single(requests);
    }


    [Fact]
    public async Task AnAuthorizationRefusal_LeavesOneRefusalRecord_AndOpensNoDirectorySession()
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        _granted.Remove("ADAttributeEditor");

        await ConfirmSave(page);

        var shown = Shown(page);
        Assert.False(shown.Success);
        AssertRefusal(Assert.Single(_h.AuditEvents()), "Authorization", alex.Upn, shown.Message);
        Assert.Equal(0, _h.Service.SessionsOpened);
        Assert.Empty(_h.Ad.Sets);
        Assert.Empty(_h.Notices);
    }

    // The page's first check passes; what the save was allowed on goes while it re-reads the account - the module
    // permission, the operator's level for the attribute being changed, or the circuit itself, which touches no
    // permission and which only a check that reads the operator afresh can see. The save asks all of it again before
    // it writes and refuses by what refused: the permission or the circuit with the page's authorization record and
    // no notice, the level as the level refusal the save records and announces when it finds one as it begins.
    [Theory]
    [InlineData("permission", "Authorization denied.", "Authorization", false)]
    [InlineData("level", "Access denied: you do not have permission to edit title.", "LevelCheck", true)]
    [InlineData("circuit", "Authorization denied.", "Authorization", false)]
    public async Task WhatTheSaveWasAllowedOn_WithdrawnWhileItPrepared_IsRefusedByTheSave_AndRecordedAndAnnouncedByWhatRefused(
        string withdrawn, string shownRefusal, string refusedAt, bool announced)
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        _h.Ad.ReadsAs = (_, stored) =>
        {
            switch (withdrawn)
            {
                case "permission":
                    _granted.Remove("ADAttributeEditor");
                    break;
                case "level":
                    _granted.Remove("ADAttributeEditorLevel1");
                    break;
                default:
                    _operator = new ClaimsPrincipal(new ClaimsIdentity());
                    break;
            }

            return stored;
        };

        await ConfirmSave(page);

        Assert.Empty(_h.Ad.Sets);
        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal(shownRefusal, shown.Message);
        var record = Assert.Single(_h.AuditEvents());
        AssertRefusal(record, refusedAt, alex.Upn, shown.Message);
        Assert.True(record.GetProperty("foundAtRecheck").GetBoolean());
        Assert.Equal(1, _h.Service.SessionsOpened);
        Assert.Equal(announced ? 1 : 0, _h.Notices.Count);
        Assert.Equal(2, _authorization.ReceivedCalls().Count(call => Equals(call.GetArguments()[2], "ADAttributeEditor")));
    }

    [Fact]
    public async Task ASaveWithNoLookedUpUser_LeavesOneRefusalRecord_AndOpensNoDirectorySession()
    {
        // A search that cleared the panel between the preview and the confirm: there is no target
        // to save to, which is a refused attempt like any other.
        var page = PageShowing(null, Title());

        await ConfirmSave(page);

        var shown = Shown(page);
        Assert.False(shown.Success);
        AssertRefusal(Assert.Single(_h.AuditEvents()), "Lookup", "(none)", shown.Message);
        Assert.Equal(0, _h.Service.SessionsOpened);
        Assert.Empty(_h.Notices);
    }

    // ---- refusals the page now leaves to the service ------------------------------------------

    [Fact]
    public async Task ACorruptAllowlist_IsRefusedOnce_ByTheService()
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        _h.CorruptAllowlist();

        await ConfirmSave(page);

        var shown = Shown(page);
        Assert.False(shown.Success);
        AssertRefusal(Assert.Single(_h.AuditEvents()), "AllowlistConfig", alex.Upn, shown.Message);
        Assert.Equal(0, _h.Service.SessionsOpened);
        // SaveAsync announces every result it returns (aud-a26b), so this refusal now has one notice.
        var notice = Assert.Single(_h.Notices);
        Assert.False(notice.Success);
    }

    [Fact]
    public async Task AnAttributeAboveTheOperatorsLevel_IsRefusedOnce_ByTheService()
    {
        // extensionAttribute5 is level 2; this operator holds level 1 only.
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, new AttributeChange("extensionAttribute5", "Cost Centre", null, "CC-42"));

        await ConfirmSave(page);

        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Contains("extensionAttribute5", shown.Message, StringComparison.Ordinal);
        AssertRefusal(Assert.Single(_h.AuditEvents()), "LevelCheck", alex.Upn, shown.Message);
        Assert.Equal(0, _h.Service.SessionsOpened);
        Assert.Empty(_h.Ad.Sets);
        var notice = Assert.Single(_h.Notices);
        Assert.False(notice.Success);
    }

    // The page's own check cannot be made: the authorization service throws. Nothing was tried - no session was
    // opened - so it is a refusal, recorded as the page's authorization refusal is and announced to nobody. It is not
    // a failed save for the catch to record and mail.
    [Fact]
    public async Task APermissionThatCannotBeChecked_IsARefusal_NotAFailedSave_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        _authorizationFailure = new InvalidOperationException("the authorization store could not be read");

        await ConfirmSave(page);

        var shown = Shown(page);
        Assert.False(shown.Success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, shown.Message);
        AssertRefusal(Assert.Single(_h.AuditEvents()), "Authorization", alex.Upn, shown.Message);
        Assert.Equal(0, _h.Service.SessionsOpened);
        Assert.Empty(_h.Ad.Sets);
        Assert.Empty(_h.Notices);
    }

    // ---- the catch -----------------------------------------------------------------------------

    [Fact]
    public async Task AnExceptionTheSaveDoesNotReturn_LeavesOneFailureRecord_AndTheCatchsOneNotice()
    {
        // The save throws where it catches nothing: its protected-principal check.
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());
        _h.Protection.Decide = _ => throw new InvalidOperationException("the protection rules could not be read");

        await ConfirmSave(page);

        var shown = Shown(page);
        Assert.False(shown.Success);
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("ADAttributeEditor_Update", Text(record, "action"));
        Assert.Equal("Failed", Text(record, "result"));
        Assert.Equal(shown.Message, Text(record, "error"));
        Assert.Equal(alex.Upn, Text(record, "target"));
        Assert.Equal(Ticket, Text(record, "ticket"));
        // Not a refusal: the record must not claim nothing was tried.
        Assert.False(record.TryGetProperty("refusedAt", out _));
        Assert.False(record.TryGetProperty("mutationAttempted", out _));
        Assert.Equal(0, _h.Service.SessionsOpened);
        var notice = Assert.Single(_h.Notices);
        Assert.False(notice.Success);
        Assert.Equal(shown.Message, notice.Error);
    }

    // ---- the control ---------------------------------------------------------------------------

    [Fact]
    public async Task ASaveThatGoesThrough_LeavesExactlyOneRecord_TheService()
    {
        // The page adds no record of its own to an attempt SaveAsync records.
        var alex = _h.Ad.AddAlex();
        var page = PageShowing(alex, Title());

        await ConfirmSave(page);

        Assert.True(Shown(page).Success, Shown(page).Message);
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("ADAttributeEditor_Update", Text(record, "action"));
        Assert.Equal("Success", Text(record, "result"));
        Assert.Single(_h.Ad.Sets);
        Assert.Single(_h.Notices);
        // The permission was asked twice: by the page before the save, and by the save before its write.
        Assert.Equal(2, _authorization.ReceivedCalls().Count(call => Equals(call.GetArguments()[2], "ADAttributeEditor")));
    }

    // ---- aud-a26u: the grid offers for editing only what the editor can write -------------------------------------

    [Fact]
    public async Task TheGrid_ShowsTheReasonInPlaceOfTheInput_ForEachAttributeTheEditorCannotWrite()
    {
        // The lookup's "555-0100; 555-0101" and "binary (16 bytes)" filled editable text inputs, and only the save said
        // the editor writes neither. The search runs against the harness's directory, and the grid is read from the
        // page's own render tree.
        _h.Allowlist.SaveAllowlist(
        [
            new AttributeRow("title", "Job Title", "String", null, false, true, null, null, 1),
            new AttributeRow("otherTelephone", "Other Phones", "String", null, false, true, null, null, 1),
            new AttributeRow("thumbnailPhoto", "Photo", "String", null, false, true, null, null, 1),
        ]);
        _h.Service.InvalidateAllowlistCache();
        var alex = _h.Ad.AddAlex();
        alex.Attributes["otherTelephone"] = "555-0100|555-0101";
        alex.Attributes["thumbnailPhoto"] = "a picture";
        _h.Ad.ReadsAs = (name, stored) => name switch
        {
            _ when stored is null => null,
            "thumbnailPhoto" => new byte[16],
            "otherTelephone" => stored.Split('|'),
            _ => stored,
        };
        var page = PageShowing(null);
        SetProperty(page, "ProtectedPrincipalService", _h.Protection);
        SetProperty(page, "Servicers", _h.Servicers);
        SetField(page, "authChecked", true);
        SetField(page, "searchIdentity", alex.Upn);

        await PerformSearch(page);

        var (elements, text) = Rendered(page);
        var valueInputs = elements
            .Where(e => e.Name == "input" && Equals(e.Attributes.GetValueOrDefault("class"), "form-control form-control-sm"))
            .ToList();
        Assert.Equal("Analyst", Assert.Single(valueInputs).Attributes["value"]);
        Assert.DoesNotContain(elements, e => e.Name == "select");
        Assert.Contains(
            "This attribute holds 2 values in the directory; the attribute editor writes single-valued attributes only.",
            text, StringComparison.Ordinal);
        Assert.Contains(
            "This attribute is binary (16 bytes) in the directory; the attribute editor writes text attributes only.",
            text, StringComparison.Ordinal);
    }

    private static Task PerformSearch(Page page) =>
        (Task)typeof(Page).GetMethod("PerformSearch", PrivateInstance)!.Invoke(page, null)!;

#pragma warning disable BL0006
    /// <summary>
    /// The page's own render tree - its BuildRenderTree into a builder, no renderer, as the Comms10k and Defender page
    /// tests read theirs: each element with its attributes, and the text it renders.
    /// </summary>
    private static (List<(string Name, Dictionary<string, object?> Attributes)> Elements, string Text) Rendered(Page page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", PrivateInstance)!.Invoke(page, [builder]);
        var frames = builder.GetFrames();
        var elements = new List<(string Name, Dictionary<string, object?> Attributes)>();
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames.Array[i];
            if (frame.FrameType == RenderTreeFrameType.Element)
            {
                var attributes = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var j = i + 1; j < frames.Count && frames.Array[j].FrameType == RenderTreeFrameType.Attribute; j++)
                    attributes[frames.Array[j].AttributeName] = frames.Array[j].AttributeValue;
                elements.Add((frame.ElementName, attributes));
            }
            else if (frame.FrameType == RenderTreeFrameType.Text)
            {
                text.Append(frame.TextContent).Append(' ');
            }
            else if (frame.FrameType == RenderTreeFrameType.Markup)
            {
                text.Append(frame.MarkupContent).Append(' ');
            }
        }

        return (elements, text.ToString());
    }
#pragma warning restore BL0006
}
