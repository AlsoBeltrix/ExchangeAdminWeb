using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

public class ConferenceRoomBulkProcessorTests : IDisposable
{
    /// <summary>The group the fixture's section allows and a job's snapshot carries, unless a test says otherwise.</summary>
    private const string Group = "S-1-5-21-100-200-300-4001";
    private const string OtherGroup = "S-1-5-21-100-200-300-4002";
    private const string Disabled = "Conference Rooms is currently disabled.";
    private const string Denied = "Authorization denied.";
    private const string DeniedAudit = "Authorization denied (captured snapshot lacks access).";

    private readonly string _tempDir;

    public ConferenceRoomBulkProcessorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"crbp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempDir, "config"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    // A fake room-ops seam that records calls - and, since aud-a2d, the room each was bound to -
    // and returns a scripted result.
    private sealed class FakeRoomOps : IConferenceRoomBulkOperations
    {
        public readonly List<string> FinderCalls = new();
        public readonly List<string> TypeCalls = new();
        public readonly List<ValidatedMailbox?> Rooms = new();
        // kd-28. The type each Room Type row was applied as.
        public readonly List<RoomType> TypesApplied = new();
        public Func<string, RoomOperationResult> Result = email =>
            new RoomOperationResult { Email = email, Success = true, Message = "ok" };

        // kd-58 A9. The token each Room Finder row was handed.
        public readonly List<CancellationToken> FinderTokens = new();

        public Task<RoomOperationResult> SetRoomMetadataAndListAsync(string roomEmail, ValidatedMailbox? room, string city, string building, int capacity,
            string floor, string floorLabel, string displayDevice, string videoDevice, string countryOrRegion, string state, string timezone,
            CancellationToken cancellationToken)
        {
            FinderCalls.Add(roomEmail);
            Rooms.Add(room);
            FinderTokens.Add(cancellationToken);
            return Task.FromResult(Result(roomEmail));
        }

        public Task<RoomOperationResult> SetRoomTypeAsync(string roomEmail, ValidatedMailbox? room, RoomType roomType, string timezone,
            string site = "none", string? arbiter = null, bool removeExistingPermissions = false)
        {
            TypeCalls.Add(roomEmail);
            TypesApplied.Add(roomType);
            Rooms.Add(room);
            return Task.FromResult(Result(roomEmail));
        }
    }

    // A fake PP service overriding the two virtual seam methods to a scripted verdict.
    // EvalCount records how many times the resolve seam is hit - the anti-double-check probe:
    // exactly one protection evaluation must occur per processed row.
    private sealed class FakePpService : ProtectedPrincipalService
    {
        /// <summary>
        /// The mailbox GUID a resolved row carries. aud-a2d: the default used to be NotFound, which
        /// the old gate allowed; it now refuses (no room to bind the write to), so an ordinary row is a
        /// resolved, unprotected room with a mailbox.
        /// </summary>
        public static readonly Guid RoomGuid = Guid.Parse("5b5b5b5b-0000-4000-8000-000000000001");

        public ProtectedPrincipalService.ResolutionStatus Status = ResolutionStatus.Resolved;
        public ProtectedPrincipalResult Verdict = ProtectedPrincipalResult.NotProtected();
        public int EvalCount;
        public int CheckCount;

        /// <summary>Whether Exchange knows the row's address as a synced room mailbox; false is "no such recipient".</summary>
        public bool ExchangeKnows = true;

        public FakePpService(IWebHostEnvironment env, IConfiguration config, ModuleConfigService moduleConfig,
            ProtectedPrincipalRepository repo, DelineaService delinea)
            : base(env, config, moduleConfig, repo, delinea, NullLogger<ProtectedPrincipalService>.Instance)
        { }

        /// <summary>Exchange, as the room binder asks it: every row a synced room mailbox, unless told it knows none.</summary>
        public IIdentityResolver Exchange()
        {
            var resolver = Substitute.For<IIdentityResolver>();
            resolver.ResolveRecipientAsync(Arg.Any<string>()).Returns(call => ExchangeKnows
                ? new ResolvedRecipient(call.Arg<string>(), "ext-room", "UserMailbox", ExistsOnPrem: true, ExchangeGuid: RoomGuid,
                    RecipientTypeDetails: "RoomMailbox")
                : null);
            return resolver;
        }

        // Scripts the seam the room binder calls for a synced room (docs/ProtectedPrincipalIdentifiers-Plan.md D.2): the
        // shared SID binder. EvalCount records how many times it is reached - one binding per row.
        public override Task<(ResolvedDirectoryPrincipal? principal, ResolutionStatus status)> BindSyncedRecipientAsync(
            string identity, ResolvedRecipient recipient)
        {
            EvalCount++;
            ResolvedDirectoryPrincipal? p = Status == ResolutionStatus.Resolved
                ? new ResolvedDirectoryPrincipal("AD", identity, identity, identity, identity, null, "guid", null, RoomGuid)
                : null;
            return Task.FromResult((p, Status));
        }

        // Never reached: protected principals do not apply to Conference Rooms (owner ruling 2026-11-03). Counted so a
        // test can say so.
        public override Task<ProtectedPrincipalResult> CheckAsync(ResolvedDirectoryPrincipal target)
        {
            CheckCount++;
            return Task.FromResult(Verdict);
        }
    }

    private sealed class Fixture
    {
        public required FakeRoomOps Rooms { get; init; }
        public required FakePpService Pp { get; init; }
        public required AuditService Audit { get; init; }
        public required EmailService Email { get; init; }
        public required SectionAccessService SectionAccess { get; init; }
        public required ModuleEnablementService Enablement { get; init; }
        public required JobAuthorization Authorization { get; init; }
        public required ConferenceRoomBulkProcessor Processor { get; init; }

        /// <summary>One row as the runner runs it: its authorization check, then the processor's refusal or its work.</summary>
        public async Task<BulkJobRowOutcome> RowAsync(BulkJob job, int row) =>
            Authorization.Check(job) is { } refusal
                ? Processor.RefuseRow(job, row, refusal)
                : await Processor.ProcessRowAsync(job, row, CancellationToken.None);
    }

