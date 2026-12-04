using System.Management.Automation;
using System.Text.Json;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Sweep-f item 27. An attribute-editor save is judged done by its read-back, and the read-back no longer rests on
/// unprobed assumptions: the re-read, the write and the read-back are pinned to one domain controller (the DC that
/// answered the domain's RootDSE, discovered at runtime), and each value is compared in the syntax the schema of that
/// DC gives the attribute - a Boolean or an integer by value from whatever CLR type comes back, a string included, a
/// DN-syntax attribute by DN whatever its name. A real difference still fails closed, with no Undo and a failure notice.
/// </summary>
public sealed class ADAttributeEditorPinAndSyntaxTests : IDisposable
{
    private const string Flag = "msExchHideFromAddressLists";
    private const string DisplayType = "msExchRecipientDisplayType";
    private const string Forward = "altRecipient";
    private const string Target = "CN=Sam Rivera,OU=Staff,DC=example,DC=test";
    private const string TargetAsTyped = "cn=sam rivera, ou=staff, dc=example, dc=test";

    private readonly AttributeEditorHarness _h = new();

    public ADAttributeEditorPinAndSyntaxTests()
    {
        _h.Allowlist.SaveAllowlist(
        [
            new AttributeRow("title", "Job Title", "String", null, false, true, null, null, 1),
            new AttributeRow("employeeNumber", "Employee Number", "String", null, false, true, null, null, 1),
            new AttributeRow(Flag, "Hidden From Address Lists", "String", null, false, true, null, null, 1),
            new AttributeRow(DisplayType, "Recipient Display Type", "String", null, false, true, null, null, 1),
            new AttributeRow(Forward, "Forward To", "String", null, false, true, null, null, 1),
        ]);
        _h.Service.InvalidateAllowlistCache();
        _h.Ad.Schema["title"] = "2.5.5.12";
        _h.Ad.Schema["employeeNumber"] = "2.5.5.12";
        _h.Ad.Schema[Flag] = "2.5.5.8";
        _h.Ad.Schema[DisplayType] = "2.5.5.9";
        _h.Ad.Schema[Forward] = "2.5.5.1";
    }

    public void Dispose() => _h.Dispose();

    private LocalAd.User AddJordan() =>
        _h.Ad.Add("jordan.blake@example.test", "CN=Jordan Blake,OU=Staff,DC=example,DC=test", "Jordan Blake",
            ("title", "Analyst"), ("employeeNumber", "007"), (Flag, "FALSE"), (DisplayType, "1073741824"), (Forward, null));

    private Task<AttributeSaveResult> Save(LocalAd.User user, Dictionary<string, string?> values) =>
        _h.Service.SaveAsync(AttributeEditorHarness.PrincipalFor(user), values, "EXAMPLE\\operator", "10.0.0.5", "CHG0100",
            AttributeEditorHarness.Operator(), AttributeEditorHarness.StillAuthorized, null);

    private static string Text(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) ? value.GetString() ?? "" : "";

    /// <summary>The module hands every value back as its text: a Boolean as "TRUE", an integer as its digits.</summary>
    private static object? AsText(string name, string? stored) => stored is null ? null : stored.ToUpperInvariant();

    // ---- the pin -------------------------------------------------------------------------------

    [Fact]
    public async Task TheChain_IsPinnedToTheDcThatAnsweredTheRootDse_SoALaggingDomainCannotFailALandedSave()
    {
        // A domain name may reach any DC; only the pin keeps the read-back on the DC the write went to.
        var jordan = AddJordan();
        _h.Ad.ReplicaLag = true;
        _h.Ad.DomainNameReachesAnyDc = true;

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.True(result.Success, result.Error);
        // rev-d1: a writable DC of the DN's domain is located first, and its own RootDSE read.
        Assert.Equal(["example.test"], _h.Ad.Discoveries);
        Assert.Equal(["dc01.example.test"], _h.Ad.RootDseServers);
        Assert.Equal(["dc01.example.test", "dc01.example.test"], _h.Ad.Reads.Select(r => r.Server));
        Assert.Equal("dc01.example.test", Assert.Single(_h.Ad.Sets).Server);
        Assert.All(_h.Ad.SchemaReads, read => Assert.Equal("dc01.example.test", read.Server));
    }

