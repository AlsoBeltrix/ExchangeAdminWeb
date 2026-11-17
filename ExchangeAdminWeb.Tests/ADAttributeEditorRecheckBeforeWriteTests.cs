using System.Text.Json;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A save asks the caller's authorization re-check once the object has been re-read and verified and the schema
/// read - after everything that takes time - as the last thing awaited before Set-ADUser is sent. A refusal there
/// sends nothing, is recorded as the page's own authorization refusal is, and mails nobody; a re-check that is
/// missing or throws refuses. The undo reaches the same save and is refused the same way.
/// </summary>
/// <remarks>
/// Driven through <see cref="AttributeEditorHarness"/>: the real service and undo service over a stand-in directory,
/// which says what it had been asked when the re-check was made.
/// </remarks>
public sealed class ADAttributeEditorRecheckBeforeWriteTests : IDisposable
{
    private const string Actor = "EXAMPLE\\operator";
    private const string Ip = "10.0.0.5";
    private const string Ticket = "CHG0500";
    private const string Denied = "Authorization denied.";

    private readonly AttributeEditorHarness _h = new();

    /// <summary>What the directory had been asked each time the re-check was made.</summary>
    private readonly List<(IReadOnlyList<string> Calls, int SchemaReads)> _asks = [];
    private bool _permitted = true;

    /// <summary>The operator the caller's re-check answers with, and the level they hold then.</summary>
    private System.Security.Claims.ClaimsPrincipal? _operatorNow = AttributeEditorHarness.Operator();
    private int? _levelNow = 3;

    public void Dispose() => _h.Dispose();

    /// <summary>
    /// The undo's caller's re-check, as the event log answers it: it notes what the directory had been asked so far,
    /// and answers with the operator as they are now and a way to ask what they hold - the one level permission of
    /// their level - or with the refusal.
    /// </summary>
    private Task<UndoAuthority> UndoRecheck()
    {
        _asks.Add((_h.Ad.Calls, _h.Ad.SchemaReads.Count));
        return Task.FromResult(_permitted
            ? new UndoAuthority(_operatorNow, policy => Task.FromResult(policy == $"ADAttributeEditorLevel{_levelNow}"))
            : UndoAuthority.Refused(Denied));
    }

    /// <summary>
    /// The save's caller's re-check: it notes what the directory had been asked so far, and answers with the operator
    /// and their level as they are now, or with the refusal.
    /// </summary>
    private Task<AttributeEditAuthority> SaveRecheck()
    {
        _asks.Add((_h.Ad.Calls, _h.Ad.SchemaReads.Count));
        return Task.FromResult(_permitted ? new AttributeEditAuthority(_operatorNow, _levelNow) : AttributeEditAuthority.Refused(Denied));
    }

    /// <summary>Something changes while the save prepares: as the object is re-read, after the domain controller is pinned.</summary>
    private void DuringTheReRead(Action change) =>
        _h.Ad.ReadsAs = (_, stored) =>
        {
            change();
            return stored;
        };

    /// <summary>The permission goes while the save prepares.</summary>
    private void WithdrawThePermissionDuringTheReRead() => DuringTheReRead(() => _permitted = false);

    private Task<AttributeSaveResult> SaveTitle(LocalAd.User user, Func<Task<AttributeEditAuthority>>? reauthorize) =>
        Save(user, new() { ["title"] = "Lead Analyst" }, reauthorize);

    private Task<AttributeSaveResult> Save(LocalAd.User user, Dictionary<string, string?> values,
        Func<Task<AttributeEditAuthority>>? reauthorize, System.Security.Claims.ClaimsPrincipal? actingUser = null, int? maxLevel = null) =>
        _h.Service.SaveAsync(
            AttributeEditorHarness.PrincipalFor(user), values, Actor, Ip, Ticket,
            actingUser ?? AttributeEditorHarness.Operator(), reauthorize, maxLevel);

    private static string Text(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) ? value.GetString() ?? "" : "";

    private static string ReRead(LocalAd.User user) => $"Get-ADUser|{user.Dn}|";

    private static string Write(LocalAd.User user) => $"Set-ADUser|{user.Dn}";

