using System.Text.Json;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A save asks the caller's authorization re-check once the object has been re-read and verified and the schema
/// read - after everything that takes time - as the last thing awaited before Set-ADUser is sent. A refusal there
/// sends nothing and is recorded and announced by what refused: the caller's permission as the page's own
/// authorization refusal is, mailing nobody; the level or a protected account as the save's first check records and
/// announces them. A re-check that is missing or throws refuses. The undo reaches the same save and is refused the
/// same way.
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

    /// <summary>Run as the re-check is made: after the object was re-read and verified, before the write is sent.</summary>
    private Action? _atTheAsk;

    /// <summary>The operator the circuit holds when an ask reads it, and the level they hold then.</summary>
    private System.Security.Claims.ClaimsPrincipal _operatorNow = AttributeEditorHarness.Operator();
    private int _levelNow = 3;

    public void Dispose() => _h.Dispose();

    /// <summary>
    /// What the caller's write needs of its operator, as a page states it - one policy - over an authorization
    /// service that notes what the directory had been asked each time that policy is asked, answers it from
    /// <see cref="_permitted"/>, and answers the level permissions with the one of the operator's level now.
    /// </summary>
    private WritePermission Permission() => WriteAuthorityStandIn.Permission(
        policy =>
        {
            if (policy != WriteAuthorityStandIn.Policy)
                return policy == $"ADAttributeEditorLevel{_levelNow}";

            _asks.Add((_h.Ad.Calls, _h.Ad.SchemaReads.Count));
            _atTheAsk?.Invoke();
            return _permitted;
        },
        Denied,
        operatorNow: () => _operatorNow);

    /// <summary>Something changes while the save prepares: as the object is re-read, after the domain controller is pinned.</summary>
    private void DuringTheReRead(Action change) =>
        _h.Ad.ReadsAs = (_, stored) =>
        {
            change();
            return stored;
        };

    /// <summary>The permission goes while the save prepares.</summary>
    private void WithdrawThePermissionDuringTheReRead() => DuringTheReRead(() => _permitted = false);

    private Task<AttributeSaveResult> SaveTitle(LocalAd.User user, WritePermission? permission) =>
        Save(user, new() { ["title"] = "Lead Analyst" }, permission);

    private Task<AttributeSaveResult> Save(LocalAd.User user, Dictionary<string, string?> values,
        WritePermission? permission, System.Security.Claims.ClaimsPrincipal? actingUser = null, int? maxLevel = null) =>
        _h.Service.SaveAsync(
            AttributeEditorHarness.PrincipalFor(user), values, Actor, Ip, Ticket,
            actingUser ?? AttributeEditorHarness.Operator(), permission, maxLevel);

    private static string Text(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) ? value.GetString() ?? "" : "";

    private static string ReRead(LocalAd.User user) => $"Get-ADUser|{user.Dn}|";

    private static string Write(LocalAd.User user) => $"Set-ADUser|{user.Guid}";

    /// <summary>
    /// The one record a refused re-check leaves on a forward save: the editor's refusal record, saying what refused -
    /// the caller's permission unless told otherwise - that nothing was attempted, and that it was found at the re-check.
    /// </summary>
    private static void AssertRefusedForAuthorization(JsonElement record, LocalAd.User user, string shown, string refusedAt = "Authorization")
    {
        AssertRefused(record, user, shown, refusedAt);
        Assert.True(record.GetProperty("foundAtRecheck").GetBoolean());
    }

    /// <summary>The editor's refusal record: what refused, that nothing was attempted, and what the operator was shown.</summary>
    private static void AssertRefused(JsonElement record, LocalAd.User user, string shown, string refusedAt)
    {
        Assert.Equal("ADAttributeEdit_Refused", Text(record, "action"));
        Assert.Equal("ADAttributeEditor", Text(record, "category"));
        Assert.Equal("Failed", Text(record, "result"));
        Assert.Equal(refusedAt, Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(shown, Text(record, "error"));
        Assert.Equal(user.Upn, Text(record, "target"));
        Assert.Equal(Ticket, Text(record, "ticket"));
    }

    /// <summary>The one notice of a refusal the save announces: failed, in the words the operator was shown.</summary>
    private void AssertAnnouncedAsRefused(string shown)
    {
        var notice = Assert.Single(_h.Notices);
        Assert.False(notice.Success);
        Assert.Equal(shown, notice.Error);
    }

    // ---- the forward save ----------------------------------------------------------------------

    [Fact]
    public async Task PermissionWithdrawnWhileTheSavePrepared_SendsNoWrite_RecordsTheRefusal_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex();
        WithdrawThePermissionDuringTheReRead();

        var result = await SaveTitle(alex, Permission());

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

        var result = await SaveTitle(alex, Permission());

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

    // The account is renamed and another account given its old name after the re-read verified it and before the write
    // is sent. The write names the account it verified, not the name it had.
    [Fact]
    public async Task TheAccountRenamedAndAnotherGivenItsOldNameBeforeTheWrite_TheOtherAccountIsNotWritten()
    {
        var alex = _h.Ad.AddAlex();
        var oldDn = alex.Dn;
        LocalAd.User? other = null;
        _atTheAsk = () =>
        {
            alex.Dn = "CN=Alex Morgan-Renamed,OU=Staff,DC=example,DC=test";
            other = _h.Ad.Add("sam.other@example.test", oldDn, "Alex Morgan", ("title", "Engineer"), ("department", "IT"));
        };

        var result = await SaveTitle(alex, Permission());

        Assert.NotNull(other);
        Assert.Equal("Engineer", other.Attributes["title"]);
        Assert.Equal(alex.Guid.ToString(), Assert.Single(_h.Ad.Sets).Identity);
        Assert.DoesNotContain($"Set-ADUser|{oldDn}", _h.Ad.Calls);
        Assert.True(result.Success, result.Error);
        Assert.Equal("Lead Analyst", alex.Attributes["title"]);
    }

    [Fact]
    public async Task ASaveHandedNoRecheck_Refuses_SendsNoWrite_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex();

        var result = await SaveTitle(alex, permission: null);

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

        var result = await SaveTitle(alex, WriteAuthorityStandIn.Permission(
            _ => throw new InvalidOperationException("the section access store could not be read")));

        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Error);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, AuthorizationRecheck.UnreadableNothingWritten);
        Assert.Empty(_h.Notices);
    }

    [Fact]
    public async Task ARecheckThatDoesNotAnswer_IsRefusedAtItsBound_AndSendsNoWrite()
    {
        // The save asks holding a directory throttle slot and an open session: a check that stalls - here a read
        // that blocks before the ask ever yields - is refused at the bound, not waited on.
        var alex = _h.Ad.AddAlex();
        using var letGo = new ManualResetEventSlim();
        var stalled = WriteAuthorityStandIn
            .Permission(_ =>
            {
                letGo.Wait(TimeSpan.FromSeconds(20));
                return true;
            })
            .WithBound(TimeSpan.FromMilliseconds(300));

        var saving = SaveTitle(alex, stalled);
        var settled = await Task.WhenAny(saving, Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        Assert.Same(saving, settled);
        var result = await saving;
        letGo.Set();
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

        var result = await SaveTitle(alex, Permission());

        Assert.True(result.Success, result.Error);
        Assert.Empty(_h.Ad.Sets);
        Assert.Empty(_asks);
    }

    // ---- what the write was allowed on, asked again of the operator as they are now ------------

    // The level the operator held when the save began let it through; the level they hold when the write is about to
    // be sent does not. The module permission is still held, so only a re-check that asks the level again refuses.
    // It is the level refusal, and is recorded and announced as one: by what refused, with the field that says it was
    // found at the re-check.
    [Fact]
    public async Task LevelWithdrawnWhileTheSavePrepared_SendsNoWrite_AndIsRecordedAndAnnouncedAsTheLevelRefusalItIs()
    {
        var alex = _h.Ad.AddAlex();
        DuringTheReRead(() => _levelNow = 0);

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, Permission(), maxLevel: 1);

        const string refused = "Access denied: you do not have permission to edit title.";
        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(refused, result.Error);
        Assert.True(result.ReauthorizationRefused);
        Assert.Single(_asks);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, refused, refusedAt: "LevelCheck");
        AssertAnnouncedAsRefused(refused);
    }

    // The same refusal found by the save's first check: the same record and the same notice, without that field.
    [Fact]
    public async Task ALevelRefusalFoundWhenTheSaveBegins_IsRecordedAndAnnouncedTheSameWay_WithoutTheRecheckField()
    {
        var alex = _h.Ad.AddAlex();

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, Permission(), maxLevel: 0);

        const string refused = "Access denied: you do not have permission to edit title.";
        Assert.Equal(refused, result.Error);
        Assert.False(result.ReauthorizationRefused);
        Assert.Empty(_asks);
        var record = Assert.Single(_h.AuditEvents());
        AssertRefused(record, alex, refused, refusedAt: "LevelCheck");
        Assert.False(record.TryGetProperty("foundAtRecheck", out _));
        AssertAnnouncedAsRefused(refused);
    }

    // ---- the levels themselves, as the allowlist holds them when the write is due ----------------

    /// <summary>The allowlist as the harness seeds it, with Job Title at <paramref name="titleLevel"/> - or taken off it.</summary>
    private void EditTheAllowlist(int? titleLevel, bool titleMayBeCleared = true)
    {
        var rows = new List<ExchangeAdminWeb.Services.Storage.AttributeRow>
        {
            new("department", "Department", "String", null, false, true, null, null, 1),
            new("extensionAttribute5", "Cost Centre", "String", null, false, true, null, null, 2),
        };
        if (titleLevel is { } level)
            rows.Add(new("title", "Job Title", "String", null, false, titleMayBeCleared, null, null, level));
        _h.Allowlist.SaveAllowlist(rows);
    }

    // Both of a row's rules change while the save prepares: an administrator lowers Job Title from level 3 to level 1
    // and forbids clearing it, and the operator keeps only level 1. The level alone now allows the write; the row as it
    // stands forbids what the write would do, and the write is held to the row as it stands.
    [Fact]
    public async Task ARowsLevelAndClearRuleChangedWhileTheSavePrepared_SendsNoClear_AndIsTheValidationRefusal()
    {
        var alex = _h.Ad.AddAlex();
        EditTheAllowlist(titleLevel: 3);
        _levelNow = 3;
        DuringTheReRead(() =>
        {
            EditTheAllowlist(titleLevel: 1, titleMayBeCleared: false);
            _levelNow = 1;
        });

        var result = await Save(alex, new() { ["title"] = "" }, Permission(), maxLevel: 3);

        const string refused = "Attribute 'Job Title' cannot be cleared.";
        Assert.Empty(_h.Ad.Sets);
        Assert.Equal(refused, result.Error);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, refused, refusedAt: "Validation");
        AssertAnnouncedAsRefused(refused);
    }

    // A value rule changed the same way: a maximum length set while the save prepared is applied to the value the
    // write would send.
    [Fact]
    public async Task AMaximumLengthSetWhileTheSavePrepared_SendsNoWrite_AndIsTheValidationRefusal()
    {
        var alex = _h.Ad.AddAlex();
        _levelNow = 1;
        DuringTheReRead(() => _h.Allowlist.SaveAllowlist(
        [
            new("title", "Job Title", "String", null, false, true, 4, null, 1),
            new("department", "Department", "String", null, false, true, null, null, 1),
        ]));

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, Permission(), maxLevel: 1);

        const string refused = "Attribute 'Job Title' exceeds maximum length of 4.";
        Assert.Empty(_h.Ad.Sets);
        Assert.Equal(refused, result.Error);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, refused, refusedAt: "Validation");
    }

    // The operator's level has not changed; the attribute's has. An administrator raises Job Title to level 2 while the
    // save prepares: the level this write is held to is the one the allowlist gives the attribute when it is due,
    // not the one the save read when it began.
    [Fact]
    public async Task AnAttributesLevelRaisedWhileTheSavePrepared_SendsNoWrite_AndIsTheLevelRefusal()
    {
        var alex = _h.Ad.AddAlex();
        _levelNow = 1;
        DuringTheReRead(() => EditTheAllowlist(titleLevel: 2));

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, Permission(), maxLevel: 1);

        const string refused = "Access denied: you do not have permission to edit title.";
        Assert.Empty(_h.Ad.Sets);
        Assert.Equal(refused, result.Error);
        Assert.True(result.ReauthorizationRefused);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, refused, refusedAt: "LevelCheck");
        AssertAnnouncedAsRefused(refused);
    }

    // Raised to a level the operator still holds: nothing refuses, and the write goes.
    [Fact]
    public async Task AnAttributesLevelStillWithinTheOperatorsWhenTheWriteIsDue_IsWritten()
    {
        var alex = _h.Ad.AddAlex();
        _levelNow = 2;
        DuringTheReRead(() => EditTheAllowlist(titleLevel: 2));

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, Permission(), maxLevel: 2);

        Assert.True(result.Success, result.Error);
        Assert.Equal("Lead Analyst", Assert.Single(_h.Ad.Sets).Replace["title"]);
    }

    // Taken off the allowlist while the save prepared: the attribute is no longer editable at any level, and the write
    // is refused in the words the save uses for it when it begins.
    [Fact]
    public async Task AnAttributeTakenOffTheAllowlistWhileTheSavePrepared_SendsNoWrite_AndIsRefusedAsNotEditable()
    {
        var alex = _h.Ad.AddAlex();
        _levelNow = 1;
        DuringTheReRead(() => EditTheAllowlist(titleLevel: null));

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, Permission(), maxLevel: 1);

        const string refused = "Attribute 'title' is not in the allowlist.";
        Assert.Empty(_h.Ad.Sets);
        Assert.Equal(refused, result.Error);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, refused, refusedAt: "Validation");
        AssertAnnouncedAsRefused(refused);
    }

    // An allowlist that can no longer be read says nothing of any level: refused, as a save that begins with one is.
    [Fact]
    public async Task AnAllowlistThatCannotBeReadWhenTheWriteIsDue_SendsNoWrite()
    {
        var alex = _h.Ad.AddAlex();
        _levelNow = 1;
        // Once: the re-read asks for the object more than once, and the row that corrupts the store goes in once.
        var corrupted = false;
        DuringTheReRead(() =>
        {
            if (corrupted)
                return;

            corrupted = true;
            _h.CorruptAllowlist();
        });

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, Permission(), maxLevel: 1);

        const string refused = "Attribute allowlist configuration is corrupt.";
        Assert.Empty(_h.Ad.Sets);
        Assert.Equal(refused, result.Error);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, refused, refusedAt: "AllowlistConfig");
        AssertAnnouncedAsRefused(refused);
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

        var result = await Save(alex, new() { ["title"] = "Lead Analyst", ["extensionAttribute5"] = costCentre }, Permission(), maxLevel: 2);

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
    // asked again of the operator as they are when the write is about to be sent. A grant gone by then is the
    // protected account's refusal, recorded and announced as one.
    [Fact]
    public async Task ServicerGrantNoLongerHeldWhenTheWriteIsDue_SendsNoWrite_AndIsRecordedAndAnnouncedAsTheProtectedRefusalItIs()
    {
        var alex = _h.Ad.AddAlex();
        var servicer = AProtectedAccountServicedBy(AttributeEditorHarness.ServicerSid);
        // The grant is withdrawn the way it is in production: an administrator empties the module's servicer entry
        // while the save prepares. The operator is who they were, in the groups they were in, holding every policy
        // they held - only an ask that decides the grant again refuses.
        DuringTheReRead(() => _h.SetServicers());

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, Permission(), actingUser: servicer);

        const string refused = "Target is a protected principal and cannot be modified.";
        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(refused, result.Error);
        Assert.True(result.ReauthorizationRefused);
        AssertRefusedForAuthorization(Assert.Single(_h.AuditEvents()), alex, refused, refusedAt: "ProtectedPrincipalCheck");
        AssertAnnouncedAsRefused(refused);
    }

    // The same refusal found by the save's first check: the same record and the same notice, without that field.
    [Fact]
    public async Task AProtectedAccountRefusedWhenTheSaveBegins_IsRecordedAndAnnouncedTheSameWay_WithoutTheRecheckField()
    {
        var alex = _h.Ad.AddAlex();
        _h.Protection.Decide = _ => ProtectedPrincipalResult.Protected("protected for test", "User: alex.morgan@example.test");

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, Permission());

        const string refused = "Target is a protected principal and cannot be modified.";
        Assert.Equal(refused, result.Error);
        Assert.False(result.ReauthorizationRefused);
        var record = Assert.Single(_h.AuditEvents());
        AssertRefused(record, alex, refused, refusedAt: "ProtectedPrincipalCheck");
        Assert.False(record.TryGetProperty("foundAtRecheck", out _));
        AssertAnnouncedAsRefused(refused);
    }

    [Fact]
    public async Task ServicerGrantStillHeldWhenTheWriteIsDue_IsWritten_AndTheRecordNamesTheGrant()
    {
        var alex = _h.Ad.AddAlex();
        _h.Protection.Decide = _ => ProtectedPrincipalResult.Protected("protected for test", "User: alex.morgan@example.test");
        _h.GrantServicer();
        _operatorNow = AttributeEditorHarness.Operator(AttributeEditorHarness.ServicerSid);

        var result = await Save(alex, new() { ["title"] = "Lead Analyst" }, Permission(),
            actingUser: AttributeEditorHarness.Operator(AttributeEditorHarness.ServicerSid));

        Assert.True(result.Success, result.Error);
        Assert.Single(_h.Ad.Sets);
        Assert.Contains(AttributeEditorHarness.ServicerSid,
            Text(Assert.Single(_h.AuditEvents()), ProtectedPrincipalServicing.AuditKey), StringComparison.Ordinal);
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

    private Task<UndoResult> UndoTheTitle(LocalAd.User user, WritePermission? permission,
        System.Security.Claims.ClaimsPrincipal? actingUser = null) =>
        _h.CreateUndoService().ExecuteUndoAsync(
            AttributeEditorHarness.ForwardEdit(user, "title", from: "Analyst", to: "Lead Analyst"),
            Actor, Ip, Ticket, actingUser ?? AttributeEditorHarness.Operator(), permission);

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
    /// The undo's own refused record, for a refusal at its save's re-check: nothing reached the directory, and the
    /// record says what refused and that it was found at the re-check. Where that was the caller's permission or the
    /// module's kill switch it is the one record of the refusal, announced to nobody. Where the save itself refused -
    /// the level, a protected account - the save's own record stands beside it and the save announces it, as it does
    /// when its first check refuses a reversal.
    /// </summary>
    private JsonElement AssertTheUndoWasRefusedAtItsRecheck(
        LocalAd.User user, UndoResult result, string shown, string refusedAt = "Authorization", bool byTheSaveItself = false)
    {
        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(shown, result.Error);
        Assert.Equal("Lead Analyst", user.Attributes["title"]);

        var records = _h.AuditEvents();
        var undo = Assert.Single(records, r => Text(r, "action") == "ADAttributeEditor_Undo");
        Assert.Equal("Failed", Text(undo, "result"));
        Assert.Equal(refusedAt, Text(undo, "refusedAt"));
        Assert.False(undo.GetProperty("mutationAttempted").GetBoolean());
        Assert.True(undo.GetProperty("foundAtRecheck").GetBoolean());
        Assert.Equal(shown, Text(undo, "error"));

        if (byTheSaveItself)
        {
            Assert.Equal(2, records.Count);
            AssertRefusedForAuthorization(records.Single(r => Text(r, "action") == "ADAttributeEdit_Refused"), user, shown, refusedAt);
            var notice = Assert.Single(_h.Notices);
            Assert.Equal("ADAttributeEditor_Undo", notice.Action);
            Assert.False(notice.Success);
        }
        else
        {
            Assert.Single(records);
            Assert.Empty(_h.Notices);
        }

        return undo;
    }

    // Everything the undo was allowed on is asked again before its write. The level the operator held when the undo
    // began let the reversal through; the level they hold when the write is due does not. It is the level refusal:
    // recorded as one by the save and by the undo, and announced as the save announces a reversal it refuses.
    [Fact]
    public async Task AnUndoWhoseLevelIsWithdrawnWhileItPrepared_SendsNoWrite_AndIsRecordedAndAnnouncedAsTheLevelRefusalItIs()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        WhileTheUndosSavePrepares(() => _levelNow = 0);

        var result = await UndoTheTitle(alex, Permission());

        AssertTheUndoWasRefusedAtItsRecheck(alex, result, "Access denied: you do not have permission to edit title.",
            refusedAt: "LevelCheck", byTheSaveItself: true);
        Assert.Single(_asks);

        // Nothing was put back, and the notice does not say otherwise: what was asked for is "Requested".
        var notice = Assert.Single(_h.Notices);
        Assert.Equal("title", notice.Details["Requested"]);
        Assert.Equal("None - no attribute was confirmed put back", notice.Details["Reverted"]);
    }

    // The module's kill switch, thrown while the undo prepared: the reversal is the module's write, and is not sent.
    // Recorded as the kill switch's refusal is when the undo begins, and announced to nobody, as that one is.
    [Fact]
    public async Task AnUndoWhoseModuleIsSwitchedOffWhileItPrepared_SendsNoWrite_IsRecordedAsTheKillSwitchsRefusal_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        WhileTheUndosSavePrepares(() => _h.SwitchTheModule(on: false));

        var result = await UndoTheTitle(alex, Permission());

        AssertTheUndoWasRefusedAtItsRecheck(alex, result, "ADAttributeEditor module is not enabled.", refusedAt: "ModuleEnablement");
    }

    // A protected account's reversal needs the servicer grant, of the operator as they are when the write is due.
    [Fact]
    public async Task AnUndoWhoseServicerGrantIsNoLongerHeldWhenTheWriteIsDue_SendsNoWrite_AndIsRecordedAndAnnouncedAsTheProtectedRefusalItIs()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        var servicer = AProtectedAccountServicedBy(AttributeEditorHarness.ServicerSid);
        // Withdrawn as it is in production: the module's servicer entry is emptied while the undo prepares, and the
        // operator is unchanged.
        WhileTheUndosSavePrepares(() => _h.SetServicers());

        var result = await UndoTheTitle(alex, Permission(), actingUser: servicer);

        AssertTheUndoWasRefusedAtItsRecheck(alex, result, "Target is a protected principal and cannot be modified.",
            refusedAt: "ProtectedPrincipalCheck", byTheSaveItself: true);
    }

    // ---- the servicer note on the undo's own record ------------------------------------------------

    /// <summary>
    /// The account is protected, the module's servicer entry names <paramref name="servicers"/>, and the operator -
    /// the one every ask reads - is in the module's access group and in the servicer group.
    /// </summary>
    private System.Security.Claims.ClaimsPrincipal AProtectedAccountServicedBy(params string[] servicers)
    {
        _h.Protection.Decide = _ => ProtectedPrincipalResult.Protected("protected for test", "User: alex.morgan@example.test");
        _h.SetServicers(servicers);
        return _operatorNow = AttributeEditorHarness.Operator(AttributeEditorHarness.OperatorSid, AttributeEditorHarness.ServicerSid);
    }

    // A refused undo wrote nothing under any grant, so its record names none. The operator may still service the
    // account; what refuses is the module's kill switch, thrown while the undo prepared.
    [Fact]
    public async Task AnUndoRefusedAtItsRecheck_CarriesNoServicerNote_ThoughTheOperatorMayStillServiceTheAccount()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        var servicer = AProtectedAccountServicedBy(AttributeEditorHarness.ServicerSid);
        WhileTheUndosSavePrepares(() => _h.SwitchTheModule(on: false));

        var result = await UndoTheTitle(alex, Permission(), actingUser: servicer);

        var undo = AssertTheUndoWasRefusedAtItsRecheck(alex, result, "ADAttributeEditor module is not enabled.", refusedAt: "ModuleEnablement");
        Assert.False(undo.TryGetProperty(ProtectedPrincipalServicing.AuditKey, out _));
    }

    // The servicer entry changed while the undo prepared, to another group the operator is in: the reversal is still
    // permitted, and its record names the grant that held when it was written, not the one that held at the click.
    [Fact]
    public async Task AnUndoWhoseServicerEntryChangedWhileItPrepared_IsWritten_AndItsRecordNamesTheGrantOfTheLastAsk()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        var servicer = AProtectedAccountServicedBy(AttributeEditorHarness.ServicerSid);
        WhileTheUndosSavePrepares(() => _h.SetServicers(AttributeEditorHarness.OperatorSid));

        var result = await UndoTheTitle(alex, Permission(), actingUser: servicer);

        Assert.True(result.Success, result.Error);
        Assert.Equal("Analyst", Assert.Single(_h.Ad.Sets).Replace["title"]);
        var records = _h.AuditEvents();
        var undo = records.Single(r => Text(r, "action") == "ADAttributeEditor_Undo");
        Assert.EndsWith($"authorised by {AttributeEditorHarness.OperatorSid}",
            Text(undo, ProtectedPrincipalServicing.AuditKey), StringComparison.Ordinal);

        // The save's own record of the write names the same grant.
        var update = records.Single(r => Text(r, "action") == "ADAttributeEditor_Update");
        Assert.Equal(Text(undo, ProtectedPrincipalServicing.AuditKey), Text(update, ProtectedPrincipalServicing.AuditKey));
    }

    // An ask that cannot be made is not an answer.
    [Fact]
    public async Task AnUndoWhoseRecheckCannotBeMade_IsRefused_AndSendsNoWrite()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");

        var result = await UndoTheTitle(alex, WriteAuthorityStandIn.Permission(
            _ => throw new InvalidOperationException("the section access store could not be read")));

        AssertTheUndoWasRefusedAtItsRecheck(alex, result, AuthorizationRecheck.UnreadableNothingWritten);
    }

    [Fact]
    public async Task AnUndoWhosePermissionIsWithdrawnWhileItPrepared_SendsNoWrite_IsRecordedRefused_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        WhileTheUndosSavePrepares(() => _permitted = false);

        var result = await UndoTheTitle(alex, Permission());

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
            edit, Actor, Ip, Ticket, AttributeEditorHarness.Operator(), Permission());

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

        var result = await UndoTheTitle(alex, Permission());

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

        var result = await UndoTheTitle(alex, permission: null);

        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Error);
        var undo = _h.AuditEvents().Single(r => Text(r, "action") == "ADAttributeEditor_Undo");
        Assert.Equal("Authorization", Text(undo, "refusedAt"));
        Assert.Empty(_h.Notices);
    }
}
