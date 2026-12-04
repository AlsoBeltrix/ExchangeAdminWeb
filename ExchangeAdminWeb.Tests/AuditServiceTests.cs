using System.Text.Json;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

public class AuditServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AuditService _audit;
    private readonly OperationTraceService _trace;

    public AuditServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"audit_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        var config = CreateConfig(_tempDir);
        (_audit, _trace) = CreateAudit(config);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); }
        catch { }
    }

    private static IConfiguration CreateConfig(string logRoot, Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = logRoot,
            ["Audit:RotationPeriod"] = "daily"
        };

        if (extra != null)
        {
            foreach (var item in extra)
                settings[item.Key] = item.Value;
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
    }

    private static (AuditService Audit, OperationTraceService Trace) CreateAudit(IConfiguration config)
    {
        var log = new JsonlLogService(config, Substitute.For<ILogger<JsonlLogService>>());
        var trace = new OperationTraceService(config, log);
        return (new AuditService(log, trace), trace);
    }

    private string GetCurrentAuditLogPath()
    {
        var dir = Path.Combine(_tempDir, "ExchangeAdminWeb");
        var files = Directory.GetFiles(dir, "exchangeadmin_*.jsonl")
            .Where(f => !Path.GetFileNameWithoutExtension(f).EndsWith("_trace", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.Single(files);
        return files[0];
    }

    private string GetCurrentTraceLogPath()
    {
        var dir = Path.Combine(_tempDir, "ExchangeAdminWeb");
        var files = Directory.GetFiles(dir, "exchangeadmin_*_trace.jsonl");
        Assert.Single(files);
        return files[0];
    }

    private static JsonDocument[] ReadEvents(string path)
    {
        return File.ReadAllLines(path)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => JsonDocument.Parse(l))
            .ToArray();
    }

    private JsonDocument[] ReadAuditEvents() => ReadEvents(GetCurrentAuditLogPath())
        .Where(e => e.RootElement.TryGetProperty("eventType", out var type) && type.GetString() == "audit")
        .ToArray();

    private JsonDocument[] ReadOperationEvents() => ReadEvents(GetCurrentTraceLogPath())
        .Where(e => e.RootElement.TryGetProperty("eventType", out var type) && type.GetString()!.StartsWith("operation.", StringComparison.Ordinal))
        .ToArray();

    [Fact]
    public void LogMailboxPermission_CreatesJsonlFile()
    {
        _audit.LogMailboxPermission("admin", "10.0.0.1", "AddFullAccess", "target@co.com",
            "user@co.com", "FullAccess", true, "INC001");

        var events = ReadAuditEvents();
        Assert.Single(events);
        Assert.Equal(3, ReadOperationEvents().Length);
        Assert.NotEqual(GetCurrentAuditLogPath(), GetCurrentTraceLogPath());
    }

    [Fact]
    public void LogMailboxPermission_WritesCorrectFields()
    {
        _audit.LogMailboxPermission("DOMAIN\\admin", "192.168.1.1", "AddFullAccess",
            "target@co.com", "user@co.com", "FullAccess", true, "INC001", autoMapping: true);

        var events = ReadAuditEvents();
        var root = events[0].RootElement;
        Assert.Equal("audit", root.GetProperty("eventType").GetString());
        Assert.Equal("admin", root.GetProperty("user").GetString());
        Assert.Equal("192.168.1.1", root.GetProperty("ip").GetString());
        Assert.Equal("INC001", root.GetProperty("ticket").GetString());
        Assert.Equal("AddFullAccess", root.GetProperty("action").GetString());
        Assert.Equal("target@co.com", root.GetProperty("target").GetString());
        Assert.Equal("user@co.com", root.GetProperty("affectedUser").GetString());
        Assert.Equal("FullAccess", root.GetProperty("permissionType").GetString());
        Assert.Equal("MailboxPermission", root.GetProperty("category").GetString());
        Assert.Equal("Success", root.GetProperty("result").GetString());
        Assert.True(root.GetProperty("autoMapping").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("operationId").GetString()));
    }

    // Decision 2026-11-09: every audit row records its ticket sanitized - control and format characters removed, then
    // trimmed - whichever caller wrote it, and a ticket with nothing left is recorded as none.
    [Fact]
    public void TheTicketIsRecordedSanitized_OnEveryRowShape()
    {
        _audit.LogMailboxPermission("admin", "10.0.0.1", "AddFullAccess", "target@co.com",
            "user@co.com", "FullAccess", true, TicketPresenceTests.WithZeroWidthSpace("INC001"));
        _audit.LogModuleAction("admin", "10.0.0.1", "RevealRecoveryKey", "BitLockerRecovery", "PC-1",
            success: true, ticketNumber: " " + TicketPresenceTests.WithZeroWidthSpace("INC002") + " ");
        _audit.LogModuleAction("admin", "10.0.0.1", "RevealRecoveryKey", "BitLockerRecovery", "PC-2",
            success: true, ticketNumber: ((char)0x200B).ToString());

        var events = ReadAuditEvents();
        Assert.Equal(3, events.Length);
        Assert.Equal("INC001", events[0].RootElement.GetProperty("ticket").GetString());
        Assert.Equal("INC002", events[1].RootElement.GetProperty("ticket").GetString());
        Assert.False(events[2].RootElement.TryGetProperty("ticket", out var none) && none.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public void TheOperationTraceRecordsTheTicketSanitized()
    {
        using (var scope = _trace.BeginOperation(module: "M", action: "A", actor: "admin", ipAddress: "10.0.0.1",
            target: "t", ticket: TicketPresenceTests.WithZeroWidthSpace("INC003")))
        {
            scope.Complete(true, null);
        }

        var withTicket = ReadOperationEvents().Where(e => e.RootElement.TryGetProperty("ticket", out var t) && t.ValueKind == JsonValueKind.String).ToList();
        Assert.NotEmpty(withTicket);
        Assert.All(withTicket, e => Assert.Equal("INC003", e.RootElement.GetProperty("ticket").GetString()));
    }

    [Fact]
    public void LogMailboxPermission_FailedResult_ContainsErrorDetail()
    {
        _audit.LogMailboxPermission("admin", "10.0.0.1", "AddSendAs", "target@co.com",
            "user@co.com", "SendAs", false, "INC002", errorDetail: "Mailbox not found");

        var events = ReadAuditEvents();
        var root = events[0].RootElement;
        Assert.Equal("Failed", root.GetProperty("result").GetString());
        Assert.Equal("Mailbox not found", root.GetProperty("error").GetString());
    }

    [Fact]
    public void LogMailboxPermission_StripsDomainPrefix()
    {
        _audit.LogMailboxPermission(@"DOMAIN\jdoe", "10.0.0.1", "AddFullAccess",
            "target@co.com", "user@co.com", "FullAccess", true, "INC001");

        var events = ReadAuditEvents();
        var root = events[0].RootElement;
        Assert.Equal("jdoe", root.GetProperty("user").GetString());
    }

    [Fact]
    public void LogMailboxPermission_SuccessOmitsErrorField()
    {
        _audit.LogMailboxPermission("admin", "10.0.0.1", "AddFullAccess", "target@co.com",
            "user@co.com", "FullAccess", true, "INC001");

        var events = ReadAuditEvents();
        var root = events[0].RootElement;
        Assert.False(root.TryGetProperty("error", out _));
    }

    [Fact]
    public void LogMailboxPermission_EmptyTicketOmitsField()
    {
        _audit.LogMailboxPermission("admin", "10.0.0.1", "AddFullAccess", "target@co.com",
            "user@co.com", "FullAccess", true, "");

        var events = ReadAuditEvents();
        var root = events[0].RootElement;
        Assert.False(root.TryGetProperty("ticket", out _));
    }

    [Fact]
    public void LogCalendarPermission_WritesCorrectFields()
    {
        _audit.LogCalendarPermission("admin", "10.0.0.1", "SetCalendar", "target@co.com",
            "user@co.com", "Reviewer", true, "REQ001");

        var events = ReadAuditEvents();
        var root = events[0].RootElement;
        Assert.Equal("CalendarPermission", root.GetProperty("category").GetString());
        Assert.Equal("Reviewer", root.GetProperty("accessRight").GetString());
        Assert.Equal("Success", root.GetProperty("result").GetString());
    }

    [Theory]
    [InlineData("MailboxPermission", false)]
    [InlineData("MailboxPermission", true)]
    [InlineData("CalendarPermission", false)]
    [InlineData("CalendarPermission", true)]
    public void APermissionRow_FiledUndetermined_CarriesThatResult_AndKeepsItsError_WhateverItsBool(string category, bool success)
    {
        // aud-a73. The row of a change whose write threw was filed from its bool, "Failed", so the event log's Undetermined
        // filter could not find it. The explicit result is the row's, and its error stays: it says why the outcome is unknown.
        const string banner = "Whether the change was made could not be confirmed: the write failed: the session was lost. Check the permissions before trying again.";
        if (category == "MailboxPermission")
            _audit.LogMailboxPermission("admin", "10.0.0.1", "AddFullAccess", "target@co.com", "user@co.com", "FullAccess",
                success, "INC003", errorDetail: banner, filedAs: AuditResult.Undetermined);
        else
            _audit.LogCalendarPermission("admin", "10.0.0.1", "SetCalendar", "target@co.com", "user@co.com", "Reviewer",
                success, "INC003", errorDetail: banner, filedAs: AuditResult.Undetermined);

        var root = Assert.Single(ReadAuditEvents()).RootElement;
        Assert.Equal(category, root.GetProperty("category").GetString());
        Assert.Equal("Undetermined", root.GetProperty("result").GetString());
        Assert.Equal(banner, root.GetProperty("error").GetString());
    }

    [Fact]
    public void MultipleWrites_AppendToSameFile()
    {
        _audit.LogMailboxPermission("admin", "10.0.0.1", "Add", "t@co.com",
            "u@co.com", "FullAccess", true, "INC001");
        _audit.LogMailboxPermission("admin", "10.0.0.1", "Add", "t2@co.com",
            "u2@co.com", "SendAs", true, "INC002");

        var events = ReadAuditEvents();
        Assert.Equal(2, events.Length);
        Assert.Equal(6, ReadOperationEvents().Length);
    }

    [Fact]
    public void LogMailboxPermission_UnderALogRootThatCannotBeCreated_IsBuilt_AndHandsBackTheRowNotWritten()
    {
        // A log root whose path contains an existing file fails directory
        // creation on every OS (the previous Z:\ path was only invalid on Windows).
        // aud-a64: building the writer under it threw, so there was no audit writer at all - every page and service that
        // audits failed with it. It is built now, and each record is refused and handed back as not written.
        var blocker = Path.Combine(_tempDir, "blocker");
        File.WriteAllText(blocker, "");
        var config = CreateConfig(Path.Combine(blocker, "logs"));

        AuditService? audit = null;
        Assert.Null(Record.Exception(() => audit = CreateAudit(config).Audit));
        Assert.Equal(JsonlWriteOutcome.FileWriteFailed, audit!.LogMailboxPermission(
            "admin", "10.0.0.1", "AddFullAccess", "target@co.com", "user@co.com", "FullAccess", true, "REQ001"));
    }

    [Fact]
    public void LogMigrationCheck_WritesCorrectFields()
    {
        _audit.LogMigrationCheck("admin", "10.0.0.1", "user@co.com", "Eligible", "REQ001");

        var events = ReadAuditEvents();
        var root = events[0].RootElement;
        Assert.Equal("CheckMigrationEligibility", root.GetProperty("action").GetString());
        Assert.Equal("MigrationCheck", root.GetProperty("category").GetString());
        Assert.Equal("Eligible", root.GetProperty("status").GetString());
        Assert.Equal("Success", root.GetProperty("result").GetString());
    }

    [Fact]
    public void LogMigrationCheck_IneligibleStatus()
    {
        _audit.LogMigrationCheck("admin", "10.0.0.1", "user@co.com", "Ineligible", "REQ001",
            reasons: "Mailbox too large");

        var events = ReadAuditEvents();
        var root = events[0].RootElement;
        Assert.Equal("Ineligible", root.GetProperty("result").GetString());
        Assert.Equal("Mailbox too large", root.GetProperty("reasons").GetString());
    }

    [Fact]
    public void LogMigrationBatch_WritesCorrectFields()
    {
        _audit.LogMigrationBatch("admin", "10.0.0.1", "batch-2026", "ToCloud",
            5, true, false, "INC001", true);

        var events = ReadAuditEvents();
        var root = events[0].RootElement;
        Assert.Equal("CreateMigrationBatch_ToCloud", root.GetProperty("action").GetString());
        Assert.Equal("MigrationBatch", root.GetProperty("category").GetString());
        Assert.Equal("batch-2026", root.GetProperty("batchName").GetString());
        Assert.Equal(5, root.GetProperty("userCount").GetInt32());
        Assert.True(root.GetProperty("autoStart").GetBoolean());
        Assert.False(root.GetProperty("autoComplete").GetBoolean());
        Assert.Equal("Success", root.GetProperty("result").GetString());
    }

    [Fact]
    public void LogMigrationAction_WritesCorrectFields()
    {
        _audit.LogMigrationAction("admin", "10.0.0.1", "CompleteMigrationBatch",
            "batch-2026", true, "INC001");

        var events = ReadAuditEvents();
        var root = events[0].RootElement;
        Assert.Equal("CompleteMigrationBatch", root.GetProperty("action").GetString());
        Assert.Equal("MigrationAction", root.GetProperty("category").GetString());
        Assert.Equal("batch-2026", root.GetProperty("target").GetString());
    }

    [Fact]
    public void AuditTransaction_WritesCorrelatedOperationTrace()
    {
        _audit.LogMigrationAction("admin", "10.0.0.1", "StartMigrationBatch", "batch-1", true, "INC123");

        var auditEvent = ReadAuditEvents().Single().RootElement;
        var operationId = auditEvent.GetProperty("operationId").GetString();
        var operationEvents = ReadOperationEvents().Select(e => e.RootElement).ToArray();

        Assert.NotNull(operationId);
        Assert.All(operationEvents, e => Assert.Equal(operationId, e.GetProperty("operationId").GetString()));
        Assert.Contains(operationEvents, e => e.GetProperty("eventType").GetString() == "operation.start");
        Assert.Contains(operationEvents, e => e.GetProperty("eventType").GetString() == "operation.step" && e.GetProperty("stage").GetString() == "AuditWritten");
        Assert.Contains(operationEvents, e => e.GetProperty("eventType").GetString() == "operation.complete");
    }

    [Fact]
    public void BackendStepWithoutActiveOperation_WritesStandaloneTraceWithoutContaminatingAudit()
    {
        _trace.Step("VaultCredentialRequested", backend: "Delinea", command: "GET /api/v1/secrets/{secretId}", details: new Dictionary<string, object?> { ["secretId"] = 123 });
        _audit.LogMigrationAction("admin", "10.0.0.1", "CompleteMigrationBatch", "batch-2026", true, "INC001");

        var auditEvent = ReadAuditEvents().Single().RootElement;
        var auditOperationId = auditEvent.GetProperty("operationId").GetString();
        var operationEvents = ReadOperationEvents().Select(e => e.RootElement).ToArray();
        var backendOperationId = operationEvents.Single(e => e.GetProperty("stage").GetString() == "VaultCredentialRequested").GetProperty("operationId").GetString();

        Assert.NotEqual(auditOperationId, backendOperationId);
        Assert.Contains(operationEvents, e => e.GetProperty("operationId").GetString() == backendOperationId && e.GetProperty("eventType").GetString() == "operation.start");
        Assert.Contains(operationEvents, e => e.GetProperty("operationId").GetString() == backendOperationId && e.GetProperty("eventType").GetString() == "operation.complete");
        Assert.Contains(operationEvents, e => e.GetProperty("operationId").GetString() == auditOperationId && e.GetProperty("stage").GetString() == "AuditWritten");
        Assert.Contains(operationEvents, e => e.GetProperty("operationId").GetString() == auditOperationId && e.GetProperty("eventType").GetString() == "operation.complete");
    }

    // ---- aud-a70 (13): only a row filed Success is a success - for the trace's implicit operation and for the usage count ----

    [Theory]
    [InlineData("Success", true)]
    [InlineData("success", true)]
    [InlineData("SUCCESS", true)]
    [InlineData("Failed", false)]
    [InlineData("Ineligible", false)]
    [InlineData("Undetermined", false)]
    [InlineData("Cancelled", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyTheResultSuccess_IsASuccessfulAuditResult(string? result, bool success)
        => Assert.Equal(success, AuditService.IsSuccessfulAuditResult(result));

    /// <summary>A row filed under each result the app files (aud-a70.md lists them), through the method that files it.</summary>
    private void FileARow(string filed)
    {
        switch (filed)
        {
            case "a change that succeeded":
                _audit.LogModuleAction("admin", "10.0.0.1", "AddMember", "GroupManagement", "group-1", success: true, "INC001");
                break;
            case "a change that failed":
                _audit.LogModuleAction("admin", "10.0.0.1", "AddMember", "GroupManagement", "group-1", success: false, "INC001", "refused");
                break;
            case "an ineligible eligibility check":
                _audit.LogMigrationCheck("admin", "10.0.0.1", "user@co.com", "Ineligible", "REQ001", "Has an archive");
                break;
            case "an undetermined eligibility check":
                _audit.LogMigrationCheck("admin", "10.0.0.1", "user@co.com", "Undetermined", "REQ001");
                break;
            case "a permission change whose outcome is unknown":
                _audit.LogMailboxPermission("admin", "10.0.0.1", "AddFullAccess", "shared@co.com", "user@co.com", "FullAccess",
                    success: false, "INC001", errorDetail: "could not be confirmed", filedAs: AuditResult.Undetermined);
                break;
            case "a cancelled lookup":
                _audit.LogLookupAction("admin", "10.0.0.1", "RecipientLookup", "user@co.com", success: false, "Cancelled by the operator",
                    extra: new Dictionary<string, object?> { ["result"] = "Cancelled" });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(filed), filed, null);
        }
    }

    [Theory]
    [InlineData("a change that succeeded", "Success", "Success", null)]
    [InlineData("a change that failed", "Failed", "Failed", "Audit event recorded failure")]
    [InlineData("an ineligible eligibility check", "Ineligible", "Ineligible", "Audit event recorded result Ineligible")]
    [InlineData("an undetermined eligibility check", "Undetermined", "Undetermined", "Audit event recorded result Undetermined")]
    [InlineData("a permission change whose outcome is unknown", "Undetermined", "Undetermined", "Audit event recorded result Undetermined")]
    [InlineData("a cancelled lookup", "Cancelled", "Cancelled", "Audit event recorded result Cancelled")]
    public void TheRowsImplicitOperation_CompletesAsTheRowWasFiled(string filed, string result, string completed, string? message)
    {
        // Only a row filed Success completes its operation as succeeded, and the completion row says the result in the audit
        // row's own word: a change that may not have been made reads Undetermined, an ineligible check Ineligible and a
        // cancelled lookup Cancelled - none of them Failed. The message names the row's result.
        FileARow(filed);

        var row = ReadAuditEvents().Single().RootElement;
        Assert.Equal(result, row.GetProperty("result").GetString());
        var complete = ReadOperationEvents().Select(e => e.RootElement)
            .Single(e => e.GetProperty("eventType").GetString() == "operation.complete"
                && e.GetProperty("operationId").GetString() == row.GetProperty("operationId").GetString());
        Assert.Equal(completed, complete.GetProperty("result").GetString());
        if (message is null)
            Assert.False(complete.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object
                && details.TryGetProperty("message", out _));
        else
            Assert.Equal(message, complete.GetProperty("details").GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("Success", "Success")]
    [InlineData("Failed", "Failed")]
    [InlineData("Undetermined", "Undetermined")]
    [InlineData("NotConfirmed", "Undetermined")]
    [InlineData("Cancelled", "Cancelled")]
    public void AStepWithNoOperationOpen_CompletesItsOwnOperation_AsTheStepEnded(string step, string completed)
    {
        // An attribute write whose outcome could not be confirmed writes its step with no operation open: the operation
        // that step opens completes Undetermined, not Success.
        _trace.Step("AttributeWriteCompleted", step);

        var complete = ReadOperationEvents().Select(e => e.RootElement)
            .Single(e => e.GetProperty("eventType").GetString() == "operation.complete");
        Assert.Equal(completed, complete.GetProperty("result").GetString());
    }

    [Fact]
    public void AnOperationCompletedAsUndetermined_SaysUndetermined_AndAFailedOneFailed()
    {
        using (var notConfirmed = _trace.BeginOperation("BlockedSenders", "UnblockSender", "admin", "10.0.0.1"))
            notConfirmed.Complete(AuditResult.Undetermined, "Unblock not confirmed");
        using (var failed = _trace.BeginOperation("BlockedSenders", "UnblockSender", "admin", "10.0.0.1"))
            failed.Complete(AuditResult.Failed, "Unblock failed");

        var completions = ReadOperationEvents().Select(e => e.RootElement)
            .Where(e => e.GetProperty("eventType").GetString() == "operation.complete")
            .Select(e => e.GetProperty("result").GetString());
        Assert.Equal(new[] { "Undetermined", "Failed" }, completions);
    }

    [Fact]
    public void FiledCancelled_FilesTheRowCancelled_AndLeavesTheCallersExtraAsItWas()
    {
        // kd-57. The one way a cancel is filed: the caller's extra, copied, with the result set to Cancelled - merged last, so
        // it is the row's. The caller's own dictionary is not changed.
        var extra = new Dictionary<string, object?> { ["protectedPrincipalServiced"] = "the servicer note" };

        var filed = AuditService.FiledCancelled(extra);
        _audit.LogModuleAction("admin", "10.0.0.1", "UnblockSender", "BlockedSenders", "spam@fabrikam.test", success: false,
            "INC001", AuditService.CancelledByTheOperator, filed);

        Assert.False(extra.ContainsKey("result"));
        var row = ReadAuditEvents().Single().RootElement;
        Assert.Equal("Cancelled", row.GetProperty("result").GetString());
        Assert.Equal("Cancelled by the operator", row.GetProperty("error").GetString());
        Assert.Equal("the servicer note", row.GetProperty("protectedPrincipalServiced").GetString());
        Assert.Equal("Cancelled", AuditService.FiledCancelled()["result"]);
    }

    [Fact]
    public void OperationTrace_DoesNotWriteRawExceptionMessages()
    {
        _trace.Step(
            "VaultCredentialRequested",
            result: "Failed",
            backend: "Delinea",
            command: "oauth2/token",
            details: new Dictionary<string, object?> { ["secretId"] = 123 },
            exception: new InvalidOperationException("raw oauth response body"));

        var operationEvents = ReadOperationEvents().Select(e => e.RootElement).ToArray();
        var failedStep = operationEvents.Single(e => e.GetProperty("stage").GetString() == "VaultCredentialRequested");

        Assert.Equal("InvalidOperationException", failedStep.GetProperty("errorType").GetString());
        Assert.False(failedStep.TryGetProperty("error", out _));
        Assert.Equal("***", failedStep.GetProperty("details").GetProperty("secretId").GetString());
        Assert.DoesNotContain(operationEvents, e => e.GetRawText().Contains("raw oauth response body", StringComparison.Ordinal));
    }
}
