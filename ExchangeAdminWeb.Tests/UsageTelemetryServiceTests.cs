using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Tests for the usage-telemetry service, the per-circuit session id and the AuditService hook
/// (docs/UsageTelemetry-Plan.md S2: AC3, AC4, AC5, AC10).
/// </summary>
/// <remarks>
/// Module config is a real SQLite store over a temp directory (the TicketValidationServiceTests
/// fixture shape) because the kill-switch behaviors under test - default-on, off, and unreadable
/// - are exactly the ones a mocked config would assume away. The write path is captured through
/// the internal Enqueue seam so the assertions do not race a background task; the one test that
/// exercises the real Enqueue waits for the warning it must log.
/// </remarks>
public sealed class UsageTelemetryServiceTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), $"usage-tel-{Guid.NewGuid():N}");

    public UsageTelemetryServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Temp-dir cleanup is best-effort.
        }
    }

    // --- fixtures ----------------------------------------------------------

    private ModuleConfigService Config(string? switchValue = null, bool corrupt = false)
    {
        var env = Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.ContentRootPath.Returns(_dir);

        var repository = corrupt
            ? new ModuleConfigRepository(new ThrowingConfigStore())
            : TestConfigStore.CreateModuleConfig(_dir);

        var moduleConfig = new ModuleConfigService(
            new ModuleCatalog(),
            env,
            repository,
            NullLogger<ModuleConfigService>.Instance);

        if (!corrupt && switchValue != null)
        {
            moduleConfig.SaveModuleConfig(
                UsageTelemetryService.ConfigModuleId,
                new Dictionary<string, string>
                {
                    [UsageTelemetryService.ConfigKey] = switchValue,
                });
        }

        return moduleConfig;
    }

    /// <summary>A module-config service over a caller-supplied store, so a test can wrap it.</summary>
    private ModuleConfigService ConfigOver(IConfigStore store)
    {
        var env = Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.ContentRootPath.Returns(_dir);

        return new ModuleConfigService(
            new ModuleCatalog(),
            env,
            new ModuleConfigRepository(store),
            NullLogger<ModuleConfigService>.Instance);
    }

    private UsageEventRepository Repo() =>
        new(new SqliteConnectionFactory(Path.Combine(_dir, "usage.db")));

    private CapturingTelemetry Service(string? switchValue = null, bool corruptConfig = false) =>
        new(Repo(),
            Config(switchValue, corruptConfig),
            new ModuleCatalog(),
            NullLogger<UsageTelemetryService>.Instance);

    // --- AC3: what a recorded row carries ----------------------------------

    [Fact]
    public void RecordOpen_QueuesOneOpenRow_WithSessionAndRoute()
    {
        var service = Service();

        service.RecordOpen("sess-1", "MailboxPermissions", "mailbox-permissions");

        var e = Assert.Single(service.Events);
        Assert.Equal("open", e.Kind);
        Assert.Equal("sess-1", e.Session);
        Assert.Equal("MailboxPermissions", e.Module);
        Assert.Equal("mailbox-permissions", e.Detail);
        Assert.Null(e.Category);
        Assert.Null(e.Success);
    }

    [Fact]
    public void RecordSessionStartAndTheme_CarryTheirOwnKinds()
    {
        var service = Service();

        service.RecordSessionStart("sess-2");
        service.RecordTheme("sess-2", "midnight");

        Assert.Equal(2, service.Events.Count);
        Assert.Equal("session", service.Events[0].Kind);
        Assert.Null(service.Events[0].Detail);
        Assert.Equal("theme", service.Events[1].Kind);
        Assert.Equal("midnight", service.Events[1].Detail);
    }

    [Fact]
    public void RecordAction_KeepsTheRawCategory()
    {
        var service = Service();

        service.RecordAction("NotAModule", "SomeAction", success: false);

        var e = Assert.Single(service.Events);
        Assert.Equal("action", e.Kind);
        Assert.Equal("NotAModule", e.Category);
        Assert.Null(e.Module);
        Assert.Equal("SomeAction", e.Detail);
        Assert.False(e.Success);
    }

    [Theory]
    [InlineData("GroupManagement", "GroupManagement")]
    [InlineData("MailboxPermission", "MailboxPermissions")]
    [InlineData("CalendarPermission", "CalendarPermissions")]
    [InlineData("MigrationBatch", "Migration")]
    [InlineData("MigrationCheck", "Migration")]
    [InlineData("MigrationAction", "Migration")]
    [InlineData("Bogus", null)]
    [InlineData("", null)]
    public void ModuleOf_MapsCatalogIds_LegacyCategories_AndUnknown(string category, string? expected)
    {
        Assert.Equal(expected, UsageTelemetryService.ModuleOf(category, new ModuleCatalog()));
    }

    // --- AC4: the ambient per-circuit session ------------------------------

    [Fact]
    public void RecordAction_CarriesTheAmbientSession()
    {
        var service = Service();
        var prior = UsageSession.Current.Value;
        try
        {
            UsageSession.Current.Value = "ambient-7";
            service.RecordAction("GroupManagement", "AddMember", success: true);
        }
        finally
        {
            UsageSession.Current.Value = prior;
        }

        var e = Assert.Single(service.Events);
        Assert.Equal("ambient-7", e.Session);
        Assert.Equal("GroupManagement", e.Module);
    }

    [Fact]
    public void RecordAction_OutsideACircuit_HasNoSession()
    {
        var service = Service();
        var prior = UsageSession.Current.Value;
        try
        {
            UsageSession.Current.Value = null;
            service.RecordAction("GroupManagement", "AddMember", success: true);
        }
        finally
        {
            UsageSession.Current.Value = prior;
        }

        Assert.Null(Assert.Single(service.Events).Session);
    }

    [Fact]
    public async Task CircuitHandler_SetsCurrentForTheActivity_AndDoesNotLeakIt()
    {
        var session = new UsageSession();
        var handler = new UsageSessionCircuitHandler(session);

        string? seen = null;
        var wrapped = handler.CreateInboundActivityHandler(_ =>
        {
            seen = UsageSession.Current.Value;
            return Task.CompletedTask;
        });

        var prior = UsageSession.Current.Value;
        try
        {
            UsageSession.Current.Value = "outer";
            await wrapped(null!);

            // The activity, and everything it calls, runs with this circuit's id...
            Assert.Equal(session.Id, seen);
            // ...and that id never escapes into the flow that invoked the activity.
            Assert.Equal("outer", UsageSession.Current.Value);

            // Nor does a failing activity leave the ambient value behind.
            var throwing = handler.CreateInboundActivityHandler(
                _ => throw new InvalidOperationException("boom"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => throwing(null!));
            Assert.Equal("outer", UsageSession.Current.Value);
        }
        finally
        {
            UsageSession.Current.Value = prior;
        }
    }

    // --- AC10: the kill switch ---------------------------------------------

    [Fact]
    public void DefaultOn_WhenNeverConfigured()
    {
        var service = Service();

        Assert.True(service.Enabled());
        service.RecordOpen("s", "GroupManagement", "group-management");
        Assert.Single(service.Events);
    }

    [Fact]
    public void Disabled_RecordsNothing()
    {
        var service = Service("false");

        Assert.False(service.Enabled());
        service.RecordSessionStart("s");
        service.RecordOpen("s", "GroupManagement", "group-management");
        service.RecordTheme("s", "midnight");
        service.RecordAction("GroupManagement", "AddMember", success: true);

        Assert.Empty(service.Events);
    }

    [Fact]
    public void UnreadableSwitch_IsDisabled()
    {
        var service = Service(corruptConfig: true);

        Assert.False(service.Enabled());
        service.RecordOpen("s", "GroupManagement", "group-management");
        Assert.Empty(service.Events);
    }

    /// <summary>
    /// utei-2: the module config page renders any unparseable Boolean as an unchecked box, so a
    /// malformed stored value must read as OFF in the service too - otherwise the switch and the
    /// screen showing it disagree and the Home disclosure claims collection the operator believes
    /// is off. Blank and absent are a separate, documented case (default ON) and are asserted by
    /// <see cref="DefaultOn_WhenNeverConfigured"/> and the blank rows below.
    /// </summary>
    [Theory]
    [InlineData("flase")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("yes")]
    [InlineData("on")]
    public void MalformedSwitch_IsDisabled(string stored)
    {
        var service = Service(stored);

        Assert.False(service.Enabled());
        service.RecordSessionStart("s");
        service.RecordOpen("s", "GroupManagement", "group-management");
        service.RecordTheme("s", "midnight");
        service.RecordAction("GroupManagement", "AddMember", success: true);

        Assert.Empty(service.Events);
    }

    /// <summary>
    /// The other half of utei-2: blank is NOT malformed. It means the field was never configured,
    /// and the documented default is on - the fix must not turn "never touched" into "off".
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankSwitch_IsStillDefaultOn(string stored)
    {
        var service = Service(stored);

        Assert.True(service.Enabled());
        service.RecordOpen("s", "GroupManagement", "group-management");
        Assert.Single(service.Events);
    }

    /// <summary>utei-2: the operator gets exactly one warning, however often the switch is read.</summary>
    [Fact]
    public void MalformedSwitch_LogsOnce()
    {
        var logger = new CapturingLogger<UsageTelemetryService>();
        var service = new UsageTelemetryService(Repo(), Config("flase"), new ModuleCatalog(), logger);

        // Step the cache clock past its TTL between calls so all three genuinely re-read the
        // switch (utei-3 caching would otherwise make this assertion vacuous).
        var clock = DateTime.UtcNow;
        service.UtcNow = () => clock;

        Assert.False(service.Enabled());
        clock = clock.AddMinutes(5);
        Assert.False(service.Enabled());
        clock = clock.AddMinutes(5);
        Assert.False(service.Enabled());

        Assert.Single(logger.Warnings);
    }

    /// <summary>
    /// utei-3: the switch is read once per audited operation, on the operator's thread, before
    /// the fire-and-forget hand-off. Uncached that is a SQLite read per action against the
    /// database the OTHER instance also writes, so a lock could add up to the 5-second busy
    /// timeout to an operation telemetry must not affect. A burst of records must reach the
    /// store a handful of times, not once each.
    /// </summary>
    [Fact]
    public void Switch_IsReadOnceForABurstOfRecords()
    {
        var counting = new CountingConfigStore(TestConfigStore.Create(_dir));
        var service = new CapturingTelemetry(
            Repo(), ConfigOver(counting), new ModuleCatalog(),
            NullLogger<UsageTelemetryService>.Instance);

        // Prime the cache, then count only what the burst itself costs.
        Assert.True(service.Enabled());
        counting.Reset();

        for (var i = 0; i < 200; i++)
            service.RecordAction("GroupManagement", "AddMember", success: true);

        Assert.Equal(200, service.Events.Count);

        // One load is one store read plus a token read (two store reads before aud-a57); a cache
        // hit is at most one throttled token read per two seconds. Uncached this burst costs 400+.
        Assert.InRange(counting.Reads, 0, 4);
    }

    /// <summary>
    /// The other half of utei-3: caching must not make the switch sticky. A write by the OTHER
    /// instance on the shared config database moves the change token, and the watcher is how
    /// this instance notices without a restart (docs/SharedConfigDb-Plan.md AC4).
    /// </summary>
    [Fact]
    public void Switch_ReloadsWhenTheOtherInstanceTurnsItOff()
    {
        var store = TestConfigStore.Create(_dir);
        var service = new CapturingTelemetry(
            Repo(), ConfigOver(store), new ModuleCatalog(),
            NullLogger<UsageTelemetryService>.Instance);

        Assert.True(service.Enabled());

        // A second service over the SAME store stands in for the other instance.
        ConfigOver(store).SaveModuleConfig(
            UsageTelemetryService.ConfigModuleId,
            new Dictionary<string, string>
            {
                [UsageTelemetryService.ConfigKey] = "false",
            });

        // The watcher reads the token at most once per throttle; move its clock past that.
        var later = DateTime.UtcNow.Add(ConfigChangeWatcher.Throttle).AddSeconds(1);
        service.ChangeWatcher.UtcNow = () => later;

        Assert.False(service.Enabled());
        service.RecordOpen("s", "GroupManagement", "group-management");
        Assert.Empty(service.Events);
    }

    /// <summary>
    /// aud-a57: the switch was read twice - the corruption probe, then the value - and the value's read answers an empty
    /// config when the store fails, which is a switch never configured, so on. A store that failed between the two reads
    /// read a switch the operator had turned off as on, and telemetry was recorded.
    /// </summary>
    [Fact]
    public void ASwitchTurnedOff_WhoseStoreFailsAfterOneRead_IsOff()
    {
        var store = new ReadsFailAfterStore(TestConfigStore.Create(_dir));
        var moduleConfig = ConfigOver(store);
        moduleConfig.SaveModuleConfig(
            UsageTelemetryService.ConfigModuleId,
            new Dictionary<string, string> { [UsageTelemetryService.ConfigKey] = "false" });
        var service = new CapturingTelemetry(
            Repo(), moduleConfig, new ModuleCatalog(), NullLogger<UsageTelemetryService>.Instance);
        store.AllowReads(1);

        Assert.False(service.Enabled());
        service.RecordOpen("s", "GroupManagement", "group-management");
        Assert.Empty(service.Events);
    }

    /// <summary>
    /// aud-a57: a switch that cannot be read is off, and the cache holds that answer exactly as long as it holds a
    /// readable one - with no write to move the change token, until 30 s have passed - and then reads the store again.
    /// </summary>
    [Fact]
    public void ASwitchThatCannotBeRead_IsOff_ForNoLongerThanTheCacheHoldsAnyAnswer()
    {
        var store = new ReadsFailAfterStore(TestConfigStore.Create(_dir));
        var moduleConfig = ConfigOver(store);
        moduleConfig.SaveModuleConfig(
            UsageTelemetryService.ConfigModuleId,
            new Dictionary<string, string> { [UsageTelemetryService.ConfigKey] = "true" });
        var logger = new CapturingLogger<UsageTelemetryService>();
        var service = new CapturingTelemetry(Repo(), moduleConfig, new ModuleCatalog(), logger);
        var clock = DateTime.UtcNow;
        service.UtcNow = () => clock;
        store.AllowReads(0);

        Assert.False(service.Enabled());

        store.AllowReads(int.MaxValue);
        clock = clock.AddSeconds(29);
        Assert.False(service.Enabled());

        clock = clock.AddSeconds(2);
        Assert.True(service.Enabled());
        Assert.Single(logger.Warnings);
    }

    /// <summary>
    /// aud-a64: the unreadable-switch warning was once per process - its flag was never reset - so a store that failed,
    /// recovered and failed again later was not reported the second time, though the switch read off each time. It is
    /// once per failure streak now: reported when a streak begins, not on the reads inside it, and again after a read
    /// that answered.
    /// </summary>
    [Fact]
    public void ASwitchThatFailsAgainAfterARecovery_IsReportedOncePerFailureStreak()
    {
        var store = new ReadsFailAfterStore(TestConfigStore.Create(_dir));
        var moduleConfig = ConfigOver(store);
        moduleConfig.SaveModuleConfig(
            UsageTelemetryService.ConfigModuleId,
            new Dictionary<string, string> { [UsageTelemetryService.ConfigKey] = "true" });
        var logger = new CapturingLogger<UsageTelemetryService>();
        var service = new CapturingTelemetry(Repo(), moduleConfig, new ModuleCatalog(), logger);
        var clock = DateTime.UtcNow;
        service.UtcNow = () => clock;

        // The first streak: two reads past the cache, one warning.
        store.AllowReads(0);
        Assert.False(service.Enabled());
        clock = clock.AddSeconds(31);
        Assert.False(service.Enabled());
        Assert.Single(logger.Warnings);

        // A read that answers ends it.
        store.AllowReads(int.MaxValue);
        clock = clock.AddSeconds(31);
        Assert.True(service.Enabled());

        // The second streak is reported too.
        store.AllowReads(0);
        clock = clock.AddSeconds(31);
        Assert.False(service.Enabled());
        clock = clock.AddSeconds(31);
        Assert.False(service.Enabled());
        Assert.Equal(2, logger.Warnings.Count);
    }

    // --- AC3: a telemetry fault never reaches the caller -------------------

    [Fact]
    public async Task Enqueue_SwallowsRepositoryExceptions()
    {
        // mustExist over a file that is not there: every Insert throws on open.
        var broken = new UsageEventRepository(
            new SqliteConnectionFactory(Path.Combine(_dir, "absent", "usage.db"), mustExist: true));
        var logger = new CapturingLogger<UsageTelemetryService>();
        var service = new UsageTelemetryService(broken, Config(), new ModuleCatalog(), logger);

        var ex = Record.Exception(() => service.RecordOpen("s", "GroupManagement", "group-management"));
        Assert.Null(ex);

        // The insert runs off the caller's path, so wait for the warning it must log.
        for (var i = 0; i < 100 && logger.WarningCount == 0; i++)
            await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Equal(1, logger.WarningCount);
    }

    private const string SwitchReadFails = "the switch read fails";
    private const string SwitchMalformed = "the switch is malformed";
    private const string SwitchUnreadable = "the switch is unreadable";
    private const string SwitchThrows = "the switch itself throws";
    private const string InsertFails = "the insert fails";

    /// <summary>
    /// aud-a48, the aud-a28q tripwire's throwing-logger theory for this service: its reports went to its logger unguarded,
    /// so a provider that threw took its exception out of Enabled - into the Home page's render - and out of every Record
    /// method, and faulted the insert's task.
    /// </summary>
    [Theory]
    [InlineData(SwitchReadFails)]
    [InlineData(SwitchMalformed)]
    [InlineData(SwitchUnreadable)]
    [InlineData(SwitchThrows)]
    [InlineData(InsertFails)]
    public void TheTelemetry_GivenALoggerThatThrows_NeverThrows(string cause)
    {
        var logger = new ThrowingLogger<UsageTelemetryService>();
        switch (cause)
        {
            case SwitchReadFails:
                Assert.False(Answer(ServiceWhoseSwitchReadFails(logger).Enabled));
                Assert.Equal(1, logger.Attempts);
                break;

            case SwitchMalformed:
                Assert.False(Answer(new UsageTelemetryService(Repo(), Config("flase"), new ModuleCatalog(), logger).Enabled));
                Assert.Equal(1, logger.Attempts);
                break;

            case SwitchUnreadable:
                // Two reports: the change watcher's, of the token it cannot read, and the switch's own.
                Assert.False(Answer(new UsageTelemetryService(Repo(), Config(corrupt: true), new ModuleCatalog(), logger).Enabled));
                Assert.Equal(2, logger.Attempts);
                break;

            case SwitchThrows:
                var throwing = new ThrowingSwitchTelemetry(Repo(), Config(), new ModuleCatalog(), logger);
                Assert.Null(Record.Exception(() => throwing.RecordSessionStart("s")));
                Assert.Null(Record.Exception(() => throwing.RecordOpen("s", "GroupManagement", "group-management")));
                Assert.Null(Record.Exception(() => throwing.RecordTheme("s", "midnight")));
                Assert.Null(Record.Exception(() => throwing.RecordAction("GroupManagement", "AddMember", success: true)));
                Assert.Equal(4, logger.Attempts);
                break;

            case InsertFails:
                // mustExist over a file that is not there: the insert throws on open. The body the enqueue task runs.
                var broken = new UsageEventRepository(
                    new SqliteConnectionFactory(Path.Combine(_dir, "absent", "usage.db"), mustExist: true));
                var service = new UsageTelemetryService(broken, Config(), new ModuleCatalog(), logger);
                Assert.Null(Record.Exception(() =>
                    service.InsertQueued(new UsageEvent(DateTime.UtcNow, "s", "open", "GroupManagement", null, "group-management", null))));
                Assert.Equal(1, logger.Attempts);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(cause), cause, null);
        }
    }

    /// <summary>
    /// aud-a48: the audit call's last statement is the telemetry hook, after the row was written and the operation closed.
    /// A provider that threw in the service took its exception out of the audit call, so an operation that had completed
    /// appeared to have failed.
    /// </summary>
    [Fact]
    public void AnAuditCall_GivenATelemetryServiceWhoseLoggerThrows_StillReturns_AndTheRowIsWritten()
    {
        var config = AuditConfig();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        var logger = new ThrowingLogger<UsageTelemetryService>();
        var audit = new AuditService(log, new OperationTraceService(config, log), ServiceWhoseSwitchReadFails(logger));

        Assert.Null(Record.Exception(() => audit.LogModuleAction("u", "1.1.1.1", "Do", "GroupManagement", "t", true)));

        Assert.Equal(1, logger.Attempts);
        var row = Assert.Single(File.ReadAllLines(log.GetAuditLogPaths(DateTime.Now).Last()), line => !string.IsNullOrWhiteSpace(line));
        Assert.Contains("\"action\":\"Do\"", row, StringComparison.Ordinal);
    }

    // --- AC5: every public audit method feeds telemetry --------------------

    [Fact]
    public void AuditService_EveryPublicAuditMethod_CallsRecordAction()
    {
        var (audit, usage) = CreateAudit();

        audit.LogMailboxPermission("u", "1.1.1.1", "Add", "t", "a", "FullAccess", true, "T1");
        audit.LogCalendarPermission("u", "1.1.1.1", "Add", "t", "a", "Editor", true, "T1");
        audit.LogMigrationCheck("u", "1.1.1.1", "a@b.c", "Ready", "T1");
        audit.LogMigrationBatch("u", "1.1.1.1", "batch", "Onboarding", 1, false, false, "T1", true);
        audit.LogMigrationAction("u", "1.1.1.1", "Start", "batch", true);
        audit.LogModuleAction("u", "1.1.1.1", "Do", "GroupManagement", "t", true);
        audit.LogLookupAction("u", "1.1.1.1", "Lookup", "t", true);
        audit.LogMfaResetAction("u", "1.1.1.1", "Reset", "t", true);
        audit.LogConferenceRoomAction("u", "1.1.1.1", "Update", "t", true);
        audit.LogADAttributeEdit(
            "u", "1.1.1.1", "t", [new AttributeChange("title", "Title", "a", "b")], true, "T1");
        audit.LogSettingsChange("u", "1.1.1.1", "Admins", [], ["g"]);
        audit.LogSettingsChangeFailed("u", "1.1.1.1", "Admins", "refused");
        audit.LogConnectionPoolDrainFailed("u", "1.1.1.1", "ExchangeOnlineConfig:ConnectionPool", "drain failed");

        Assert.Equal(13, usage.Events.Count);
        Assert.All(usage.Events, e => Assert.Equal("action", e.Kind));
        Assert.All(usage.Events, e => Assert.False(string.IsNullOrWhiteSpace(e.Category)));
        // A migration check whose status is neither Eligible nor Ineligible is filed Undetermined: it has no success flag.
        Assert.Null(usage.Events[2].Success);
        Assert.All(usage.Events.Where((_, i) => i != 2), e => Assert.NotNull(e.Success));

        // A failed operation must be recorded as a failure, not merely counted.
        audit.LogModuleAction("u", "1.1.1.1", "Do", "GroupManagement", "t", false);
        Assert.False(usage.Events[^1].Success);
    }

    [Fact]
    public void AuditService_CountsOnlyARowFiledSuccess_AsASuccessfulAction()
    {
        // Only a row filed Success is a successful action. A row filed Undetermined - an eligibility check that could not
        // decide, a permission change whose outcome could not be confirmed - has no success flag, so it is counted neither a
        // success nor a failure; an ineligible check and a cancelled lookup are not successes.
        var (audit, usage) = CreateAudit();

        audit.LogModuleAction("u", "1.1.1.1", "Do", "GroupManagement", "t", true);
        audit.LogModuleAction("u", "1.1.1.1", "Do", "GroupManagement", "t", false);
        audit.LogMigrationCheck("u", "1.1.1.1", "a@b.c", "Ineligible", "T1");
        audit.LogMigrationCheck("u", "1.1.1.1", "a@b.c", "Undetermined", "T1");
        audit.LogMailboxPermission("u", "1.1.1.1", "AddFullAccess", "t", "a", "FullAccess", false, "T1", filedAs: AuditResult.Undetermined);
        audit.LogLookupAction("u", "1.1.1.1", "RecipientLookup", "t", false, "Cancelled by the operator",
            extra: new Dictionary<string, object?> { ["result"] = "Cancelled" });
        audit.LogMigrationCheck("u", "1.1.1.1", "a@b.c", "Eligible", "T1");

        Assert.Equal(new bool?[] { true, false, false, null, null, false, true }, usage.Events.Select(e => e.Success));
    }

    [Fact]
    public void ANotConfirmedChange_IsCountedNotConfirmed_NeitherFailedNorASuccess()
    {
        // Through the audit writer and the telemetry service into the usage database on a temp file: a reset whose outcome
        // could not be confirmed is one action of its module, counted "not confirmed", not failed, and stored with no success.
        var config = AuditConfig();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        var repository = Repo();
        var usage = new StoringTelemetry(repository, Config(), new ModuleCatalog(), NullLogger<UsageTelemetryService>.Instance);
        var audit = new AuditService(log, new OperationTraceService(config, log), usage);

        audit.LogMfaResetAction("u", "1.1.1.1", "MfaReset_DeleteMethod", "t", false, "T1", "accepted, not confirmed",
            extra: new Dictionary<string, object?> { ["result"] = nameof(AuditResult.Undetermined) });
        audit.LogMfaResetAction("u", "1.1.1.1", "MfaReset_DeleteMethod", "t", false, "T1", "refused");
        audit.LogMfaResetAction("u", "1.1.1.1", "MfaReset_DeleteMethod", "t", true, "T1");

        var row = Assert.Single(repository.ModuleSummary(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1)));
        Assert.Equal("MfaReset", row.Module);
        Assert.Equal(3, row.Actions);
        Assert.Equal(1, row.FailedActions);
        Assert.Equal(1, row.NotConfirmedActions);

        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={repository.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM usage_event WHERE kind = 'action' AND success = 1;";
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void AuditService_NullSink_IsNoOp()
    {
        var config = AuditConfig();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        var audit = new AuditService(log, new OperationTraceService(config, log));

        var ex = Record.Exception(() =>
            audit.LogModuleAction("u", "1.1.1.1", "Do", "GroupManagement", "t", true));

        Assert.Null(ex);
    }

    /// <summary>
    /// AC5, the ordering half: the telemetry hook must be the LAST statement of
    /// WriteAuditEvent, after the audit row is written. A source guard because the ordering is
    /// the point and no runtime seam can observe "came after" - a mock records both calls
    /// whichever way round they are.
    /// </summary>
    [Fact]
    public void AuditService_HookIsLastInWriteAuditEvent()
    {
        var source = File.ReadAllText(
            AuditCategoryFilingTests.FindRepoFile("Services", "AuditService.cs"));
        var body = MethodBody(source, "private void WriteAuditEvent(");

        var write = body.IndexOf("_log.Write(evt);", StringComparison.Ordinal);
        var hook = body.IndexOf("_usage?.RecordAction(", StringComparison.Ordinal);

        Assert.True(write >= 0, "WriteAuditEvent no longer writes the audit row.");
        Assert.True(hook > write, "The telemetry hook must run after the audit row is written.");

        var afterCall = body.IndexOf(';', hook);
        Assert.True(afterCall > 0, "The telemetry hook call is not terminated.");
        Assert.True(
            string.IsNullOrWhiteSpace(body[(afterCall + 1)..].Replace("}", string.Empty)),
            "The telemetry hook is not the last statement of WriteAuditEvent.");
    }

    /// <summary>Brace-matched body of the method whose declaration starts with the signature.</summary>
    private static string MethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Could not find {signature} in AuditService.cs.");

        var open = source.IndexOf('{', start);
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{')
            {
                depth++;
            }
            else if (source[i] == '}' && --depth == 0)
            {
                return source[open..i];
            }
        }

        throw new InvalidOperationException($"Unbalanced braces after {signature}.");
    }


    /// <summary>
    /// AC10, the switch half: the field the service reads must exist on the module the service
    /// names, as a Boolean defaulting to on. Both sides come from the same constants, so a
    /// rename cannot half-land and silently leave the switch unreachable.
    /// </summary>
    [Fact]
    public void KillSwitch_IsABooleanConfigFieldOnTheEventLogModule()
    {
        var module = new ModuleCatalog().GetById(UsageTelemetryService.ConfigModuleId);
        Assert.NotNull(module);

        var field = Assert.Single(
            module.ConfigFields,
            f => f.Key == UsageTelemetryService.ConfigKey);

        Assert.Equal(ConfigFieldType.Boolean, field.FieldType);
        Assert.Equal("true", field.DefaultValue);
        Assert.False(field.Required);
        Assert.False(field.IsSecret);
    }
    private IConfiguration AuditConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Audit:LogRoot"] = Path.Combine(_dir, "logs"),
                ["Audit:RotationPeriod"] = "daily",
            })
            .Build();

    private (AuditService Audit, CapturingTelemetry Usage) CreateAudit()
    {
        var config = AuditConfig();
        var log = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        var trace = new OperationTraceService(config, log);
        var usage = Service();
        return (new AuditService(log, trace, usage), usage);
    }

    // --- helpers -----------------------------------------------------------

    /// <summary>
    /// A telemetry service whose switch read fails - the store refuses it, as a busy shared database can - with the config
    /// service's logger and its own both throwing: one provider behind both, as in production. Since aud-a57 the switch is
    /// one read, so no read is allowed; before, the corruption probe's read passed and the value's read failed.
    /// </summary>
    private UsageTelemetryService ServiceWhoseSwitchReadFails(ILogger<UsageTelemetryService> logger)
    {
        var store = new ReadsFailAfterStore(TestConfigStore.Create(_dir));
        var env = Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.ContentRootPath.Returns(_dir);
        var moduleConfig = new ModuleConfigService(
            new ModuleCatalog(), env, new ModuleConfigRepository(store), new ThrowingLogger<ModuleConfigService>());
        var service = new UsageTelemetryService(Repo(), moduleConfig, new ModuleCatalog(), logger);
        store.AllowReads(0);
        return service;
    }

    /// <summary>The call's answer, asserting it returned one rather than throwing.</summary>
    private static T Answer<T>(Func<T> call)
    {
        T answer = default!;
        Assert.Null(Record.Exception(() => answer = call()));
        return answer;
    }

    /// <summary>A switch that cannot be read at all: Enabled throws, for a reason that is not a logger's.</summary>
    private sealed class ThrowingSwitchTelemetry(
        UsageEventRepository repository,
        ModuleConfigService moduleConfig,
        ModuleCatalog catalog,
        ILogger<UsageTelemetryService> logger)
        : UsageTelemetryService(repository, moduleConfig, catalog, logger)
    {
        public override bool Enabled() => throw new InvalidOperationException("the switch could not be read");

        internal override void Enqueue(UsageEvent e)
        {
        }
    }

    /// <summary>A real store whose reads fail, once the test has allowed a number of them; the token and writes pass.</summary>
    private sealed class ReadsFailAfterStore(IConfigStore inner) : IConfigStore
    {
        private int _allowed = int.MaxValue;

        public void AllowReads(int count) => Volatile.Write(ref _allowed, count);

        public long GetChangeToken() => inner.GetChangeToken();

        public T Read<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, T> read) =>
            Interlocked.Decrement(ref _allowed) >= 0
                ? inner.Read(read)
                : throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);

        public T Write<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction, T> write) =>
            inner.Write(write);

        public void Write(Action<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction> write) =>
            inner.Write(write);
    }

    /// <summary>Counts every report and throws once it has, as a failing provider can (aud-a28u).</summary>
    private sealed class ThrowingLogger<T> : ILogger<T>
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Interlocked.Increment(ref _attempts);
            throw new InvalidOperationException("the logging provider failed");
        }
    }

    /// <summary>Writes each event to the real usage database on the caller's thread, so a test can read it back at once.</summary>
    private sealed class StoringTelemetry(
        UsageEventRepository repository,
        ModuleConfigService moduleConfig,
        ModuleCatalog catalog,
        ILogger<UsageTelemetryService> logger)
        : UsageTelemetryService(repository, moduleConfig, catalog, logger)
    {
        internal override void Enqueue(UsageEvent e) => InsertQueued(e);
    }

    /// <summary>Captures events at the write seam so assertions do not race the insert task.</summary>
    private sealed class CapturingTelemetry : UsageTelemetryService
    {
        public CapturingTelemetry(
            UsageEventRepository repository,
            ModuleConfigService moduleConfig,
            ModuleCatalog catalog,
            ILogger<UsageTelemetryService> logger)
            : base(repository, moduleConfig, catalog, logger)
        {
        }

        public List<UsageEvent> Events { get; } = [];

        internal override void Enqueue(UsageEvent e)
        {
            lock (Events)
                Events.Add(e);
        }
    }

    /// <summary>
    /// Counts every read that reaches the config store, so utei-3's guard can assert the
    /// kill switch is not read once per audited action. Writes pass through uncounted.
    /// </summary>
    private sealed class CountingConfigStore : IConfigStore
    {
        private readonly IConfigStore _inner;
        private int _reads;

        public CountingConfigStore(IConfigStore inner) => _inner = inner;

        public int Reads => Volatile.Read(ref _reads);

        public void Reset() => Interlocked.Exchange(ref _reads, 0);

        public long GetChangeToken()
        {
            Interlocked.Increment(ref _reads);
            return _inner.GetChangeToken();
        }

        public T Read<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, T> read)
        {
            Interlocked.Increment(ref _reads);
            return _inner.Read(read);
        }

        public T Write<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction, T> write) =>
            _inner.Write(write);

        public void Write(Action<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction> write) =>
            _inner.Write(write);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private int _warnings;

        public int WarningCount => Volatile.Read(ref _warnings);

        /// <summary>Warning texts, so a count assertion can say WHICH warnings fired.</summary>
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
                return;

            Interlocked.Increment(ref _warnings);
            lock (Warnings)
                Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class ThrowingConfigStore : IConfigStore
    {
        public long GetChangeToken() => throw new InvalidOperationException("store unreadable");

        public T Read<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, T> read) =>
            throw new InvalidOperationException("store unreadable");

        public T Write<T>(Func<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction, T> write) =>
            throw new InvalidOperationException("store unreadable");

        public void Write(Action<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction> write) =>
            throw new InvalidOperationException("store unreadable");
    }
}
