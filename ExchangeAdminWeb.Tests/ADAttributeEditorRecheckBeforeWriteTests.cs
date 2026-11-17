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

    public void Dispose() => _h.Dispose();

    /// <summary>The caller's re-check: it notes what the directory had been asked so far, and answers from the switch.</summary>
    private Task<string?> Recheck()
    {
        _asks.Add((_h.Ad.Calls, _h.Ad.SchemaReads.Count));
        return Task.FromResult(_permitted ? null : Denied);
    }

    /// <summary>The permission goes while the save prepares: as the object is re-read, after the domain controller is pinned.</summary>
    private void WithdrawThePermissionDuringTheReRead() =>
        _h.Ad.ReadsAs = (_, stored) =>
        {
            _permitted = false;
            return stored;
        };

    private Task<AttributeSaveResult> SaveTitle(LocalAd.User user, Func<Task<string?>>? reauthorize) =>
        _h.Service.SaveAsync(
            AttributeEditorHarness.PrincipalFor(user), new() { ["title"] = "Lead Analyst" }, Actor, Ip, Ticket,
            AttributeEditorHarness.Operator(), reauthorize);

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

        var result = await SaveTitle(alex, Recheck);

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

        var result = await SaveTitle(alex, Recheck);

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
        var never = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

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

        var result = await SaveTitle(alex, Recheck);

        Assert.True(result.Success, result.Error);
        Assert.Empty(_h.Ad.Sets);
        Assert.Empty(_asks);
    }

    // ---- the undo, which reaches the same save ---------------------------------------------------

    private Task<UndoResult> UndoTheTitle(LocalAd.User user, Func<Task<string?>>? reauthorize) =>
        _h.CreateUndoService().ExecuteUndoAsync(
            AttributeEditorHarness.ForwardEdit(user, "title", from: "Analyst", to: "Lead Analyst"),
            Actor, Ip, Ticket, AttributeEditorHarness.Operator(), reauthorize);

    [Fact]
    public async Task AnUndoWhosePermissionIsWithdrawnWhileItPrepared_SendsNoWrite_IsRecordedRefused_AndMailsNobody()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");
        // The pin is read by the save alone, so the permission goes after the undo's own lookup and protection check.
        var pin = _h.Ad.RootDseHost;
        _h.Ad.RootDseHost = server =>
        {
            _permitted = false;
            return pin(server);
        };

        var result = await UndoTheTitle(alex, Recheck);

        Assert.Empty(_h.Ad.Sets);
        Assert.False(result.Success);
        Assert.Equal(Denied, result.Error);
        Assert.Equal("Lead Analyst", alex.Attributes["title"]);

        var (calls, schemaReads) = Assert.Single(_asks);
        Assert.Contains(ReRead(alex), calls);
        Assert.Equal(1, schemaReads);

        // The save's refusal, and the undo's own refused record - the one the event log writes for its own
        // authorization refusal - which never marks the edit reversed.
        var records = _h.AuditEvents();
        Assert.Equal(2, records.Count);
        AssertRefusedForAuthorization(records.Single(r => Text(r, "action") == "ADAttributeEdit_Refused"), alex, Denied);
        var undo = records.Single(r => Text(r, "action") == "ADAttributeEditor_Undo");
        Assert.Equal("Failed", Text(undo, "result"));
        Assert.Equal("Authorization", Text(undo, "refusedAt"));
        Assert.False(undo.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(Denied, Text(undo, "error"));
        Assert.Equal("op-forward-1", Text(undo, "originalOperationId"));
        Assert.DoesNotContain("op-forward-1", ReversedOperations.From(
            records,
            e => e.TryGetProperty("originalOperationId", out var id) ? id.GetString() : null,
            e => e.TryGetProperty("result", out var outcome) ? outcome.GetString() : null));

        Assert.Empty(_h.Notices);
    }

    [Fact]
    public async Task AnUndoWhosePermissionHolds_IsAskedOnceTheObjectIsReRead_AndTheReversalGoes()
    {
        var alex = _h.Ad.AddAlex(title: "Lead Analyst");

        var result = await UndoTheTitle(alex, Recheck);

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