    [Fact]
    public async Task TheChain_IsPinnedToAWritableDc_NotTheReadOnlyOneTheDomainNameAnswersFrom()
    {
        // rev-d1. The domain's name is answered by a read-only DC: its RootDSE and reads succeed, and every write is refused.
        // The chain goes to the writable DC the locator names instead, and the save lands and is confirmed.
        var jordan = AddJordan();
        _h.Ad.ReadOnlyDcs.Add("rodc01.example.test");
        _h.Ad.RootDseHost = server => server == "example.test" ? "rodc01.example.test" : server;
        _h.Ad.WritableHost = _ => "dc02.example.test";

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.True(result.Success, result.Error);
        Assert.Equal(["dc02.example.test"], _h.Ad.RootDseServers);
        Assert.Equal("dc02.example.test", Assert.Single(_h.Ad.Sets).Server);
        Assert.All(_h.Ad.Reads, read => Assert.Equal("dc02.example.test", read.Server));
    }

    [Fact]
    public async Task NoWritableDcLocated_RefusesTheSave_WithNothingReadAgainOrWritten_AndRecordsIt()
    {
        // The locator cannot be answered: the domain's name is never asked in a controller's place, so the save is
        // refused before the re-read - no RootDSE, no read, no write - and the refusal is recorded with nothing attempted.
        var jordan = AddJordan();
        _h.Ad.ReadOnlyDcs.Add("rodc01.example.test");
        _h.Ad.RootDseHost = server => server == "example.test" ? "rodc01.example.test" : server;
        _h.Ad.DiscoverFailure = "The specified domain either does not exist or could not be contacted";

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        var refusal = ADAttributeEditorService.NoWritableController(_h.Ad.DiscoverFailure);
        Assert.False(result.Success);
        Assert.Equal(refusal, result.Error);
        Assert.Null(result.AppliedChanges);
        Assert.Equal(["example.test"], _h.Ad.Discoveries);
        Assert.Empty(_h.Ad.RootDseServers);
        Assert.Empty(_h.Ad.Reads);
        Assert.Empty(_h.Ad.Sets);
        Assert.Empty(_h.Ad.SchemaReads);
        Assert.Equal("Analyst", jordan.Attributes["title"]);
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("ADAttributeEdit_Refused", Text(record, "action"));
        Assert.Equal("Failed", Text(record, "result"));
        Assert.Equal("DomainControllerLocation", Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(refusal, Text(record, "error"));
        var notice = Assert.Single(_h.Notices);
        Assert.False(notice.Success);
    }

    [Fact]
    public async Task AnUndoFromTheEventLog_WithNoWritableDcLocated_IsRefused_WithNothingWritten()
    {
        // The undo reaches the same save, so it is refused at the same step, the account left as it is.
        var jordan = AddJordan();
        jordan.Attributes["title"] = "Lead Analyst";
        _h.Ad.DiscoverFailure = "The specified domain either does not exist or could not be contacted";

        var result = await _h.CreateUndoService().ExecuteUndoAsync(
            AttributeEditorHarness.ForwardEdit(jordan, "title", from: "Analyst", to: "Lead Analyst"),
            "EXAMPLE\\operator", "10.0.0.5", "CHG0100", AttributeEditorHarness.Operator(), AttributeEditorHarness.StillAuthorizedToUndo);

        Assert.False(result.Success);
        Assert.Contains(ADAttributeEditorService.NoWritableController(_h.Ad.DiscoverFailure), result.Error, StringComparison.Ordinal);
        Assert.Empty(_h.Ad.Sets);
        Assert.Empty(_h.Ad.RootDseServers);
        Assert.Equal("Lead Analyst", jordan.Attributes["title"]);
        var refused = Assert.Single(_h.AuditEvents(), r => Text(r, "action") == "ADAttributeEdit_Refused");
        Assert.Equal("DomainControllerLocation", Text(refused, "refusedAt"));
        Assert.False(refused.GetProperty("mutationAttempted").GetBoolean());
        var undo = Assert.Single(_h.AuditEvents(), r => Text(r, "action") == "ADAttributeEditor_Undo");
        Assert.Equal("Failed", Text(undo, "result"));
        Assert.Equal("DomainControllerLocation", Text(undo, "refusedAt"));
        Assert.False(undo.GetProperty("mutationAttempted").GetBoolean());
        Assert.DoesNotContain("not read again", result.Error, StringComparison.Ordinal);
    }

    private Task<UndoResult> UndoTheTitle(LocalAd.User user) =>
        _h.CreateUndoService().ExecuteUndoAsync(
            AttributeEditorHarness.ForwardEdit(user, "title", from: "Analyst", to: "Lead Analyst"),
            "EXAMPLE\\operator", "10.0.0.5", "CHG0100", AttributeEditorHarness.Operator(), AttributeEditorHarness.StillAuthorizedToUndo);

    [Theory]
    [InlineData("Analyst")]
    [InlineData("Director")]
    public async Task AnUndo_WhoseControllerDoesNotHoldTheValueTheChangeLeft_IsRefused_NothingWritten_AndTheEditStaysUndoable(string held)
    {
        // The look-up (no server) finds the forward edit's value; the controller the reversal would be written to holds
        // the old value (the edit has not reached it) or a third, newer one. Neither is "nothing to change".
        var jordan = AddJordan();
        jordan.Attributes["title"] = "Lead Analyst";
        _h.Ad.PinnedReadHolds["title"] = held;

        var result = await UndoTheTitle(jordan);

        var refusal = ADAttributeEditorService.NotAsExpectedOn("dc01.example.test", "title", "Lead Analyst", held);
        Assert.False(result.Success);
        Assert.Contains(refusal, result.Error, StringComparison.Ordinal);
        Assert.Empty(_h.Ad.Sets);
        Assert.Equal("Lead Analyst", jordan.Attributes["title"]);
        var refused = Assert.Single(_h.AuditEvents(), r => Text(r, "action") == "ADAttributeEdit_Refused");
        Assert.Equal(ADAttributeEditorService.ExpectedValueStep, Text(refused, "refusedAt"));
        var undo = Assert.Single(_h.AuditEvents(), r => Text(r, "action") == "ADAttributeEditor_Undo");
        Assert.Equal("Failed", Text(undo, "result"));
        Assert.Equal(ADAttributeEditorService.ExpectedValueStep, Text(undo, "refusedAt"));
        Assert.False(undo.GetProperty("mutationAttempted").GetBoolean());
    }

    [Fact]
    public async Task AnUndo_WhoseControllerHoldsTheValueTheChangeLeft_IsWrittenThere_AndConfirmed()
    {
        var jordan = AddJordan();
        jordan.Attributes["title"] = "Lead Analyst";
        _h.Ad.PinnedReadHolds["title"] = "Lead Analyst";

        var result = await UndoTheTitle(jordan);

        Assert.True(result.Success, result.Error);
        var set = Assert.Single(_h.Ad.Sets);
        Assert.Equal("Analyst", set.Replace["title"]);
        Assert.Equal("dc01.example.test", set.Server);
        Assert.Equal("Analyst", jordan.Attributes["title"]);
        Assert.Equal("Success", Text(Assert.Single(_h.AuditEvents(), r => Text(r, "action") == "ADAttributeEditor_Undo"), "result"));
    }

    // ---- a write that ended in an error is read back --------------------------------------------------

    [Fact]
    public async Task AWriteWhoseReplyIsLost_ButReadsBackAsWritten_IsTheSuccessItIs_AndSaysHow()
    {
        var jordan = AddJordan();
        _h.Ad.SetAppliesThenFails = "The operation has timed out";

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        var note = ADAttributeEditorService.ConfirmedAfterWriteError("The operation has timed out");
        Assert.True(result.Success, result.Error);
        Assert.Equal(note, result.ConfirmedAfterError);
        Assert.Single(_h.Ad.Sets);
        Assert.Equal(["dc01.example.test", "dc01.example.test"], _h.Ad.Reads.Select(r => r.Server));
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
        Assert.Equal("Lead Analyst", Text(record, "new_title"));
        Assert.Equal(note, Text(record, "confirmedAfterError"));
        var notice = Assert.Single(_h.Notices);
        Assert.True(notice.Success);
        Assert.Equal(note, notice.Details["Note"]);
    }

    [Fact]
    public async Task AWriteThatReportsAnError_AndReadsBackUnchanged_IsFailed_WithWhatWasRead()
    {
        var jordan = AddJordan();
        _h.Ad.SetFailure = "Insufficient access rights to perform the operation";

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.False(result.Success);
        Assert.False(result.OutcomeUnknown);
        Assert.StartsWith("Insufficient access rights to perform the operation", result.Error, StringComparison.Ordinal);
        Assert.Contains("title (Job Title) is 'Analyst'", result.Error, StringComparison.Ordinal);
        Assert.Equal("dc01.example.test", _h.Ad.Reads[^1].Server);
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditEvents()), "result"));
        var notice = Assert.Single(_h.Notices);
        Assert.False(notice.Success);
        Assert.False(notice.OutcomeUnknown);
    }

    [Fact]
    public async Task AWriteWhoseReplyIsLost_AndCannotBeReadBack_IsNotConfirmed_FiledUndetermined_AndMailedSo()
    {
        var jordan = AddJordan();
        _h.Ad.SetAppliesThenFails = "The operation has timed out";
        _h.Ad.ReadBackFailure = "The server is not operational";

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.False(result.Success);
        Assert.True(result.OutcomeUnknown);
        Assert.StartsWith("Whether the change to jordan.blake@example.test was made is NOT CONFIRMED", result.Error, StringComparison.Ordinal);
        Assert.Contains("The server is not operational", result.Error, StringComparison.Ordinal);
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Undetermined", Text(record, "result"));
        Assert.False(record.TryGetProperty("new_title", out _));
        Assert.True(record.TryGetProperty("attempted_title", out _));
        var notice = Assert.Single(_h.Notices);
        Assert.False(notice.Success);
        Assert.True(notice.OutcomeUnknown);
        // In the trace, the write's own step and the record's operation both complete Undetermined, neither Failed nor Success.
        var trace = _h.TraceEvents();
        var writeStep = Assert.Single(trace, e => Text(e, "stage") == "AttributeWriteCompleted");
        foreach (var operationId in new[] { Text(writeStep, "operationId"), Text(record, "operationId") })
        {
            var completion = Assert.Single(trace, e => Text(e, "eventType") == "operation.complete" && Text(e, "operationId") == operationId);
            Assert.Equal("Undetermined", Text(completion, "result"));
        }
    }

    [Fact]
    public async Task AnOrdinarySave_IsNotCheckedAgainstExpectedValues()
    {
        // A save with no expected values goes on whatever the controller holds.
        var jordan = AddJordan();
        _h.Ad.PinnedReadHolds["title"] = "Director";

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.True(result.Success, result.Error);
        Assert.Single(_h.Ad.Sets);
    }

    [Fact]
    public async Task AnUndoWhoseReReadOnTheControllerIsUnusable_RecordsTheRefusalStepOnTheUndosOwnRow()
    {
        var jordan = AddJordan();
        jordan.Attributes["title"] = "Lead Analyst";
        _h.Ad.PreWriteReadCopies = 2;

        var result = await _h.CreateUndoService().ExecuteUndoAsync(
            AttributeEditorHarness.ForwardEdit(jordan, "title", from: "Analyst", to: "Lead Analyst"),
            "EXAMPLE\\operator", "10.0.0.5", "CHG0100", AttributeEditorHarness.Operator(), AttributeEditorHarness.StillAuthorizedToUndo);

        Assert.False(result.Success);
        Assert.Empty(_h.Ad.Sets);
        var undo = Assert.Single(_h.AuditEvents(), r => Text(r, "action") == "ADAttributeEditor_Undo");
        Assert.Equal(ADAttributeEditorService.ReReadStep, Text(undo, "refusedAt"));
        Assert.False(undo.GetProperty("mutationAttempted").GetBoolean());
    }

    // ---- the re-read before the write -------------------------------------------------------------

    private void AssertRefusedAtTheReRead(LocalAd.User user, AttributeSaveResult result, string why)
    {
        var refusal = ADAttributeEditorService.ReReadUnusable("dc01.example.test", why);
        Assert.False(result.Success);
        Assert.Equal(refusal, result.Error);
        Assert.Empty(_h.Ad.Sets);
        Assert.Equal("007", user.Attributes["employeeNumber"]);
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("ADAttributeEdit_Refused", Text(record, "action"));
        Assert.Equal(ADAttributeEditorService.ReReadStep, Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(refusal, Text(record, "error"));
    }

    [Fact]
    public async Task AReReadThatReportsAnErrorBesideAPartialRow_RefusesTheSave_SoARequestedClearIsNotDropped()
    {
        // The row leaves out the value to be cleared, beside an error: read as it came, the clear would be "no change".
        var jordan = AddJordan();
        _h.Ad.PreWriteReadError = "A referral was returned from the server";
        _h.Ad.PreWriteReadDrops.Add("employeeNumber");

        var result = await Save(jordan, new() { ["employeeNumber"] = null });

        AssertRefusedAtTheReRead(jordan, result, "A referral was returned from the server");
    }

    [Theory]
    [InlineData(0, "no object answered")]
    [InlineData(2, "2 objects answered")]
    public async Task AReReadThatAnswersOtherThanOneObject_RefusesTheSave_WithNothingWritten(int copies, string why)
    {
        var jordan = AddJordan();
        _h.Ad.PreWriteReadCopies = copies;

        var result = await Save(jordan, new() { ["employeeNumber"] = null });

        AssertRefusedAtTheReRead(jordan, result, why);
    }

    [Fact]
    public async Task ALocatorThatNamesNoDc_RefusesTheSave_WithNothingWritten()
    {
        var jordan = AddJordan();
        _h.Ad.WritableHost = _ => null;

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.False(result.Success);
        Assert.Equal(ADAttributeEditorService.NoWritableController("the locator named no domain controller"), result.Error);
        Assert.Empty(_h.Ad.Reads);
        Assert.Empty(_h.Ad.Sets);
        Assert.Equal("DomainControllerLocation", Text(Assert.Single(_h.AuditEvents()), "refusedAt"));
    }

    [Fact]
    public async Task ALocatedDcWhoseRootDseSaysReadOnly_RefusesTheSave_WithNothingWritten()
    {
        var jordan = AddJordan();
        _h.Ad.WritableHost = _ => "dc05.example.test";
        _h.Ad.ReadOnlyDcs.Add("dc05.example.test");
        _h.Ad.RootDseHost = server => server;

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.False(result.Success);
        Assert.Equal(ADAttributeEditorService.ReadOnlyController("dc05.example.test"), result.Error);
        Assert.Equal(["dc05.example.test"], _h.Ad.RootDseServers);
        Assert.Empty(_h.Ad.Reads);
        Assert.Empty(_h.Ad.Sets);
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("DomainControllerLocation", Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
    }

    [Fact]
    public async Task ALoggerThatThrowsOnTheReadOnlyWarning_DoesNotTurnTheRefusalIntoASave()
    {
        // The verdict is settled before its log line, and a log line that fails changes nothing.
        var jordan = AddJordan();
        _h.Ad.WritableHost = _ => "dc05.example.test";
        _h.Ad.ReadOnlyDcs.Add("dc05.example.test");
        _h.Ad.RootDseHost = server => server;
        _h.Logger.ThrowsOn = "reports itself read-only";

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.False(result.Success);
        Assert.Equal(ADAttributeEditorService.ReadOnlyController("dc05.example.test"), result.Error);
        Assert.Empty(_h.Ad.Reads);
        Assert.DoesNotContain(_h.Ad.Calls, call => call.StartsWith("Set-ADUser", StringComparison.Ordinal));
        Assert.Equal("DomainControllerLocation", Text(Assert.Single(_h.AuditEvents()), "refusedAt"));
    }

    [Fact]
    public async Task ARootDseThatNamesAnotherHost_RefusesTheSave_NamingBoth_WithNothingWritten()
    {
        // The locator names dc07; the RootDSE asked of that name is answered by dc08.
        var jordan = AddJordan();
        _h.Ad.WritableHost = _ => "dc07.example.test";
        _h.Ad.RootDseHost = _ => "dc08.example.test";

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        var refusal = ADAttributeEditorService.AnsweredByAnother("dc07.example.test", "dc08.example.test");
        Assert.False(result.Success);
        Assert.Equal(refusal, result.Error);
        Assert.Equal(["dc07.example.test"], _h.Ad.RootDseServers);
        Assert.Empty(_h.Ad.Reads);
        Assert.Empty(_h.Ad.Sets);
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("DomainControllerLocation", Text(record, "refusedAt"));
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(refusal, Text(record, "error"));
    }

    [Theory]
    [InlineData("DC07.EXAMPLE.TEST")]
    [InlineData("dc07.example.test.")]
    [InlineData("dc07")]
    public async Task ARootDseThatNamesTheLocatedHostInAnotherSpelling_IsTheSameController_AndTheSaveGoesOn(string answeredBy)
    {
        var jordan = AddJordan();
        _h.Ad.WritableHost = _ => "dc07.example.test";
        _h.Ad.RootDseHost = _ => answeredBy;

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.True(result.Success, result.Error);
        Assert.Equal("dc07.example.test", Assert.Single(_h.Ad.Sets).Server);
    }

    [Theory]
    [InlineData("dc07.example.test", "DC07.example.test.", true)]
    [InlineData("dc07", "dc07.example.test", true)]
    [InlineData("dc07.example.test", "dc07", true)]
    [InlineData("dc07.example.test", "dc07.other.test", false)]
    [InlineData("dc07", "dc070.example.test", false)]
    [InlineData("dc07.example", "dc07.example.test", false)]
    public void TwoHostNames_AreTheSameHost_OnlyAsDnsNames(string a, string b, bool same) =>
        Assert.Equal(same, ADAttributeEditorService.SameHost(a, b));

    [Theory]
    [InlineData("reports an error", "could not be read (The server is busy)")]
    [InlineData("answers nothing", "could not be read (0 objects answered)")]
    public async Task ARootDseThatReportsAnErrorOrAnswersNothing_KeepsTheSaveOnTheLocatedDc_AndWarnsTheSchemaIsSkipped(string how, string said)
    {
        var jordan = AddJordan();
        if (how == "reports an error")
            _h.Ad.RootDseReportsError = "The server is busy";
        else
            _h.Ad.RootDseAnswersNothing = true;

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.True(result.Success, result.Error);
        Assert.Equal("dc01.example.test", Assert.Single(_h.Ad.Sets).Server);
        Assert.Empty(_h.Ad.SchemaReads);
        Assert.Contains(_h.Logger.Warnings, w => w.Contains("dc01.example.test", StringComparison.Ordinal)
            && w.Contains(said, StringComparison.Ordinal) && w.Contains("schema comparison is skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASchemaReadThatReportsAnError_IsWarnedOf_NamingTheController()
    {
        var jordan = AddJordan();
        _h.Ad.SchemaReportsError = "The server is busy";

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.True(result.Success, result.Error);
        Assert.Contains(_h.Logger.Warnings, w => w.Contains("could not be read on dc01.example.test (The server is busy)", StringComparison.Ordinal)
            && w.Contains("schema comparison is skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EveryCallOfTheSave_CarriesTheOneLocatedDc_NeverTheDomainName()
    {
        // A controller the locator names that the domain's name would not reach: the re-read, the schema read, the write
        // and the read-back all name it, so a domain whose name reaches any DC cannot fail a landed save.
        var jordan = AddJordan();
        _h.Ad.ReplicaLag = true;
        _h.Ad.DomainNameReachesAnyDc = true;
        _h.Ad.WritableHost = domain => domain == "example.test" ? "dc07.example.test" : null;
        _h.Ad.RootDseHost = server => server;

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.True(result.Success, result.Error);
        Assert.Equal(["example.test"], _h.Ad.Discoveries);
        Assert.Equal(["dc07.example.test"], _h.Ad.RootDseServers);
        Assert.Equal(["dc07.example.test", "dc07.example.test"], _h.Ad.Reads.Select(r => r.Server));
        Assert.Equal("dc07.example.test", Assert.Single(_h.Ad.Sets).Server);
        Assert.NotEmpty(_h.Ad.SchemaReads);
        Assert.All(_h.Ad.SchemaReads, read => Assert.Equal("dc07.example.test", read.Server));
    }

    [Fact]
    public async Task ARootDseThatCannotBeRead_KeepsTheChainOnTheLocatedDc_AndTheSaveIsConfirmedThere()
    {
        // The RootDSE only gives the schema's context and the read-only test: without it the save stays pinned to the
        // writable controller the locator named, never moved to the domain name, and the schema is not read.
        var jordan = AddJordan();
        _h.Ad.ReplicaLag = true;
        _h.Ad.DomainNameReachesAnyDc = true;
        _h.Ad.RootDseFailure = "The server is not operational";

        var result = await Save(jordan, new() { ["title"] = "Lead Analyst" });

        Assert.True(result.Success, result.Error);
        Assert.Equal("dc01.example.test", Assert.Single(_h.Ad.Sets).Server);
        Assert.All(_h.Ad.Reads, read => Assert.Equal("dc01.example.test", read.Server));
        Assert.Empty(_h.Ad.SchemaReads);
        Assert.Contains(_h.Logger.Warnings, w => w.Contains("could not be read; the save stays pinned to it", StringComparison.Ordinal));
        var record = Assert.Single(_h.AuditEvents());
        Assert.Equal("Success", Text(record, "result"));
    }

    // ---- the syntax, from the schema -----------------------------------------------------------

    [Theory]
    [InlineData(Flag, "true", "TRUE")]
    [InlineData(DisplayType, "-2147483642", "-2147483642")]
    [InlineData(DisplayType, "6", "6")]
    public async Task ABooleanOrIntegerReadBackAsText_IsConfirmedByValue(string attribute, string written, string heldAsText)
    {
        var jordan = AddJordan();
        _h.Ad.ReadsAs = AsText;

        var result = await Save(jordan, new() { [attribute] = written });

        Assert.True(result.Success, result.Error);
        Assert.Equal(heldAsText, Assert.Single(result.AppliedChanges!).NewValue);
        Assert.Equal("Success", Text(Assert.Single(_h.AuditEvents()), "result"));
        Assert.True(Assert.Single(_h.Notices).Success);
    }

    [Fact]
    public async Task AnIntegerReadBackAsAnInt64_IsConfirmedByValue()
    {
        var jordan = AddJordan();
        _h.Ad.ReadsAs = (name, stored) => name == DisplayType && stored is not null ? long.Parse(stored, System.Globalization.CultureInfo.InvariantCulture) : stored;

        var result = await Save(jordan, new() { [DisplayType] = "7" });

        Assert.True(result.Success, result.Error);
    }

    [Theory]
    [InlineData(Flag, "true", "FALSE")]
    [InlineData(Flag, "true", "YES")]
    [InlineData(DisplayType, "6", "7")]
    [InlineData(DisplayType, "6", "6.0")]
    public async Task AValueThatParsesToAnotherFlagOrNumber_OrNotAtAll_StillFailsClosed(string attribute, string written, string held)
    {
        var jordan = AddJordan();
        _h.Ad.SetStoresAs = _ => held;
        _h.Ad.ReadsAs = AsText;

        var result = await Save(jordan, new() { [attribute] = written });

        Assert.False(result.Success);
        Assert.Null(result.AppliedChanges);
        Assert.Contains($"'{held}'", result.Error, StringComparison.Ordinal);
        Assert.Equal("Failed", Text(Assert.Single(_h.AuditEvents()), "result"));
        Assert.False(Assert.Single(_h.Notices).Success);
    }

    [Fact]
    public async Task ADnSyntaxAttributeOffTheNamedList_IsComparedByDn()
    {
        var jordan = AddJordan();
        _h.Ad.SetStoresAs = written => written is null ? null : Target;

        var result = await Save(jordan, new() { [Forward] = TargetAsTyped });

        Assert.True(result.Success, result.Error);
        Assert.Equal(Target, Assert.Single(result.AppliedChanges!).NewValue);
    }

    [Fact]
    public async Task AStringAttribute_IsNeverParsed_EvenWithTheSchemaRead()
    {
        // "7" written, "007" held: a Unicode-string attribute keeps its digits as text.
        var jordan = AddJordan();
        _h.Ad.SetStoresAs = _ => "007";

        var result = await Save(jordan, new() { ["employeeNumber"] = "7" });

        Assert.False(result.Success);
        Assert.Contains("'007'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASchemaThatCannotBeRead_FallsBackToTheValuesOwnTypes_LoudNeverFalse()
    {
        // Without the schema a Boolean read back as text is a string, and "TRUE" is not "true": unconfirmed, as before.
        var jordan = AddJordan();
        _h.Ad.ReadsAs = AsText;
        _h.Ad.SchemaFailure = "Access is denied";

        var result = await Save(jordan, new() { [Flag] = "true" });

        Assert.False(result.Success);
        Assert.Contains(_h.Logger.Warnings, w => w.Contains("schema syntax", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSchemaRead_AsksThePinnedDcsSchemaFor_EachProposedAttribute()
    {
        var jordan = AddJordan();

        await Save(jordan, new() { [Flag] = "true", [DisplayType] = "6" });

        var read = Assert.Single(_h.Ad.SchemaReads);
        Assert.Equal(_h.Ad.SchemaContext, read.SearchBase);
        Assert.Contains($"(lDAPDisplayName={Flag})", read.Filter, StringComparison.Ordinal);
        Assert.Contains($"(lDAPDisplayName={DisplayType})", read.Filter, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSchemaRead_EscapesAnAttributeNameThatHoldsFilterCharacters()
    {
        const string odd = @"x(y)*\z";
        _h.Allowlist.SaveAllowlist([new AttributeRow(odd, "Odd", "String", null, false, true, null, null, 1)]);
        _h.Service.InvalidateAllowlistCache();
        var user = _h.Ad.Add("odd.name@example.test", "CN=Odd Name,OU=Staff,DC=example,DC=test", "Odd Name", (odd, "before"));

        await Save(user, new() { [odd] = "after" });

        var read = Assert.Single(_h.Ad.SchemaReads);
        Assert.Equal(@"(|(lDAPDisplayName=x\28y\29\2a\5cz))", read.Filter);
    }

    [Theory]
    [InlineData("Boolean", "String", "Boolean")]
    [InlineData("Integer", "String", "Integer")]
    [InlineData("DistinguishedName", "Choice", "DistinguishedName")]
    [InlineData("Ordinal", "String", "PlainString")]
    [InlineData("Ordinal", "Legacy", "Ordinal")]
    public void TheSchemasSyntax_DecidesBeforeTheValuesType(
        string schema, string type, string expected)
    {
        // A System.Boolean read of a string attribute is still a string when the schema says so, and vice versa.
        Assert.Equal(Enum.Parse<ADAttributeEditorService.ReadBackSyntax>(expected),
            ADAttributeEditorService.SyntaxOf(type, "anything", true, Enum.Parse<ADAttributeEditorService.ReadBackSyntax>(schema)));
    }
}