    private Fixture CreateFixture(string[]? allowedGroups = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:LogRoot"] = _tempDir,
            ["Email:AdminNotificationEmail"] = "", // email is a no-op sink; we assert via substitute
            ["Security:AllowedGroups:0"] = Group,
            ["Delinea:SecretServerUrl"] = "https://fake.local", // DelineaService ctor requires it; unused (PP is faked)
        }).Build();

        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(_tempDir);

        var catalog = new Modules.ModuleCatalog();
        var store = TestConfigStore.Create(_tempDir);
        var moduleConfig = new ModuleConfigService(catalog, env, TestConfigStore.CreateModuleConfig(_tempDir), NullLogger<ModuleConfigService>.Instance);

        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(new HttpClient());
        var extLog = new ExtendedLogService(config, env, TestConfigStore.CreateAppSettings(_tempDir), NullLogger<ExtendedLogService>.Instance);
        var jsonlLog = new JsonlLogService(config, NullLogger<JsonlLogService>.Instance);
        var trace = new OperationTraceService(config, jsonlLog);
        var delinea = new DelineaService(httpClientFactory, TestVault.From(config), NullLogger<DelineaService>.Instance, extLog, trace);

        var sectionAccess = new SectionAccessService(config, NullLogger<SectionAccessService>.Instance, env, catalog, new SectionAccessRepository(store));
        // Seed section access so ConferenceRooms allows the fixture's group.
        new SectionAccessRepository(store).SaveAll(new Dictionary<string, string[]>
        {
            ["ConferenceRooms"] = allowedGroups ?? [Group]
        });

        var pp = new FakePpService(env, config, moduleConfig, TestConfigStore.CreateProtectedPrincipal(_tempDir), delinea);
        var binder = new ConferenceRoomBinder(pp.Exchange(), pp, NullLogger<ConferenceRoomBinder>.Instance);
        // The usage sink is passed explicitly as null: the proxy generator binds constructors by
        // exact arity and does not fill in the optional third parameter.
        var audit = Substitute.ForPartsOf<AuditService>(jsonlLog, trace, null);
        var email = Substitute.ForPartsOf<EmailService>(config, NullLogger<EmailService>.Instance);
        var rooms = new FakeRoomOps();

        var enablement = new ModuleEnablementService(catalog, env, moduleConfig,
            TestConfigStore.CreateModuleEnablement(_tempDir), config, NullLogger<ModuleEnablementService>.Instance);
        // The fixture represents a normally running module. A fresh enablement store has no
        // row for Conference Rooms, which reads as disabled.
        enablement.SaveEnablement(new Dictionary<string, bool>
        {
            [ConferenceRoomBulkProcessor.ModuleName] = true,
            // IsModuleEnabled cascades through DependsOn, and Conference Rooms depends on
            // ExchangeOnline - so the parent has to be on for the child to be effectively on.
            ["ExchangeOnline"] = true,
        });

        var processor = new ConferenceRoomBulkProcessor(rooms, binder, trace, audit, email,
            NullLogger<ConferenceRoomBulkProcessor>.Instance, CancelRequests, JobRows);

        return new Fixture
        {
            Rooms = rooms,
            Pp = pp,
            Audit = audit,
            Email = email,
            SectionAccess = sectionAccess,
            Enablement = enablement,
            Authorization = new JobAuthorization(catalog, enablement, sectionAccess, NullLogger<JobAuthorization>.Instance),
            Processor = processor,
        };
    }

    private static BulkJob FinderJob(string authRoles = Group, params string[] emails)
    {
        var rows = emails.Select(e => new FinderCsvRow { Email = e, Building = "B", Capacity = 1 }).ToList();
        return MakeJob(ConferenceRoomJobPayload.FinderJobType,
            new ConferenceRoomJobPayload { Kind = ConferenceRoomJobPayload.FinderJobType, FinderRows = rows }, authRoles);
    }

    private static BulkJob TypeJob(string authRoles = Group, params string[] emails)
    {
        var rows = emails.Select(e => new TypeCsvRow { Email = e, Type = "Standard" }).ToList();
        return MakeJob(ConferenceRoomJobPayload.TypeJobType,
            new ConferenceRoomJobPayload { Kind = ConferenceRoomJobPayload.TypeJobType, TypeRows = rows }, authRoles);
    }

    private static BulkJob MakeJob(string jobType, ConferenceRoomJobPayload payload, string authRoles)
    {
        var groups = authRoles.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var snap = new JobAuthorizationSnapshot { Section = "ConferenceRooms", RoleClaims = groups, AuthorizedGroups = groups };
        return new BulkJob
        {
            Id = "j1",
            ModuleId = "ConferenceRooms",
            JobType = jobType,
            Status = BulkJobStatus.Running,
            SubmittedBy = "jdoe",
            SubmittedIp = "10.0.0.9",
            Ticket = "INC1",
            AuthSnapshotJson = snap.ToJson(),
            PayloadJson = JsonSerializer.Serialize(payload),
            SubmittedAtUtc = DateTime.UtcNow
        };
    }

    /// <summary>kd-58 A9. The job store's cancel flag, as the processor reads it: no cancel requested unless a test says so.</summary>
    private IBulkJobCancelRequests CancelRequests { get; } = Substitute.For<IBulkJobCancelRequests>();

    /// <summary>The job store's rows, as the processor reads them for its completion notice: the rows a test recorded.</summary>
    private StoredRows JobRows { get; } = new();

    private sealed class StoredRows : IBulkJobRows
    {
        public List<BulkJobRow> Recorded { get; } = [];

        /// <summary>When set, the store fails the read with this.</summary>
        public Exception? Fails { get; set; }

        public int Reads { get; private set; }

        public IReadOnlyList<BulkJobRow> GetRows(string jobId)
        {
            Reads++;
            return Fails is { } failure ? throw failure : Recorded.Where(row => row.JobId == jobId).ToList();
        }
    }

    // kd-58 A9. A Room Finder row hands the job's token to the room service - its steps before Set-Place take it.
    [Fact]
    public async Task AFinderRow_HandsTheJobsTokenToTheRoomService()
    {
        var f = CreateFixture();
        using var job = new CancellationTokenSource();

        await f.Processor.ProcessRowAsync(FinderJob(Group, "room1@x"), 0, job.Token);

        Assert.Equal(job.Token, Assert.Single(f.Rooms.FinderTokens));
    }

    // kd-58 A9, kd-57's rule at the processor: a cancellation the job did not ask for - the room service ends a row so while the
    // job's token is live - is a row that failed, in its own words, as before; only a cancel of the job's own token goes on
    // to the runner as one.
    [Fact]
    public async Task AFinderRowsCancellation_TheJobDidNotAskFor_IsARowThatFailed()
    {
        var f = CreateFixture();
        f.Rooms.Result = _ => throw new OperationCanceledException("the sign-in was abandoned");
        using var job = new CancellationTokenSource();

        var outcome = await f.Processor.ProcessRowAsync(FinderJob(Group, "room1@x"), 0, job.Token);

        Assert.Equal(BulkJobRowStatus.Failed, outcome.Status);
        Assert.Equal("the sign-in was abandoned", outcome.Message);
        f.Audit.Received().LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetMetadata_Bulk",
            "room1@x", false, "INC1", errorDetail: "the sign-in was abandoned", oldValues: Arg.Any<Dictionary<string, object?>?>(),
            newValues: Arg.Any<Dictionary<string, object?>?>(), extra: Arg.Is<Dictionary<string, object?>?>(x => x == null || !x.ContainsKey("result")));
    }

    [Fact]
    public async Task Finder_HappyPath_AppliesRow_AuditsSuccess()
    {
        var f = CreateFixture();
        var job = FinderJob(Group, "room1@x");

        var outcome = await f.Processor.ProcessRowAsync(job, 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        Assert.Equal(["room1@x"], f.Rooms.FinderCalls);
        // Exactly one binding per row - the consolidation guarantee - and no protection check.
        Assert.Equal(1, f.Pp.EvalCount);
        Assert.Equal(0, f.Pp.CheckCount);
        f.Audit.Received().LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetMetadata_Bulk",
            "room1@x", true, "INC1", errorDetail: Arg.Any<string?>(), oldValues: Arg.Any<Dictionary<string, object?>?>(), newValues: Arg.Any<Dictionary<string, object?>?>(),
            extra: Arg.Any<Dictionary<string, object?>?>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARow_IsWrittenToTheRoomTheBinderBoundForIt_AndTheAuditRecordsIt(bool finder)
    {
        // aud-a2d. The row's room operation is handed the binder's room, not row.Email, and the row's
        // audit keeps the typed target while recording the identity written.
        var f = CreateFixture();
        var job = finder ? FinderJob(Group, "room1@x") : TypeJob(Group, "room1@x");

        var outcome = await f.Processor.ProcessRowAsync(job, 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        Assert.Equal(FakePpService.RoomGuid, Assert.Single(f.Rooms.Rooms)!.ExchangeGuid);
        f.Audit.Received().LogConferenceRoomAction("jdoe", "10.0.0.9",
            finder ? "ConferenceRooms_SetMetadata_Bulk" : "ConferenceRooms_SetType_Bulk",
            "room1@x", true, "INC1", errorDetail: Arg.Any<string?>(), oldValues: Arg.Any<Dictionary<string, object?>?>(),
            newValues: Arg.Any<Dictionary<string, object?>?>(),
            extra: Arg.Is<Dictionary<string, object?>?>(x =>
                x != null && Equals(x[ValidatedMailbox.AuditKey], FakePpService.RoomGuid.ToString("D"))));
    }

    [Fact]
    public async Task ARowNeitherDirectoryKnows_HasNoRoomToBindTo_IsDeniedAndNotApplied()
    {
        // NotFound used to reach the write (the old fixture default); with nothing resolved there is
        // no room to bind it to, so the row is refused and audited as a refusal.
        var f = CreateFixture();
        f.Pp.ExchangeKnows = false;
        var job = FinderJob(Group, "ghost@x");

        var outcome = await f.Processor.ProcessRowAsync(job, 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Failed, outcome.Status);
        Assert.Equal("Room 'ghost@x' not found.", outcome.Message);
        Assert.Empty(f.Rooms.FinderCalls);
        f.Audit.Received().LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetMetadata_Bulk",
            "ghost@x", false, "INC1", errorDetail: Arg.Any<string?>(), oldValues: Arg.Any<Dictionary<string, object?>?>(), newValues: Arg.Any<Dictionary<string, object?>?>(),
            // A refused row wrote nothing and found nothing in place: its only extra fields say so.
            extra: Arg.Is<Dictionary<string, object?>?>(e => e != null && e.Count == 2 && Equals(e[ConferenceRoomService.PartiallyWrittenAuditKey], false)
                && ((string[])e[ConferenceRoomService.AlreadyInPlaceAuditKey]!).Length == 0));
    }

    [Fact]
    public async Task Type_HappyPath_AppliesRow()
    {
        var f = CreateFixture();
        var job = TypeJob(Group, "room1@x");

        var outcome = await f.Processor.ProcessRowAsync(job, 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        Assert.Equal(["room1@x"], f.Rooms.TypeCalls);
    }

    [Fact]
    public async Task ATypeRowOnASyncedRoom_AuditsItsOnPremisesSideOnARowOfItsOwn_AndFilesAnUnknownOutcomeUndetermined()
    {
        // The row's own audit row, filed Undetermined when the on-premises outcome is not known, and a second row for the
        // on-premises side, naming the object the write was sent to and not one written.
        const string Said = "Configured as Standard in Exchange Online. Whether the room type was written on-premises is not known: stand-in.";
        const string Sent = "5a5a5a5a-0000-4000-8000-000000000001";
        var f = CreateFixture();
        f.Rooms.Result = email => new RoomOperationResult
        {
            Email = email,
            Success = false,
            Partial = true,
            Undetermined = true,
            Message = Said,
            OnPremRoomType = new RoomTypeOnPremOutcome(RoomTypeOnPremState.Unknown, Sent: true, "stand-in", Sent),
        };

        var outcome = await f.Processor.ProcessRowAsync(TypeJob(Group, "room1@x"), 0, CancellationToken.None);

        // Counted with the partial rows, the job having no status for it, and saying in words that it is not one. The audit
        // rows carry the result's own message, without the row's opening.
        Assert.Equal(BulkJobRowStatus.Partial, outcome.Status);
        Assert.Equal($"Outcome unknown (counted as partial). {Said}", outcome.Message);
        f.Audit.Received(2).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", false, "INC1", errorDetail: Arg.Any<string?>(), oldValues: Arg.Any<Dictionary<string, object?>?>(),
            newValues: Arg.Any<Dictionary<string, object?>?>(), extra: Arg.Any<Dictionary<string, object?>?>());
        f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", false, "INC1", errorDetail: Said, oldValues: Arg.Any<Dictionary<string, object?>?>(),
            newValues: Arg.Any<Dictionary<string, object?>?>(),
            extra: Arg.Is<Dictionary<string, object?>?>(e => e != null && (string?)e["result"] == "Undetermined" && !e.ContainsKey(ConferenceRoomService.SideAuditKey)));
        f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", false, "INC1", errorDetail: "stand-in", oldValues: Arg.Any<Dictionary<string, object?>?>(),
            newValues: Arg.Any<Dictionary<string, object?>?>(),
            extra: Arg.Is<Dictionary<string, object?>?>(e => e != null && (string?)e["result"] == "Undetermined"
                && (string?)e[ConferenceRoomService.SideAuditKey] == ConferenceRoomService.OnPremisesSide
                && (string?)e[ConferenceRoomService.AttemptedDirectoryObjectAuditKey] == Sent
                && !e.ContainsKey(ValidatedMailbox.DirectoryAuditKey)));
    }

    [Fact]
    public async Task ATypeRowWhoseMailTipWasNotReadOnPremises_IsAPartialRow_NotAnUnknownOne_AndItsAuditRowsSayNotRead()
    {
        // The mail tip of a synced room could not be read on-premises, so it was not checked: the row is partial, as any
        // row with a step that did not complete, and is not labelled as one whose outcome is not known - nothing was sent.
        const string NotChecked = "The mail tip was not checked - it could not be read on-premises: stand-in. Exchange Online currently shows none; it can be behind. "
            + "Re-apply once on-premises Exchange answers for the room.";
        const string Said = "Configured as Standard in Exchange Online. " + NotChecked + " The room type was written on-premises.";
        const string Written = "5a5a5a5a-0000-4000-8000-000000000001";
        var f = CreateFixture();
        f.Rooms.Result = email => new RoomOperationResult
        {
            Email = email,
            Success = false,
            Partial = true,
            ConfirmedWrite = true,
            Message = Said,
            MailTip = new RoomMailTipChange(RoomMailTipAction.NotChecked, null, null, OnPremises: true),
            MailTipOutcome = RoomMailTipOutcome.NotKnown,
            OnPremMailTip = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotRead, Sent: false, NotChecked, null),
            OnPremRoomType = new RoomTypeOnPremOutcome(RoomTypeOnPremState.Written, Sent: true, null, Written),
        };

        var outcome = await f.Processor.ProcessRowAsync(TypeJob(Group, "room1@x"), 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Partial, outcome.Status);
        Assert.Equal(Said, outcome.Message);
        // The row's own audit row carries the result's message, and is not filed Undetermined.
        f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", false, "INC1", errorDetail: Said, oldValues: Arg.Is<Dictionary<string, object?>?>(o => o == null),
            newValues: Arg.Is<Dictionary<string, object?>?>(n => n != null && !n.ContainsKey(ConferenceRoomService.MailTipAuditKey)),
            extra: Arg.Is<Dictionary<string, object?>?>(e => e == null || (!e.ContainsKey("result") && !e.ContainsKey(ConferenceRoomService.SideAuditKey))));
        // The mail tip's own row: not read, nothing sent, whether a change was due not known, and no mail tip value.
        f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", false, "INC1", errorDetail: NotChecked, oldValues: Arg.Is<Dictionary<string, object?>?>(o => o == null),
            newValues: Arg.Is<Dictionary<string, object?>?>(n => n != null && !n.ContainsKey(ConferenceRoomService.MailTipAuditKey)),
            extra: Arg.Is<Dictionary<string, object?>?>(e => e != null
                && (string?)e[ConferenceRoomService.SideWriteAuditKey] == ConferenceRoomService.MailTipSideWrite
                && (string?)e[ConferenceRoomService.SideStateAuditKey] == "NotRead"
                && (string?)e[ConferenceRoomService.MailTipChangeAuditKey] == "NotKnown"
                && Equals(e["mutationAttempted"], false)
                && !e.ContainsKey("result")));
    }

    [Fact]
    public async Task ATypeRowWhoseMailTipIsNotManagedHere_ForATypeWithNone_IsASuccess_AndItsMailTipRowIsNotAFailure()
    {
        // No on-premises Exchange server is set: a synced room's mail tip is not managed here. For a type that has none
        // the row is a success, and the mail tip's own row says that in a field of its own - it is not an error.
        const string NotManaged = "The mail tip is not managed here, because no on-premises Exchange server is set (OnPremExchange:ServerUri): "
            + "Exchange Online currently shows none, and a mail tip left from an earlier room type must be cleared by hand.";
        const string Said = "Configured as Standard. " + NotManaged + " The room type was written on-premises.";
        const string Written = "5a5a5a5a-0000-4000-8000-000000000001";
        var f = CreateFixture();
        f.Rooms.Result = email => new RoomOperationResult
        {
            Email = email,
            Success = true,
            Message = Said,
            MailTip = new RoomMailTipChange(RoomMailTipAction.NotManaged, null, null, OnPremises: true),
            MailTipOutcome = RoomMailTipOutcome.NotManaged,
            OnPremMailTip = new RoomTypeOnPremOutcome(RoomTypeOnPremState.NotManaged, Sent: false, NotManaged, null),
            OnPremRoomType = new RoomTypeOnPremOutcome(RoomTypeOnPremState.Written, Sent: true, null, Written),
        };

        var outcome = await f.Processor.ProcessRowAsync(TypeJob(Group, "room1@x"), 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        Assert.Equal(Said, outcome.Message);
        // Three rows, none of them a failure: the row's own, the mail tip's and the tag's.
        f.Audit.Received(3).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", true, "INC1", errorDetail: Arg.Any<string?>(), oldValues: Arg.Any<Dictionary<string, object?>?>(),
            newValues: Arg.Any<Dictionary<string, object?>?>(), extra: Arg.Any<Dictionary<string, object?>?>());
        f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", true, "INC1", errorDetail: Arg.Is<string?>(e => e == null), oldValues: Arg.Is<Dictionary<string, object?>?>(o => o == null),
            newValues: Arg.Is<Dictionary<string, object?>?>(n => n != null && !n.ContainsKey(ConferenceRoomService.MailTipAuditKey)),
            extra: Arg.Is<Dictionary<string, object?>?>(e => e != null
                && (string?)e[ConferenceRoomService.SideWriteAuditKey] == ConferenceRoomService.MailTipSideWrite
                && (string?)e[ConferenceRoomService.SideStateAuditKey] == "NotManaged"
                && (string?)e[ConferenceRoomService.MailTipChangeAuditKey] == "NotManaged"
                && (string?)e[ConferenceRoomService.MailTipNotManagedAuditKey] == NotManaged
                && Equals(e["mutationAttempted"], false)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATypeRowThatReplacedAMailTip_FilesWhatTheRoomHeld_AsTheOldValue_OnTheRowOfTheSideItIsWrittenOn(bool onPremises)
    {
        const string Held = "Closed for renovation until March";
        const string Set = "This is a video conference room.";
        const string Written = "5a5a5a5a-0000-4000-8000-000000000001";
        var f = CreateFixture();
        f.Rooms.Result = email => new RoomOperationResult
        {
            Email = email,
            Success = true,
            Message = "Configured as Video.",
            MailTip = new RoomMailTipChange(RoomMailTipAction.Replace, Held, Set, onPremises),
            MailTipOutcome = RoomMailTipOutcome.Made,
            OnPremMailTip = onPremises ? new RoomTypeOnPremOutcome(RoomTypeOnPremState.Written, Sent: true, null, Written) : null,
            OnPremRoomType = onPremises ? new RoomTypeOnPremOutcome(RoomTypeOnPremState.Written, Sent: true, null, Written) : null,
        };

        var outcome = await f.Processor.ProcessRowAsync(TypeJob(Group, "room1@x"), 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        // One row carries the mail tip's old and new values: the row's own for a room that is not synced, the
        // on-premises mail tip's for a synced one. Every other row of the apply carries neither.
        var rows = onPremises ? 3 : 1;
        f.Audit.Received(rows).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", true, "INC1", errorDetail: Arg.Any<string?>(), oldValues: Arg.Any<Dictionary<string, object?>?>(),
            newValues: Arg.Any<Dictionary<string, object?>?>(), extra: Arg.Any<Dictionary<string, object?>?>());
        f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", true, "INC1", errorDetail: Arg.Any<string?>(),
            oldValues: Arg.Is<Dictionary<string, object?>?>(o => o != null && (string?)o[ConferenceRoomService.MailTipAuditKey] == Held),
            newValues: Arg.Is<Dictionary<string, object?>?>(n => n != null && (string?)n[ConferenceRoomService.MailTipAuditKey] == Set && (string?)n["roomType"] == "Standard"),
            extra: Arg.Is<Dictionary<string, object?>?>(e => e != null && (string?)e[ConferenceRoomService.MailTipChangeAuditKey] == "Made"
                && (onPremises
                    ? (string?)e[ConferenceRoomService.SideWriteAuditKey] == ConferenceRoomService.MailTipSideWrite
                    : !e.ContainsKey(ConferenceRoomService.SideAuditKey))));
        f.Audit.Received(rows - 1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", true, "INC1", errorDetail: Arg.Any<string?>(),
            oldValues: Arg.Is<Dictionary<string, object?>?>(o => o == null),
            newValues: Arg.Is<Dictionary<string, object?>?>(n => n != null && !n.ContainsKey(ConferenceRoomService.MailTipAuditKey)),
            extra: Arg.Any<Dictionary<string, object?>?>());
    }

    [Fact]
    public async Task ATypeRowRefusedBeforeAnyWrite_IsAuditedAsNothingSent_OnOneRow()
    {
        const string Refusal = "On-prem AD credential is not configured for Conference Rooms. Nothing was written.";
        var f = CreateFixture();
        f.Rooms.Result = email => new RoomOperationResult
        {
            Email = email,
            Success = false,
            Message = Refusal,
            RefusedBeforeWrite = ConferenceRoomService.OnPremPreflightRefusalStep,
        };

        var outcome = await f.Processor.ProcessRowAsync(TypeJob(Group, "room1@x"), 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Failed, outcome.Status);
        f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", false, "INC1", errorDetail: Refusal, oldValues: Arg.Any<Dictionary<string, object?>?>(),
            newValues: Arg.Any<Dictionary<string, object?>?>(),
            extra: Arg.Is<Dictionary<string, object?>?>(e => e != null
                && (string?)e["refusedAt"] == ConferenceRoomService.OnPremPreflightRefusalStep && Equals(e["mutationAttempted"], false)));
    }

    [Fact]
    public async Task ATypeRowWhoseTypeDoesNotParse_IsRefused_SayingNothingWasWritten()
    {
        // aud-a2y (3). Refused before the service is called, so its message - on the row and in its audit - ends "Nothing
        // was written.", as every refusal the service decides before a write does (aud-a2w).
        const string refusal = "Invalid type: Boardroom. Nothing was written.";
        var f = CreateFixture();
        var job = MakeJob(ConferenceRoomJobPayload.TypeJobType, new ConferenceRoomJobPayload
        {
            Kind = ConferenceRoomJobPayload.TypeJobType,
            TypeRows = [new TypeCsvRow { Email = "room1@x", Type = "Boardroom" }],
        }, Group);

        var outcome = await f.Processor.ProcessRowAsync(job, 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Failed, outcome.Status);
        Assert.Equal(refusal, outcome.Message);
        Assert.Empty(f.Rooms.TypeCalls);
        f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", false, "INC1", errorDetail: refusal, oldValues: Arg.Any<Dictionary<string, object?>?>(),
            newValues: Arg.Any<Dictionary<string, object?>?>(), extra: Arg.Any<Dictionary<string, object?>?>());
    }

    [Theory]
    [InlineData("4")]
    [InlineData("9")]
    [InlineData("Video,Restricted")]
    public async Task ATypeRowGivenANumberOrACommaList_IsRefused_NotApplied(string type)
    {
        // kd-28. Enum.TryParse took each of these: "4" as CEO, which removes every existing calendar permission; "9" as an
        // undefined type, written to CustomAttribute9 as "RoomType:9"; "Video,Restricted" as Exception. A type is its name.
        var refusal = $"Invalid type: {type}. Nothing was written.";
        var f = CreateFixture();

        var outcome = await f.Processor.ProcessRowAsync(TypeRowJob(type), 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Failed, outcome.Status);
        Assert.Equal(refusal, outcome.Message);
        Assert.Empty(f.Rooms.TypeCalls);
        f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk",
            "room1@x", false, "INC1", errorDetail: refusal, oldValues: Arg.Any<Dictionary<string, object?>?>(),
            newValues: Arg.Any<Dictionary<string, object?>?>(), extra: Arg.Any<Dictionary<string, object?>?>());
    }

    [Fact]
    public async Task ATypeRowGivenAName_IsApplied_CaseIgnoredAsBefore()
    {
        var f = CreateFixture();

        var outcome = await f.Processor.ProcessRowAsync(TypeRowJob("ceo"), 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        Assert.Equal([RoomType.CEO], f.Rooms.TypesApplied);
    }

    private static BulkJob TypeRowJob(string type) => MakeJob(ConferenceRoomJobPayload.TypeJobType, new ConferenceRoomJobPayload
    {
        Kind = ConferenceRoomJobPayload.TypeJobType,
        TypeRows = [new TypeCsvRow { Email = "room1@x", Type = type }],
    }, Group);

    [Fact]
    public async Task Finder_AProtectedRoom_IsApplied_WithNoUser_AndNoCheckRuns()
    {
        // docs/ProtectedPrincipalIdentifiers-Plan.md S4: protected principals do not apply to Conference Rooms (owner ruling
        // 2026-11-03). A bulk row runs under no operator, and needs none: a room the rules would call protected is written
        // like any other, and the check is never asked.
        var f = CreateFixture();
        f.Pp.Verdict = ProtectedPrincipalResult.Protected("matched", "Users");
        var job = FinderJob(Group, "ceo@x");

        var outcome = await f.Processor.ProcessRowAsync(job, 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        Assert.Equal(["ceo@x"], f.Rooms.FinderCalls);
        Assert.Equal(0, f.Pp.CheckCount);
        f.Audit.Received().LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetMetadata_Bulk",
            "ceo@x", true, "INC1", errorDetail: Arg.Any<string?>(), oldValues: Arg.Any<Dictionary<string, object?>?>(), newValues: Arg.Any<Dictionary<string, object?>?>(),
            extra: Arg.Is<Dictionary<string, object?>?>(x => x != null && !x.ContainsKey("protectedPrincipalServiced")));
    }

    [Fact]
    public async Task Type_AProtectedRoom_IsApplied_WithNoUser_AndNoCheckRuns()
    {
        var f = CreateFixture();
        f.Pp.Verdict = ProtectedPrincipalResult.Protected("matched", "Users");
        var job = TypeJob(Group, "ceo@x");

        var outcome = await f.Processor.ProcessRowAsync(job, 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        Assert.Equal(["ceo@x"], f.Rooms.TypeCalls);
        Assert.Equal(0, f.Pp.CheckCount);
    }

    [Theory]
    [InlineData(ProtectedPrincipalService.ResolutionStatus.Unavailable)]
    [InlineData(ProtectedPrincipalService.ResolutionStatus.Ambiguous)]
    public async Task ARoomWhoseAccountCannotBeBound_IsRefused_NotApplied(ProtectedPrincipalService.ResolutionStatus status)
    {
        var f = CreateFixture();
        f.Pp.Status = status;
        var job = FinderJob(Group, "room1@x");

        var outcome = await f.Processor.ProcessRowAsync(job, 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Failed, outcome.Status);
        Assert.Empty(f.Rooms.FinderCalls);
    }

    [Fact]
    public async Task AuthSnapshotLacksAccess_FailsClosed_NotApplied()
    {
        var f = CreateFixture(allowedGroups: [OtherGroup]);
        var job = FinderJob(Group, "room1@x"); // the snapshot's group is not one the section allows

        var outcome = await f.RowAsync(job, 0);

        Assert.Equal(BulkJobRowStatus.Failed, outcome.Status);
        Assert.Equal(Denied, outcome.Message);
        Assert.Empty(f.Rooms.FinderCalls);
        AssertRefusalAudited(f, "room1@x", "INC1", DeniedAudit);
    }

    // The ticket is said before the access, the page's order; a disabled module is said before either.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedRowOfAJobWithNoTicket_SaysTheModuleIsOff_OrElseTheTicket(bool disabled)
    {
        var f = CreateFixture(allowedGroups: [OtherGroup]);
        if (disabled)
            f.Enablement.SaveEnablement(new Dictionary<string, bool> { [ConferenceRoomBulkProcessor.ModuleName] = false, ["ExchangeOnline"] = true });
        var job = WithTicket(FinderJob(Group, "room1@x"), null);

        var outcome = await f.RowAsync(job, 0);

        Assert.Equal(BulkJobRowStatus.Failed, outcome.Status);
        Assert.Equal(disabled ? Disabled : $"{TicketGate.RequiredMessage}. Nothing was written.", outcome.Message);
        Assert.Empty(f.Rooms.FinderCalls);
        AssertRefusalAudited(f, "room1@x", "", outcome.Message!);
    }

    private static void AssertRefusalAudited(Fixture f, string target, string ticket, string error) =>
        f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetMetadata_Bulk",
            target, false, ticket, errorDetail: error, oldValues: Arg.Any<Dictionary<string, object?>?>(), newValues: Arg.Any<Dictionary<string, object?>?>(),
            extra: Arg.Any<Dictionary<string, object?>?>());

    private static BulkJob WithTicket(BulkJob job, string? ticket, string? id = null, string? snapshot = null) => new()
    {
        Id = id ?? job.Id,
        ModuleId = job.ModuleId,
        JobType = job.JobType,
        Status = BulkJobStatus.Queued,
        SubmittedBy = job.SubmittedBy,
        SubmittedIp = job.SubmittedIp,
        Ticket = ticket,
        AuthSnapshotJson = snapshot ?? job.AuthSnapshotJson,
        PayloadJson = job.PayloadJson,
        SubmittedAtUtc = job.SubmittedAtUtc,
    };

    // -------------------------------------------------------------------------
    // Through the real runner, over the real authorization check and its stores
    // -------------------------------------------------------------------------

    private (BulkJobService Runner, BulkJobRepository Repository) Runner(Fixture f)
    {
        var factory = new SqliteConnectionFactory(Path.Combine(_tempDir, $"jobs-{Guid.NewGuid():N}.db"));
        new JobStoreMigrator(factory).Migrate();
        var repository = new BulkJobRepository(factory);
        var provider = new ServiceCollection().AddScoped(_ => f.Processor).BuildServiceProvider();
        var runner = new BulkJobService(provider.GetRequiredService<IServiceScopeFactory>(), repository,
            new BulkJobProcessorRegistry([new(ConferenceRoomBulkProcessor.ModuleName, typeof(ConferenceRoomBulkProcessor))]),
            f.Authorization, new ConfigurationBuilder().Build(), NullLogger<BulkJobService>.Instance);
        return (runner, repository);
    }

    private void BreakStore(bool enablement)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_tempDir, "exchangeadmin.db"),
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = enablement ? "DROP TABLE module_enablement;" : "DROP TABLE section_access;";
        command.ExecuteNonQuery();
    }

    [Theory]
    [InlineData("disabled", Disabled, Disabled)]
    [InlineData("access-removed", Denied, DeniedAudit)]
    [InlineData("unreadable-enablement", Disabled, Disabled)]
    [InlineData("unreadable-sections", Denied, DeniedAudit)]
    public async Task Runner_AJobThatMayNoLongerRunAfterItsFirstRow_WritesNoMoreRooms(string mode, string reason, string audited)
    {
        var f = CreateFixture();
        var (runner, repository) = Runner(f);
        var job = WithTicket(FinderJob(Group, "room1@x", "room2@x", "room3@x"), "INC1", Guid.NewGuid().ToString("N"));
        repository.Insert(job);
        var taken = false;
        runner.JobChanged += id =>
        {
            if (taken || repository.Get(id)!.ProcessedRows != 1)
                return;
            taken = true;
            if (mode == "disabled")
                f.Enablement.SaveEnablement(new Dictionary<string, bool> { [ConferenceRoomBulkProcessor.ModuleName] = false, ["ExchangeOnline"] = true });
            else if (mode == "access-removed")
                new SectionAccessRepository(TestConfigStore.Create(_tempDir)).SaveAll(new Dictionary<string, string[]> { ["ConferenceRooms"] = [OtherGroup] });
            else
                BreakStore(enablement: mode == "unreadable-enablement");
        };

        await runner.DrainQueueAsync(TestContext.Current.CancellationToken);

        var done = repository.Get(job.Id)!;
        Assert.True(taken);
        Assert.Equal(["room1@x"], f.Rooms.FinderCalls);
        Assert.Equal((BulkJobStatus.Completed, 3, 1, 2), (done.Status, done.ProcessedRows, done.SuccessCount, done.FailedCount));
        Assert.Equal([("room2@x", reason), ("room3@x", reason)], runner.GetRows(job.Id).Skip(1).Select(row => (row.Target, row.Message!)));
        AssertRefusalAudited(f, "room2@x", "INC1", audited);
        AssertRefusalAudited(f, "room3@x", "INC1", audited);
        // One room was written before the others were refused: the job is mailed PARTIAL, never FAILED.
        await AssertStatedNotice(f, "ConferenceRooms_SetMetadata_Bulk", ConferenceRoomService.PartialNotice, "1 succeeded, 0 partial, 2 failed of 3 (Completed).");
    }

    // The job's completion notice, sent once as a notice of a stated outcome, with its summary as its result and its error.
    private static async Task AssertStatedNotice(Fixture f, string action, ModuleNoticeState state, string? summary = null)
    {
        await f.Email.Received(1).SendModuleNotificationAsync(Arg.Any<string>(), "jdoe", "10.0.0.9", action, state, "INC1",
            Arg.Is<IReadOnlyDictionary<string, string>>(d => summary == null || d["Result"] == summary), summary ?? Arg.Any<string?>());
        await f.Email.DidNotReceiveWithAnyArgs().SendAdminNotificationAsync(default!, default!, default!, default, default!, default!, default, default);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{not-json")]
    [InlineData("{\"Section\":\"Comms10k\",\"RoleClaims\":[\"S-1-5-21-100-200-300-4001\"],\"AuthorizedGroups\":[\"S-1-5-21-100-200-300-4001\"]}")]
    public async Task Runner_AJobWithNoUsableSnapshot_IsRefusedOnEveryRow(string? snapshot)
    {
        var f = CreateFixture();
        var (runner, repository) = Runner(f);
        var queued = WithTicket(FinderJob(Group, "room1@x", "room2@x"), "INC1", Guid.NewGuid().ToString("N"));
        var job = new BulkJob
        {
            Id = queued.Id,
            ModuleId = queued.ModuleId,
            JobType = queued.JobType,
            Status = BulkJobStatus.Queued,
            SubmittedBy = queued.SubmittedBy,
            SubmittedIp = queued.SubmittedIp,
            Ticket = queued.Ticket,
            AuthSnapshotJson = snapshot,
            PayloadJson = queued.PayloadJson,
            SubmittedAtUtc = queued.SubmittedAtUtc,
        };
        repository.Insert(job);

        await runner.DrainQueueAsync(TestContext.Current.CancellationToken);

        var done = repository.Get(job.Id)!;
        Assert.Empty(f.Rooms.FinderCalls);
        Assert.Equal((BulkJobStatus.Completed, 2, 0, 2), (done.Status, done.ProcessedRows, done.SuccessCount, done.FailedCount));
        Assert.All(runner.GetRows(job.Id), row => Assert.Equal(Denied, row.Message));
        AssertRefusalAudited(f, "room1@x", "INC1", DeniedAudit);
        AssertRefusalAudited(f, "room2@x", "INC1", DeniedAudit);
    }

    [Fact]
    public async Task Runner_AnAllowedJob_WritesEveryRoom()
    {
        var f = CreateFixture();
        var (runner, repository) = Runner(f);
        var job = WithTicket(FinderJob(Group, "room1@x", "room2@x", "room3@x"), "INC1", Guid.NewGuid().ToString("N"));
        repository.Insert(job);

        await runner.DrainQueueAsync(TestContext.Current.CancellationToken);

        var done = repository.Get(job.Id)!;
        Assert.Equal(["room1@x", "room2@x", "room3@x"], f.Rooms.FinderCalls);
        Assert.Equal((BulkJobStatus.Completed, 3, 3, 0), (done.Status, done.ProcessedRows, done.SuccessCount, done.FailedCount));
        await f.Email.Received(1).SendAdminNotificationAsync("jdoe", "10.0.0.9", "ConferenceRooms_SetMetadata_Bulk", true, "INC1",
            Arg.Any<IReadOnlyDictionary<string, string>>(), null);
    }

    [Fact]
    public async Task AJobsSummary_SaysHowManyOfItsPartialRowsHaveAnUnknownOutcome_AndAPartialRowIsNotSaidToBeOne()
    {
        var f = CreateFixture();
        f.Rooms.Result = email => email == "room1@x"
            ? new RoomOperationResult { Email = email, Success = false, Partial = true, ConfirmedWrite = true, Undetermined = true, Message = "Not known." }
            : new RoomOperationResult { Email = email, Success = false, Partial = true, ConfirmedWrite = true, Message = "Part written." };
        var job = TypeJob(Group, "room1@x", "room2@x");

        var unknown = await f.Processor.ProcessRowAsync(job, 0, CancellationToken.None);
        var partial = await f.Processor.ProcessRowAsync(job, 1, CancellationToken.None);

        Assert.Equal((BulkJobRowStatus.Partial, "Outcome unknown (counted as partial). In this room: written; not confirmed. Not known."), (unknown.Status, unknown.Message));
        Assert.Equal((BulkJobRowStatus.Partial, "Part written."), (partial.Status, partial.Message));
        // Each row's audit says whether it wrote part and did not complete, as a boolean of its own.
        foreach (var room in new[] { "room1@x", "room2@x" })
            f.Audit.Received(1).LogConferenceRoomAction("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk", room, false, Arg.Any<string>(),
                Arg.Any<string?>(), Arg.Any<Dictionary<string, object?>?>(), Arg.Any<Dictionary<string, object?>?>(),
                Arg.Is<Dictionary<string, object?>?>(e => e != null && Equals(e[ConferenceRoomService.PartiallyWrittenAuditKey], true)));
        Assert.True(ConferenceRoomBulkProcessor.IsOutcomeUnknown(Row(job, 0, unknown)));
        Assert.False(ConferenceRoomBulkProcessor.IsOutcomeUnknown(Row(job, 1, partial)));

        // The runner records each row's outcome; the notice counts from what was recorded.
        JobRows.Recorded.AddRange([Row(job, 0, unknown), Row(job, 1, partial)]);
        job.Status = BulkJobStatus.Completed;
        (job.TotalRows, job.ProcessedRows, job.PartialCount) = (2, 2, 2);
        await f.Processor.OnJobCompletedAsync(job, null);

        const string Summary = "0 succeeded, 2 partial (1 with outcome unknown), 0 failed of 2 (Completed).";
        // A row written in part beside a row whose outcome is not known: PARTIAL - NOT CONFIRMED.
        await AssertStatedNotice(f, "ConferenceRooms_SetType_Bulk", ConferenceRoomService.PartialNotConfirmedNotice, Summary);
    }

    // A room that wrote part, had a write refused and another not answered keeps each of those facts in its stored row,
    // and the completion adds them up: as the page mails that room PARTIAL - NOT CONFIRMED, so does the job - and a second
    // room refused whole beside it does not make the job FAILED. A successful room that found something already in place
    // is said so in the mail too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARoomPartWrittenWithAnUnknownOutcome_KeepsItsFacts_AndTheJobIsMailedPartialNotConfirmed(bool alsoARefusedRoom)
    {
        var f = CreateFixture();
        f.Rooms.Result = email =>
        {
            if (email == "room2@x")
                return new RoomOperationResult { Email = email, Success = false, Message = "Refused." };
            if (email == "room3@x")
            {
                var done = new RoomOperationResult { Email = email, Success = true, ConfirmedWrite = true, Message = "Configured." };
                done.AlreadyInPlaceKinds.Add(ConferenceRoomService.CalendarPermissionInPlace);
                return done;
            }
            var tally = new RoomWriteTally();
            tally.Written.Add("the booking policy");
            tally.FailedOrRefused.Add("1 of the 6 calendar permissions");
            tally.NotConfirmed.Add("the calendar permission of Default");
            return new RoomOperationResult { Email = email, Success = false, Partial = true, Undetermined = true, Tally = tally, Message = "Stopped." };
        };
        var emails = alsoARefusedRoom ? new[] { "room1@x", "room2@x", "room3@x" } : ["room1@x", "room3@x"];
        var job = TypeJob(Group, emails);
        for (var i = 0; i < emails.Length; i++)
            JobRows.Recorded.Add(Row(job, i, await f.Processor.ProcessRowAsync(job, i, CancellationToken.None)));

        Assert.Equal("Outcome unknown (counted as partial). In this room: written; failed, refused or not attempted; not confirmed. Stopped.",
            JobRows.Recorded[0].Message);
        Assert.Equal("In this room: written; already in place. Configured.", JobRows.Recorded[^1].Message);
        job.Status = BulkJobStatus.Completed;
        (job.TotalRows, job.ProcessedRows, job.SuccessCount, job.PartialCount, job.FailedCount) =
            (emails.Length, emails.Length, 1, 1, alsoARefusedRoom ? 1 : 0);
        await f.Processor.OnJobCompletedAsync(job, null);

        var details = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(Assert.Single(f.Email.ReceivedCalls(),
            c => c.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync)
                && c.GetArguments()[4] is ModuleNoticeState state && state == ConferenceRoomService.PartialNotConfirmedNotice).GetArguments()[6]);
        Assert.Equal("1", details[ConferenceRoomService.NotConfirmedNotificationRow]);
        Assert.Equal("1 with something written, 1 with something failed, refused or not attempted",
            details[ConferenceRoomBulkProcessor.NotConfirmedBesidesNotificationRow]);
        Assert.Equal("1 room(s)", details[ConferenceRoomService.AlreadyInPlaceNotificationRow]);
    }

    // Ten rooms submitted and the job cancelled while queued: none was attempted, and the mail counts all ten - whether
    // the job was queued with its count, or by an earlier build without one (the count is then the payload's).
    [Theory]
    [InlineData(10)]
    [InlineData(0)]
    public async Task AQueuedJobCancelledBeforeItStarts_CountsEveryRoomItWasSubmittedWith_AsNotAttempted(int storedTotal)
    {
        var f = CreateFixture();
        var job = TypeJob(Group, [.. Enumerable.Range(1, 10).Select(i => $"room{i}@x")]);
        (job.Status, job.TotalRows, job.StartedAtUtc) = (BulkJobStatus.Cancelled, storedTotal, null);

        await f.Processor.OnJobCompletedAsync(job, null);

        var call = Assert.Single(f.Email.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync));
        var details = (IReadOnlyDictionary<string, string>)call.GetArguments()[5]!;
        Assert.False((bool)call.GetArguments()[3]!);
        Assert.Equal("10", details[ConferenceRoomService.NotAttemptedNotificationRow]);
        Assert.Equal("0 succeeded, 0 partial, 0 failed, 10 not attempted of 10 (Cancelled).", details["Result"]);
    }

    // Of the unrecorded rooms of a started job that was interrupted, the first may have been changed: not confirmed; only
    // those after it are not attempted. A job cancelled between rooms, or interrupted before it started, reached none.
    [Theory]
    [InlineData(BulkJobStatus.Interrupted, true, 1, 2)]
    [InlineData(BulkJobStatus.Interrupted, false, 0, 3)]
    [InlineData(BulkJobStatus.Cancelled, true, 0, 3)]
    public void TheUnrecordedRoomsOfAJob_AreToldApart(BulkJobStatus status, bool started, int inProgress, int notAttempted)
    {
        var job = TypeJob(Group, "room1@x", "room2@x", "room3@x", "room4@x");
        (job.Status, job.StartedAtUtc, job.TotalRows, job.SuccessCount) = (status, started ? DateTime.UtcNow : null, 4, 1);

        Assert.Equal((inProgress, notAttempted), ConferenceRoomBulkProcessor.Unrecorded(job, 4));
    }

    // A job whose payload could not be read is ended Completed by the runner without starting, with no room processed: it
    // is mailed FAILED with its reason, never SUCCESS.
    [Fact]
    public async Task AJobThatCouldNotStart_IsMailedFailed_WithItsReason()
    {
        var f = CreateFixture();
        var job = new BulkJob
        {
            Id = "j1",
            ModuleId = "ConferenceRooms",
            JobType = ConferenceRoomJobPayload.TypeJobType,
            Status = BulkJobStatus.Completed,
            SubmittedBy = "jdoe",
            SubmittedIp = "10.0.0.9",
            Ticket = "INC1",
            AuthSnapshotJson = "{}",
            PayloadJson = "{not json",
            SubmittedAtUtc = DateTime.UtcNow,
            Message = "Job could not start: the payload is not JSON.",
        };

        await f.Processor.OnJobCompletedAsync(job, null);

        await f.Email.Received(1).SendAdminNotificationAsync("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk", false, "INC1",
            Arg.Any<IReadOnlyDictionary<string, string>>(), "Job could not start: the payload is not JSON. 0 succeeded, 0 partial, 0 failed of 0 (Completed).", false);
    }

    // A row stored by an earlier build states no facts: its status says them.
    [Theory]
    [InlineData(BulkJobRowStatus.Success, "Done.", ConferenceRoomBulkProcessor.RoomFacts.Written)]
    [InlineData(BulkJobRowStatus.Partial, "Part written.", ConferenceRoomBulkProcessor.RoomFacts.Written | ConferenceRoomBulkProcessor.RoomFacts.NotDone)]
    [InlineData(BulkJobRowStatus.Partial, ConferenceRoomBulkProcessor.OutcomeUnknownRow + " Not known.", ConferenceRoomBulkProcessor.RoomFacts.NotConfirmed)]
    [InlineData(BulkJobRowStatus.Failed, "Refused.", ConferenceRoomBulkProcessor.RoomFacts.NotDone)]
    public void ARowWithNoFactsStated_IsReadByItsStatus(BulkJobRowStatus status, string message, ConferenceRoomBulkProcessor.RoomFacts facts) =>
        Assert.Equal(facts, ConferenceRoomBulkProcessor.FactsOf(new BulkJobRow { JobId = "j1", RowIndex = 0, Target = "room1@x", Status = status, Message = message }));

    // A finished job whose only incomplete rows are outcomes not known is mailed NOT CONFIRMED; one with a row written in
    // part beside it is mailed PARTIAL - NOT CONFIRMED; one that wrote nothing known, with a failed row beside it, FAILED -
    // NOT CONFIRMED.
    [Theory]
    [InlineData("only not known", "NOT CONFIRMED")]
    [InlineData("also a partial", "PARTIAL - NOT CONFIRMED")]
    [InlineData("also a failure", "FAILED - NOT CONFIRMED")]
    public async Task AFinishedJobsMail_IsNotConfirmed_OnlyWhenItsOnlyIncompleteRowsAreNotKnown(string rows, string mailed)
    {
        var f = CreateFixture();
        var job = TypeJob(Group, "room1@x", "room2@x");
        JobRows.Recorded.Add(Recorded(job, 0, "room1@x", $"{ConferenceRoomBulkProcessor.OutcomeUnknownRow} Not known."));
        if (rows == "also a partial")
            JobRows.Recorded.Add(Recorded(job, 1, "room2@x", "Part written."));
        else
            JobRows.Recorded.Add(new BulkJobRow
            {
                JobId = job.Id,
                RowIndex = 1,
                Target = "room2@x",
                RecordedAtUtc = DateTime.UtcNow,
                Status = rows == "only not known" ? BulkJobRowStatus.Success : BulkJobRowStatus.Failed,
                Message = "Second room.",
            });
        job.Status = BulkJobStatus.Completed;
        (job.TotalRows, job.ProcessedRows, job.PartialCount, job.FailedCount, job.SuccessCount) = rows switch
        {
            "only not known" => (2, 2, 1, 0, 1),
            "also a partial" => (2, 2, 2, 0, 0),
            _ => (2, 2, 1, 1, 0),
        };

        await f.Processor.OnJobCompletedAsync(job, null);

        if (mailed == "NOT CONFIRMED")
            await f.Email.Received(1).SendAdminNotificationAsync("jdoe", "10.0.0.9", "ConferenceRooms_SetType_Bulk", false, "INC1",
                Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(), true);
        else
            await AssertStatedNotice(f, "ConferenceRooms_SetType_Bulk", mailed == "PARTIAL - NOT CONFIRMED"
                ? ConferenceRoomService.PartialNotConfirmedNotice : ConferenceRoomService.FailedNotConfirmedNotice);
    }

    // A job is mailed by what it wrote: PARTIAL when some rows were written and others failed or were not attempted,
    // FAILED only when none was written; and the notice counts each kind of row apart.
    [Theory]
    [InlineData(1, 0, 1, 0, BulkJobStatus.Completed, "PARTIAL")]
    [InlineData(1, 0, 0, 1, BulkJobStatus.Cancelled, "PARTIAL")]
    [InlineData(0, 1, 0, 1, BulkJobStatus.Interrupted, "PARTIAL")]
    [InlineData(0, 0, 2, 0, BulkJobStatus.Completed, "FAILED")]
    public async Task AJobThatWroteSomeRows_IsMailedPartial_WithEachKindOfRowCounted(int succeeded, int partial, int failed, int notAttempted,
        BulkJobStatus status, string mailed)
    {
        var f = CreateFixture();
        var job = TypeJob(Group, "room1@x", "room2@x");
        job.Status = status;
        (job.TotalRows, job.ProcessedRows, job.SuccessCount, job.PartialCount, job.FailedCount) =
            (2, 2 - notAttempted, succeeded, partial, failed);
        RecordRows(job, succeeded, partial, failed);

        await f.Processor.OnJobCompletedAsync(job, null);

        // FAILED is the plain notice, sent as not a success and not as an outcome not known; the others are stated notices.
        if (mailed == "FAILED")
        {
            var plain = Assert.Single(f.Email.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)).GetArguments();
            Assert.Equal((false, false), ((bool)plain[3]!, (bool)plain[7]!));
            Assert.DoesNotContain(f.Email.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync));
        }
        var details = mailed == "FAILED"
            ? Assert.Single(f.Email.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendAdminNotificationAsync)).GetArguments()[5]
            : Assert.Single(f.Email.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(EmailService.SendModuleNotificationAsync)
                && c.GetArguments()[4] is ModuleNoticeState state && state == ConferenceRoomService.PartialNotice).GetArguments()[6];
        var rows = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(details);
        Assert.Equal($"{succeeded}", rows[ConferenceRoomService.WrittenNotificationRow]);
        Assert.Equal($"{partial}", rows[ConferenceRoomBulkProcessor.PartlyWrittenNotificationRow]);
        Assert.Equal("0", rows[ConferenceRoomService.NotConfirmedNotificationRow]);
        Assert.Equal($"{failed}", rows[ConferenceRoomService.FailedOrRefusedNotificationRow]);
        Assert.Equal($"{notAttempted}", rows[ConferenceRoomService.NotAttemptedNotificationRow]);
        // The summary counts the rows not attempted, when there are any.
        Assert.Equal($"{succeeded} succeeded, {partial} partial, {failed} failed" + (notAttempted > 0 ? $", {notAttempted} not attempted" : "")
            + $" of 2 ({status}).", rows["Result"]);
    }

    // The rows a job's counts say it recorded, in the store: successes, then rows written in part, then failures.
    private void RecordRows(BulkJob job, int succeeded, int partial, int failed)
    {
        var statuses = Enumerable.Repeat(BulkJobRowStatus.Success, succeeded)
            .Concat(Enumerable.Repeat(BulkJobRowStatus.Partial, partial))
            .Concat(Enumerable.Repeat(BulkJobRowStatus.Failed, failed));
        JobRows.Recorded.AddRange(statuses.Select((status, i) => new BulkJobRow
        {
            JobId = job.Id,
            RowIndex = i,
            Target = $"room{i + 1}@x",
            Status = status,
            Message = $"{status}.",
            RecordedAtUtc = DateTime.UtcNow,
        }));
    }

    private static BulkJobRow Row(BulkJob job, int index, BulkJobRowOutcome outcome) =>
        new() { JobId = job.Id, RowIndex = index, Target = outcome.Target, Status = outcome.Status, Message = outcome.Message };

    /// <summary>A partial row as the job store holds it once recorded.</summary>
    private static BulkJobRow Recorded(BulkJob job, int index, string target, string message) =>
        new() { JobId = job.Id, RowIndex = index, Target = target, Status = BulkJobRowStatus.Partial, Message = message, RecordedAtUtc = DateTime.UtcNow };

    [Fact]
    public async Task TheCompletionNoticeOfAJobInterruptedByARestart_CountsItsUnknownRowsFromTheStore()
    {
        // The job ran two rows - one with its outcome not known, one partial - in a process that then stopped. The next
        // start marks it Interrupted and sends its completion notice from a processor that ran none of its rows.
        var before = CreateFixture();
        var factory = new SqliteConnectionFactory(Path.Combine(_tempDir, $"jobs-{Guid.NewGuid():N}.db"));
        new JobStoreMigrator(factory).Migrate();
        var store = new BulkJobRepository(factory);
        var job = WithTicket(TypeJob(Group, "room1@x", "room2@x", "room3@x"), "INC1", Guid.NewGuid().ToString("N"));
        store.Insert(job);
        Assert.True(store.TryStart(job.Id, 3, DateTime.UtcNow));
        store.RecordRow(Recorded(job, 0, "room1@x", ConferenceRoomBulkProcessor.OutcomeUnknownRow + " Not known."), DateTime.UtcNow);
        store.RecordRow(Recorded(job, 1, "room2@x", "Part written."), DateTime.UtcNow);

        var sent = new TaskCompletionSource<(IReadOnlyDictionary<string, string> Details, string? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A row written in part beside the row whose outcome is not known: the notice is PARTIAL - NOT CONFIRMED.
        before.Email.When(email => email.SendModuleNotificationAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                ConferenceRoomService.PartialNotConfirmedNotice, Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>()))
            .Do(call => sent.TrySetResult((call.ArgAt<IReadOnlyDictionary<string, string>>(6), call.ArgAt<string?>(7))));
        var afterRestart = new ConferenceRoomBulkProcessor(before.Rooms, null!, null!, before.Audit, before.Email,
            NullLogger<ConferenceRoomBulkProcessor>.Instance, store, store);
        var provider = new ServiceCollection().AddScoped(_ => afterRestart).BuildServiceProvider();
        var runner = new BulkJobService(provider.GetRequiredService<IServiceScopeFactory>(), store,
            new BulkJobProcessorRegistry([new(ConferenceRoomBulkProcessor.ModuleName, typeof(ConferenceRoomBulkProcessor))]),
            before.Authorization, new ConfigurationBuilder().Build(), NullLogger<BulkJobService>.Instance);

        runner.InitializeAsync();
        var notice = await sent.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal(BulkJobStatus.Interrupted, store.Get(job.Id)!.Status);
        // The room after the last recorded one may have been in progress when the process stopped, its writes sent: it is
        // not confirmed, never "not attempted".
        const string Summary = "0 succeeded, 2 partial (1 with outcome unknown), 0 failed, 1 not confirmed (in progress when the job was interrupted) of 3 (Interrupted).";
        Assert.Equal(Summary, notice.Details["Result"]);
        Assert.Equal("2 (1 not confirmed (in progress when the job was interrupted))", notice.Details[ConferenceRoomService.NotConfirmedNotificationRow]);
        Assert.Equal("0", notice.Details[ConferenceRoomService.NotAttemptedNotificationRow]);
        Assert.Equal(Summary, notice.Error);
        Assert.Empty(before.Rooms.TypeCalls);
    }

    // Rows that could not be read, or that do not add up to the job's counts (the job removed between the two reads), prove
    // nothing: the breakdown is said as unavailable and the subject comes from the job's own counts alone. A partial room
    // may have written part or may have an outcome not known, so it proves neither a write nor a refusal: two partial
    // rooms are NOT CONFIRMED (nothing is known written or known not done); a room that succeeded beside one is NOT
    // CONFIRMED as well (something is known written, nothing is known not done); a failed room beside one is FAILED - NOT
    // CONFIRMED (nothing is known written, something is known not done).
    [Theory]
    [InlineData("locked", 0, 2, 0, "NOT CONFIRMED")]
    [InlineData("locked", 1, 1, 0, "NOT CONFIRMED")]
    [InlineData("locked", 0, 1, 1, "FAILED - NOT CONFIRMED")]
    [InlineData("removed", 0, 2, 0, "NOT CONFIRMED")]
    [InlineData("removed", 0, 1, 1, "FAILED - NOT CONFIRMED")]
    public async Task ACompletionNoticeWhoseRowsCannotBeRead_MakesNoClaimFromThem_AndIsStillSent(string store, int succeeded, int partial, int failed, string mailed)
    {
        var f = CreateFixture();
        var job = TypeJob(Group, "room1@x", "room2@x");
        if (store == "locked")
            JobRows.Fails = new InvalidOperationException("The jobs database is locked.");
        job.Status = BulkJobStatus.Completed;
        (job.TotalRows, job.ProcessedRows, job.SuccessCount, job.PartialCount, job.FailedCount) = (2, 2, succeeded, partial, failed);

        await f.Processor.OnJobCompletedAsync(job, null);

        var summary = $"{succeeded} succeeded, {partial} partial (how many with outcome unknown could not be read), {failed} failed of 2 (Completed).";
        var call = Assert.Single(f.Email.ReceivedCalls(), c => c.GetMethodInfo().Name is nameof(EmailService.SendAdminNotificationAsync)
            or nameof(EmailService.SendModuleNotificationAsync));
        IReadOnlyDictionary<string, string> details;
        if (mailed == "NOT CONFIRMED")
        {
            Assert.Equal(nameof(EmailService.SendAdminNotificationAsync), call.GetMethodInfo().Name);
            Assert.Equal((false, summary, true), ((bool)call.GetArguments()[3]!, (string?)call.GetArguments()[6], (bool)call.GetArguments()[7]!));
            details = (IReadOnlyDictionary<string, string>)call.GetArguments()[5]!;
        }
        else
        {
            Assert.Equal(ConferenceRoomService.FailedNotConfirmedNotice, Assert.IsType<ModuleNoticeState>(call.GetArguments()[4]));
            Assert.Equal(summary, call.GetArguments()[7]);
            details = (IReadOnlyDictionary<string, string>)call.GetArguments()[6]!;
        }
        Assert.Equal("could not be read", details[ConferenceRoomBulkProcessor.PartlyWrittenNotificationRow]);
        Assert.Equal("could not be read", details[ConferenceRoomService.NotConfirmedNotificationRow]);
    }

    [Fact]
    public void TheAppRegistersTheJobStoreAsTheRowsSeam()
    {
        // No test builds the app's container, so without this a missing registration would show first as a bulk job the
        // runner could not build a processor for.
        var program = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Program.cs"));

        Assert.Matches(@"AddSingleton<ExchangeAdminWeb\.Services\.Jobs\.IBulkJobRows>\(sp =>\s*sp\.GetRequiredService<ExchangeAdminWeb\.Services\.Jobs\.BulkJobRepository>\(\)\)", program);
    }

    [Fact]
    public async Task PartialResult_MapsToPartialRowStatus()
    {
        var f = CreateFixture();
        f.Rooms.Result = email => new RoomOperationResult { Email = email, Success = false, Partial = true, Message = "half done" };
        var job = FinderJob(Group, "room1@x");

        var outcome = await f.Processor.ProcessRowAsync(job, 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Partial, outcome.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARowsMessage_CarriesAMembershipTheReadBackConfirmed_WhenTheResultHasOne(bool confirmed)
    {
        // aud-a2o. A job shows each row's message and not its steps, so a row whose room-list membership the
        // on-prem read-back confirmed - not one this row is known to have written (aud-a2n) - read as any applied
        // add. The detail the page shows on that step, and the audit records, now follows the row's message.
        const string Done = "Room metadata and room list configured.";
        const string Detail = "Membership confirmed present after a stand-in write error: nothing recorded as written.";
        var f = CreateFixture();
        f.Rooms.Result = email => new RoomOperationResult
        {
            Email = email,
            Success = true,
            Message = Done,
            DirectoryMembershipConfirmed = confirmed ? Detail : null,
        };

        var outcome = await f.Processor.ProcessRowAsync(FinderJob(Group, "room1@x"), 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        // A membership confirmed only by the read-back is stated as the room's fact, before the message.
        Assert.StartsWith(confirmed ? $"In this room: in place after a lost reply or error. {Done}" : Done, outcome.Message, StringComparison.Ordinal);
        if (confirmed)
            Assert.Contains(Detail, outcome.Message, StringComparison.Ordinal);
        else
            Assert.Equal(Done, outcome.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARowsMessage_CarriesCityStateAndCountryTheReadBackConfirmed_WhenTheResultHasThem(bool alsoAMembership)
    {
        // aud-a2q. The same for City/State/Country the read-back found in place after Set-ADUser reported an error: the
        // detail follows the row's message - before a confirmed membership's, the order the steps ran in.
        const string Done = "Room metadata and room list configured.";
        const string Attributes = "City/State/Country confirmed in place after a stand-in write error: nothing recorded as written.";
        const string Membership = "Membership confirmed present after a stand-in write error: nothing recorded as written.";
        var f = CreateFixture();
        f.Rooms.Result = email => new RoomOperationResult
        {
            Email = email,
            Success = true,
            Message = Done,
            DirectoryAttributesConfirmed = Attributes,
            DirectoryMembershipConfirmed = alsoAMembership ? Membership : null,
        };

        var outcome = await f.Processor.ProcessRowAsync(FinderJob(Group, "room1@x"), 0, CancellationToken.None);

        Assert.Equal(BulkJobRowStatus.Success, outcome.Status);
        const string Facts = "In this room: in place after a lost reply or error.";
        Assert.Equal(alsoAMembership ? $"{Facts} {Done} {Attributes} {Membership}" : $"{Facts} {Done} {Attributes}", outcome.Message);
    }

    [Fact]
    public async Task CountRows_ReturnsPayloadRowCount()
    {
        var f = CreateFixture();
        Assert.Equal(3, f.Processor.CountRows(FinderJob(Group, "a", "b", "c")));
        Assert.Equal(2, f.Processor.CountRows(TypeJob(Group, "a", "b")));
    }

    [Fact]
    public async Task OnJobCompleted_SendsAdminNotification()
    {
        var f = CreateFixture();
        var job = FinderJob(Group, "a", "b");
        job.Status = BulkJobStatus.Completed;
        job.TotalRows = 2; job.SuccessCount = 2; job.ProcessedRows = 2;

        await f.Processor.OnJobCompletedAsync(job, null);

        await f.Email.Received().SendAdminNotificationAsync("jdoe", "10.0.0.9", "ConferenceRooms_SetMetadata_Bulk",
            true, "INC1", Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>());
    }

    [Fact]
    public async Task OnJobCompleted_AllPartialRows_NotifiesAsNotSuccess()
    {
        // A job with no failures but partial rows is NOT a success (matches the live page, which
        // reports bulk success only when every row fully succeeds).
        var f = CreateFixture();
        var job = FinderJob(Group, "a", "b");
        job.Status = BulkJobStatus.Completed;
        job.TotalRows = 2; job.ProcessedRows = 2; job.SuccessCount = 0; job.PartialCount = 2; job.FailedCount = 0;
        RecordRows(job, 0, 2, 0);

        await f.Processor.OnJobCompletedAsync(job, null);

        // Rows written in part are rows written: PARTIAL, not a success.
        await AssertStatedNotice(f, "ConferenceRooms_SetMetadata_Bulk", ConferenceRoomService.PartialNotice);
    }

    [Fact]
    public async Task OnJobCompleted_CancelledJob_NotifiesAsNotSuccess()
    {
        var f = CreateFixture();
        var job = FinderJob(Group, "a", "b");
        job.Status = BulkJobStatus.Cancelled;
        job.TotalRows = 2; job.ProcessedRows = 1; job.SuccessCount = 1; job.PartialCount = 0; job.FailedCount = 0;

        await f.Processor.OnJobCompletedAsync(job, null);

        // One row written and one not attempted: PARTIAL, not a success.
        await AssertStatedNotice(f, "ConferenceRooms_SetMetadata_Bulk", ConferenceRoomService.PartialNotice);
    }

    [Fact]
    public async Task ADisabledModule_StopsTheJob_AndSaysSo()
    {
        // Live authorization rejects a disabled module, and so does the runner's check: a queued
        // job, and every row after the module is switched off, is refused.
        var fx = CreateFixture();
        fx.Enablement.SaveEnablement(new Dictionary<string, bool>
        {
            [ConferenceRoomBulkProcessor.ModuleName] = false,
        });

        var job = FinderJob(Group, "room1@contoso.com");
        var outcome = await fx.RowAsync(job, 0);

        Assert.Equal(BulkJobRowStatus.Failed, outcome.Status);
        Assert.Equal(Disabled, outcome.Message);
        AssertRefusalAudited(fx, "room1@contoso.com", "INC1", Disabled);

        // And nothing reached the directory.
        Assert.Empty(fx.Rooms.FinderCalls);
    }

    /// <summary>
    /// The test above omits ExchangeOnline from the save, and SaveEnablement defaults an omitted
    /// module to its catalog default - which for ExchangeOnline is false. So it switches BOTH off
    /// at once and would pass just as well against a parent-only check, or a child-only one that
    /// ignored the cascade. These two separate the cases.
    /// </summary>
    [Theory]
    [InlineData(false, true, "the child alone being off must stop the job")]
    [InlineData(true, false, "the parent alone being off must stop the job, because enablement cascades")]
    public async Task EitherTheChildOrItsParentBeingOff_StopsTheJob(bool child, bool parent, string because)
    {
        var fx = CreateFixture();
        fx.Enablement.SaveEnablement(new Dictionary<string, bool>
        {
            [ConferenceRoomBulkProcessor.ModuleName] = child,
            ["ExchangeOnline"] = parent,
        });

        var outcome = await fx.RowAsync(FinderJob(Group, "room1@contoso.com"), 0);

        Assert.False(outcome.Status == BulkJobRowStatus.Success, because);
        Assert.Contains("disabled", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fx.Rooms.FinderCalls);
    }

    /// <summary>
    /// The other side of the same coin: with both on, the row must proceed. Without this the
    /// pair above is satisfied by a check that refuses everything.
    /// </summary>
    [Fact]
    public async Task WithBothOn_TheRowStillReachesTheDirectory()
    {
        var fx = CreateFixture();
        fx.Enablement.SaveEnablement(new Dictionary<string, bool>
        {
            [ConferenceRoomBulkProcessor.ModuleName] = true,
            ["ExchangeOnline"] = true,
        });

        await fx.RowAsync(FinderJob(Group, "room1@contoso.com"), 0);

        Assert.NotEmpty(fx.Rooms.FinderCalls);
    }
}