    /// <summary>The one record a refused re-check leaves on a forward save: the page's own authorization refusal.</summary>
    private static void AssertRefusedForAuthorization(JsonElement record, LocalAd.User user, string shown)
    {
        Assert.Equal("ADAttributeEdit_Refused", Text(record, "action"));
        Assert.Equal("ADAttributeEditor", Text(record, "category"));
        Assert.Equal("Failed", Text(record, "result"));
        Assert.Equal("Authorization", Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(shown, Text(record, "error"));
        Assert.Equal(user.Upn, Text(record, "target"));
        Assert.Equal(Ticket, Text(record, "ticket"));
    }

    // ---- the forward save ----------------------------------------------------------------------

    [Fact]
    public async Task PermissionWithdrawnWhileTheSavePrepared_SendsNoWrite_RecordsTheRefusal_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex();
        WithdrawThePermissionDuringTheReRead();

        var result = await SaveTitle(alex, SaveRecheck);

        Assert.Empty(_h.Ad.Sets);
        Assert.DoesNotContain(Write(alex), _h.Ad.Calls);
        Assert.False(result.Success);
        Assert.Equal(Denied, result.Error);
        Assert.True(result.ReauthorizationRefused);
        Assert.Equal("Analyst", alex.Attributes["title"]);

        // Asked once, with the object already re-read and the schema already read: the prepare half was over.
        var (calls, schemaReads) = Assert.Single(_asks);
        Assert.Contains(ReRead(alex), calls);
        Assert.Equal(1, schemaReads);

        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, Denied);
        Assert.Empty(_h.Notices);
    }

    [Fact]
    public async Task PermissionHeld_IsAskedOnceTheObjectIsReReadAndBeforeTheWrite_AndTheWriteGoes()
    {
        var alex = _h.Ad.AddAlex();

        var result = await SaveTitle(alex, SaveRecheck);

        Assert.True(result.Success, result.Error);
        Assert.Equal("Lead Analyst", Assert.Single(_h.Ad.Sets).Replace["title"]);

        var (calls, schemaReads) = Assert.Single(_asks);
        Assert.Contains(ReRead(alex), calls);
        Assert.Equal(1, schemaReads);
        Assert.DoesNotContain(Write(alex), calls);
        Assert.Contains(Write(alex), _h.Ad.Calls);

        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("ADAttributeEditor_Update", Text(record, "action"));
        Assert.Equal("Success", Text(record, "result"));
        Assert.True(Assert.Single(_h.Notices).Success);
    }

    [Fact]
    public async Task ASaveHandedNoRecheck_Refuses_SendsNoWrite_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex();

        var result = await SaveTitle(alex, reauthorize: null);

        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Error);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, AuthorizationRecheck.UnreadableNothingWritten);
        Assert.Empty(_h.Notices);
    }

    [Fact]
    public async Task ARecheckThatCannotBeRead_Refuses_SendsNoWrite_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex();

        var result = await SaveTitle(alex, () => throw new InvalidOperationException("the section access store could not be read"));

        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Error);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, AuthorizationRecheck.UnreadableNothingWritten);
        Assert.Empty(_h.Notices);
    }

    [Fact]
    public async Task ARecheckThatDoesNotAnswer_IsRefusedAtItsBound_AndSendsNoWrite()
    {
        // The save asks holding a directory throttle slot and an open session: a check that stalls is refused at
        // the bound, not waited on.
        var alex = _h.Ad.AddAlex();
        var service = _h.CreateServiceWithRecheckBound(TimeSpan.FromMilliseconds(300));
        var never = new TaskCompletionSource<AttributeEditAuthority>(TaskCreationOptions.RunContinuationsAsynchronously);

        var saving = service.SaveAsync(
            AttributeEditorHarness.PrincipalFor(alex), new() { ["title"] = "Lead Analyst" }, Actor, Ip, Ticket,
            AttributeEditorHarness.Operator(), () => never.Task);
        var settled = await Task.WhenAny(saving, Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        Assert.Same(saving, settled);
        var result = await saving;
        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Error);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, AuthorizationRecheck.UnreadableNothingWritten);
        Assert.Empty(_h.Notices);
    }

    [Fact]
    public async Task ASaveWithNothingToChange_WritesNothing_AndAsksNoRecheck()
    {
        // No write is sent, so there is nothing to re-check before: the save ends in its prepare half.
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");

        var result = await SaveTitle(alex, SaveRecheck);

        Assert.True(result.Success, result.Error);
        Assert.Empty(_h.Ad.Sets);
        Assert.Empty(_asks);
    }

    // ---- what the write was allowed on, asked again of the operator as they are now ------------

    // The level the operator held when the save began let it through; the level they hold when the write is about to
    // be sent does not. The module permission is still held, so only a re-check that asks the level again refuses.
    [Fact]
    public async Task LevelWithdrawnWhileTheSavePrepared_SendsNoWrite_IsRefusedInTheLevelsWords_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex();
        DuringTheReRead(() => _levelNow = 0);

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, SaveRecheck, maxLevel: 1);

        const string refused = "Access denied: you do not have permission to edit title.";
        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(refused, result.Error);
        Assert.True(result.ReauthorizationRefused);
        Assert.Single(_asks);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, refused);
        Assert.Empty(_h.Notices);
    }

    // The level asked again is the level of the attributes actually being changed. Cost Centre needs level 2 and Job
    // Title level 1; an operator down to level 1 by the time of the write may still change the title alone.
    [Theory]
    [InlineData("CC-100", true)]
    [InlineData("CC-200", false)]
    public async Task TheLevelAskedAgain_IsThatOfTheAttributesBeingChanged_NotOfEveryAttributeSubmitted(string costCentre, bool written)
    {
        var alex = _h.Ad.AddAlex();
        alex.Attributes["extensionAttribute5"] = "CC-100";
        DuringTheReRead(() => _levelNow = 1);

        var result = await Save(alex, new() { ["title"] = "Lead Analyst", ["extensionAttribute5"] = costCentre }, SaveRecheck, maxLevel: 2);

        if (written)
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(new[] { "title" }, Assert.Single(_h.Ad.Sets).Replace.Keys);
        }
        else
        {
            Assert.Empty(_h.Ad.Sets);
            Assert.Equal("Access denied: you do not have permission to edit extensionAttribute5.", result.Error);
            Assert.True(result.ReauthorizationRefused);
        }
    }

    // A protected account is written only by an operator who may service it. The grant that let the save begin is
    // asked again of the operator as they are when the write is about to be sent.
    [Fact]
    public async Task ServicerGrantNoLongerHeldWhenTheWriteIsDue_SendsNoWrite_IsRefused_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex();
        _h.Protection.Decide = _ => ProtectedPrincipalResult.Protected("protected for test", "User: alex.morgan@example.test");
        _h.GrantServicer();
        // The operator the circuit holds by then is no longer in the servicer group.
        DuringTheReRead(() => _operatorNow = AttributeEditorHarness.Operator());

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, SaveRecheck,
            actingUser: AttributeEditorHarness.Operator(AttributeEditorHarness.ServicerSid));

        const string refused = "Target is a protected principal and cannot be modified.";
        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(refused, result.Error);
        Assert.True(result.ReauthorizationRefused);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, refused);
        Assert.Empty(_h.Notices);
    }

    [Fact]
    public async Task ServicerGrantStillHeldWhenTheWriteIsDue_IsWritten_AndTheRecordNamesTheGrant()
    {
        var alex = _h.Ad.AddAlex();
        _h.Protection.Decide = _ => ProtectedPrincipalResult.Protected("protected for test", "User: alex.morgan@example.test");
        _h.GrantServicer();
        _operatorNow = AttributeEditorHarness.Operator(AttributeEditorHarness.ServicerSid);

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, SaveRecheck,
            actingUser: AttributeEditorHarness.Operator(AttributeEditorHarness.ServicerSid));

        Assert.True(result.Success, result.Error);
        Assert.Single(_h.Ad.Sets);
        Assert.Contains(AttributeEditorHarness.ServicerSid,
            Text(Assert.Single(_h.AuditEvents()), ProtectedPrincipalServicing.AuditKey), StringComparison.Ordinal);
    }

    // An answer that leaves out what the save needs - the operator, or the level of a save held to one - is not an
    // answer: the write is refused as a re-check that could not be made.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAnswerWithoutTheOperatorOrTheLevel_IsRefusedAsARecheckThatCouldNotBeMade(bool withoutTheOperator)
    {
        var alex = _h.Ad.AddAlex();
        if (withoutTheOperator)
            _operatorNow = null;
        else
            _levelNow = null;

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, SaveRecheck, maxLevel: 1);

        Assert.Empty(_h.Ad.Sets);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Error);
        Assert.True(result.ReauthorizationRefused);
    }

    [Theory]
    [InlineData(3, true, false, false)]
    [InlineData(2, false, true, true)]
    [InlineData(1, false, false, true)]
    [InlineData(0, false, false, false)]
    public async Task TheLevelAnOperatorHolds_IsTheHighestLevelPermissionTheyHold(int expected, bool level3, bool level2, bool level1)
    {
        var held = new Dictionary<string, bool>
        {
            ["ADAttributeEditorLevel3"] = level3,
            ["ADAttributeEditorLevel2"] = level2,
            ["ADAttributeEditorLevel1"] = level1,
        };

        Assert.Equal(expected, await ADAttributeEditorService.MaxLevelAsync(policy => Task.FromResult(held[policy])));
    }

    // ---- the undo, which reaches the same save ---------------------------------------------------

    private Task<UndoResult> UndoTheTitle(LocalAd.User user, Func<Task<UndoAuthority>>? reauthorize,
        System.Security.Claims.ClaimsPrincipal? actingUser = null) =>
        _h.CreateUndoService().ExecuteUndoAsync(
            AttributeEditorHarness.ForwardEdit(user, "title", from: "Analyst", to: "Lead Analyst"),
            Actor, Ip, Ticket, actingUser ?? AttributeEditorHarness.Operator(), reauthorize);

    /// <summary>
    /// Something changes while the undo's save prepares. The pin is read by the save alone, so the change lands after
    /// the undo's own lookup, enablement check and protection check.
    /// </summary>
    private void WhileTheUndosSavePrepares(Action change)
    {
        var pin = _h.Ad.RootDseHost;
        _h.Ad.RootDseHost = server =>
        {
            change();
            return pin(server);
        };
    }

    /// <summary>
    /// The undo's own refused record, for a refusal at its save's re-check: nothing reached the directory. It is the
    /// one record of that refusal - the save writes none of its own for a reversal.
    /// </summary>
    private JsonElement AssertTheUndoWasRefusedAtItsRecheck(LocalAd.User user, UndoResult result, string shown)
    {
        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(shown, result.Error);
        Assert.Equal("Lead Analyst", user.Attributes["title"]);

        var undo = Assert.Single(_h.AuditEvents());
        Assert.Equal("ADAttributeEditor_Undo", Text(undo, "action"));
        Assert.Equal("Failed", Text(undo, "result"));
        Assert.Equal("Authorization", Text(undo, "refusedAt"));
        Assert.False(undo.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(shown, Text(undo, "error"));
        Assert.Empty(_h.Notices);
        return undo;
    }

    // Everything the undo was allowed on is asked again before its write. The level the operator held when the undo
    // began let the reversal through; the level they hold when the write is due does not.
    [Fact]
    public async Task AnUndoWhoseLevelIsWithdrawnWhileItPrepared_SendsNoWrite_IsRecordedRefused_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        WhileTheUndosSavePrepares(() => _levelNow = 0);

        var result = await UndoTheTitle(alex, UndoRecheck);

        AssertTheUndoWasRefusedAtItsRecheck(alex, result, "Access denied: you do not have permission to edit title.");
        Assert.Single(_asks);
    }

    // The module's kill switch, thrown while the undo prepared: the reversal is the module's write, and is not sent.
    [Fact]
    public async Task AnUndoWhoseModuleIsSwitchedOffWhileItPrepared_SendsNoWrite_IsRecordedRefused_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        WhileTheUndosSavePrepares(() => _h.SwitchTheModule(on: false));

        var result = await UndoTheTitle(alex, UndoRecheck);

        AssertTheUndoWasRefusedAtItsRecheck(alex, result, "ADAttributeEditor module is not enabled.");
    }

    // A protected account's reversal needs the servicer grant, of the operator as they are when the write is due.
    [Fact]
    public async Task AnUndoWhoseServicerGrantIsNoLongerHeldWhenTheWriteIsDue_SendsNoWrite_IsRecordedRefused_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        _h.Protection.Decide = _ => ProtectedPrincipalResult.Protected("protected for test", "User: alex.morgan@example.test");
        _h.GrantServicer();
        WhileTheUndosSavePrepares(() => _operatorNow = AttributeEditorHarness.Operator());

        var result = await UndoTheTitle(alex, UndoRecheck, actingUser: AttributeEditorHarness.Operator(AttributeEditorHarness.ServicerSid));

        AssertTheUndoWasRefusedAtItsRecheck(alex, result, "Target is a protected principal and cannot be modified.");
    }

    // An answer that names no operator is not an answer.
    [Fact]
    public async Task AnUndoWhoseRecheckNamesNoOperator_IsRefusedAsARecheckThatCouldNotBeMade()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        _operatorNow = null;

        var result = await UndoTheTitle(alex, UndoRecheck);

        AssertTheUndoWasRefusedAtItsRecheck(alex, result, AuthorizationRecheck.UnreadableNothingWritten);
    }

    [Fact]
    public async Task AnUndoWhosePermissionIsWithdrawnWhileItPrepared_SendsNoWrite_IsRecordedRefused_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        WhileTheUndosSavePrepares(() => _permitted = false);

        var result = await UndoTheTitle(alex, UndoRecheck);

        var (calls, schemaReads) = Assert.Single(_asks);
        Assert.Contains(ReRead(alex), calls);
        Assert.Equal(1, schemaReads);

        // One record: the undo's own refused one - the one the event log writes for its own authorization refusal -
        // which never marks the edit reversed. The save, which made the refusal, leaves a reversal's to the undo.
        var undo = AssertTheUndoWasRefusedAtItsRecheck(alex, result, Denied);
        Assert.Equal("op-forward-1", Text(undo, "originalOperationId"));
        Assert.DoesNotContain("op-forward-1", ReversedOperations.From(
            _h.AuditEvents(),
            e => e.TryGetProperty("originalOperationId", out var id) ? id.GetString() : null,
            e => e.TryGetProperty("result", out var outcome) ? outcome.GetString() : null));
    }

    // The save's other refusals of a reversal are still the save's to record, beside the undo's: only the re-check's
    // is one event told twice.
    [Fact]
    public async Task AnUndoTheSaveRefusesBeforeItsRecheck_KeepsBothRecords()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        var edit = AttributeEditorHarness.ForwardEdit(alex, "title", from: "Analyst", to: "Lead Analyst");
        edit["_undoMaxLevel"] = 0;

        var result = await _h.CreateUndoService().ExecuteUndoAsync(
            edit, Actor, Ip, Ticket, AttributeEditorHarness.Operator(), UndoRecheck);

        Assert.False(result.Success);
        Assert.Empty(_asks);
        var records = _h.AuditEvents();
        Assert.Equal(2, records.Count);
        Assert.Equal("LevelCheck", Text(records.Single(r => Text(r, "action") == "ADAttributeEdit_Refused"), "refusedAt"));
        Assert.Single(records, r => Text(r, "action") == "ADAttributeEditor_Undo");
    }

    [Fact]
    public async Task AnUndoWhosePermissionHolds_IsAskedOnceTheObjectIsReRead_AndTheReversalGoes()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");

        var result = await UndoTheTitle(alex, UndoRecheck);

        Assert.True(result.Success, result.Error);
        Assert.Equal("Analyst", Assert.Single(_h.Ad.Sets).Replace["title"]);

        var (calls, _) = Assert.Single(_asks);
        Assert.Contains(ReRead(alex), calls);
        Assert.DoesNotContain(Write(alex), calls);
        Assert.Equal("ADAttributeEditor_Undo", Assert.Single(_h.Notices).Action);
    }

    [Fact]
    public async Task AnUndoHandedNoRecheck_Refuses_AndSendsNoWrite()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");

        var result = await UndoTheTitle(alex, reauthorize: null);

        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Error);
        var undo = _h.AuditEvents().Single(r => Text(r, "action") == "ADAttributeEditor_Undo");
        Assert.Equal("Authorization", Text(undo, "refusedAt"));
        Assert.Empty(_h.Notices);
    }
}
