using System.Collections;
using System.Management.Automation;
using System.Text;
using System.Text.Json;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A CSV run of Mailbox Permissions and of Calendar Permissions handles each row as the same single change would be
/// handled: the row's mailbox location is read, a mailbox that lives on-premises is written by the single on-premises
/// write under the on-premises permission, and a location, a permission or a credential that cannot be had refuses
/// that row alone.
/// </summary>
/// <remarks>
/// Both services run for real against the harness's stand-in cmdlets (<see cref="ExchangeWriteHarness"/>): the Exchange
/// Online connection is the pool's connect seam, and the on-premises session, its credential and its connect are this
/// file's overrides. Nothing reaches Exchange, a directory, a vault or a mail relay. Send As on a directory-synced
/// mailbox that lives on-premises - both sides, per row - is in <see cref="MailboxPermissionSendAsOnPremMailboxTests"/>.
/// </remarks>
public sealed class PermissionCsvRowsByLocationTests : IDisposable
{
    private const string CloudBox = "cloudbox@contoso.test";
    private const string OtherCloudBox = "othercloudbox@contoso.test";
    private const string OnPremBox = "onprembox@contoso.test";
    private const string OtherOnPremBox = "otheronprembox@contoso.test";
    private const string NowhereBox = "nowherebox@contoso.test";
    private const string Trustee = "jdoe@contoso.test";
    private const string Ip = "10.0.0.5";
    private const string Ticket = "INC100";

    private static readonly Guid CloudGuid = Guid.Parse("1a1a1a1a-1111-4222-8333-444444444444");
    private static readonly Guid OtherCloudGuid = Guid.Parse("1b1b1b1b-1111-4222-8333-444444444444");
    private static readonly Guid OnPremGuid = Guid.Parse("2a2a2a2a-1111-4222-8333-444444444444");
    private static readonly Guid OtherOnPremGuid = Guid.Parse("2b2b2b2b-1111-4222-8333-444444444444");
    private static readonly Guid NowhereGuid = Guid.Parse("3a3a3a3a-1111-4222-8333-444444444444");

    private readonly ExchangeWriteHarness _h = new();
    private readonly PermissionValidator _validator;
    private readonly IIdentityResolver _resolver;
    private readonly SelfGrantDirectoryStandIn.Entry _trustee;
    private readonly EmailService _email;
    private readonly Rig _rig = new();

    public PermissionCsvRowsByLocationTests()
    {
        _h.AddMailbox(CloudBox, CloudGuid);
        _h.AddMailbox(OtherCloudBox, OtherCloudGuid);
        _h.AddOnPremMailbox(OnPremBox, OnPremGuid);
        _h.AddOnPremMailbox(OtherOnPremBox, OtherOnPremGuid);

        var resolver = _resolver = ExchangeWriteHarness.ExchangeKnows(CloudBox, CloudBox, CloudGuid);
        resolver.ResolveRecipientAsync(OtherCloudBox).Returns(
            new ResolvedRecipient(OtherCloudBox, "ext-" + OtherCloudBox, "UserMailbox", ExistsOnPrem: false, ExchangeGuid: OtherCloudGuid));
        // Exchange Online names a mailbox that lives on-premises as a mail user carrying the mailbox's GUID.
        foreach (var (address, guid) in new[] { (OnPremBox, OnPremGuid), (OtherOnPremBox, OtherOnPremGuid), (NowhereBox, NowhereGuid) })
        {
            resolver.ResolveRecipientAsync(address).Returns(
                new ResolvedRecipient(address, "ext-" + address, "MailUser", ExistsOnPrem: true, ExchangeGuid: guid, RecipientTypeDetails: "MailUser"));
        }
        _trustee = _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);
        // The trustee holds an entry on each calendar, as Exchange requires of a permission that is set by itself or removed -
        // under what each side's commands name them by.
        _h.HoldsACalendarEntry(Trustee, _trustee.Guid.ToString("D"));

        // The mailboxes that live on-premises are directory-synced, so a Full Access row for one is written for the
        // trustee's on-premises account, bound from the stand-in forest - never for the name in the row.
        _validator = _h.NothingProtectedValidator(resolver, bindsInTheForest: true);
        _email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        _email.UserNotificationsEnabled.Returns(true);
    }

    public void Dispose() => _h.Dispose();

    /// <summary>What a test sets of the on-premises side, and what the services did with it.</summary>
    private sealed class Rig
    {
        /// <summary>The purposes the module's on-premises credential cannot be had for; every purpose when it holds "*".</summary>
        public HashSet<string> NoCredentialFor { get; } = [];

        /// <summary>The location read replaced, for a mailbox it answers for; null for one it leaves to the real read.</summary>
        public Func<ValidatedMailbox?, Task<string>?>? Location { get; set; }

        public bool ServerSet { get; set; } = true;
        public int Connects;
        public List<string> CredentialRequests { get; } = [];

        public IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OnPremExchange:ServerUri"] = ServerSet ? "http://onprem.invalid/PowerShell" : "",
        }).Build();

        public (string username, string password, string domain)? Credentials(string purpose)
        {
            CredentialRequests.Add(purpose);
            return NoCredentialFor.Contains("*") || NoCredentialFor.Contains(purpose) ? null : ("svc", "secret", "CONTOSO");
        }
    }

    private sealed class MailboxService(ExchangeWriteHarness h, Rig rig, ExoConnectionPool? pool = null)
        : MailboxPermissionService(pool ?? h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, rig.Config(), null!, h.Trace)
    {
        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            Task.FromResult(rig.Credentials(purpose));

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref rig.Connects);
            h.DefineOnPremSession(ps);
        }

        public override Task<string> GetMailboxLocationAsync(ValidatedMailbox? mailbox, CancellationToken cancellationToken = default) =>
            rig.Location?.Invoke(mailbox) ?? base.GetMailboxLocationAsync(mailbox, cancellationToken);

        public Task<CsvRowRoute> Route(string target, ValidatedMailbox? mailbox, Func<Task<string?>>? permission) =>
            RouteCsvRowAsync(target, mailbox, new CsvRunPermission(permission, NullLogger.Instance));
    }

    private sealed class CalendarService(ExchangeWriteHarness h, Rig rig, ExoConnectionPool? pool = null)
        : CalendarPermissionService(pool ?? h.Pool, null!, NullLogger<CalendarPermissionService>.Instance, rig.Config(), null!, h.Trace)
    {
        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            Task.FromResult(rig.Credentials(purpose));

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref rig.Connects);
            h.DefineOnPremSession(ps);
        }

        public override Task<string> GetMailboxLocationAsync(ValidatedMailbox? mailbox, CancellationToken cancellationToken = default) =>
            rig.Location?.Invoke(mailbox) ?? base.GetMailboxLocationAsync(mailbox, cancellationToken);

        public Task<CsvRowRoute> Route(string target, ValidatedMailbox? mailbox, Func<Task<string?>>? permission) =>
            RouteCsvRowAsync(target, mailbox, new CsvRunPermission(permission, NullLogger.Instance));
    }

    // The module's permission as the page asks it: null while held, otherwise the refusal.
    private static Task<string?> Held() => Task.FromResult<string?>(null);

    private static Task<string?> NotHeld() => Task.FromResult<string?>(SelfGrantRefusalRecord.ReauthorizationDenied);

    /// <summary>
    /// Each permission page's run takes the module's permission as the shared re-check's: one whose every ask asks
    /// <paramref name="permission"/> - held, refused in the page's words, or not readable when it throws. None for none.
    /// </summary>
    private static WritePermission? CalendarPermission(Func<Task<string?>>? permission) =>
        permission is null ? null
            : WriteAuthorityStandIn.Permission(_ => permission().GetAwaiter().GetResult() is null, SelfGrantRefusalRecord.ReauthorizationDenied);

    /// <summary>The User cell of every row a run is given: the trustee, unless a test names another.</summary>
    private string _rowUser = Trustee;

    /// <summary>One CSV run: Full Access rows for Mailbox Permissions, Reviewer rows for Calendar Permissions.</summary>
    private Task<BulkOperationResult> Run(bool mailbox, bool grant, Func<Task<string?>>? permission, params string[] targets) =>
        RunRows(mailbox, grant, permission, [.. targets.Select(target => (target, _rowUser))]);

    /// <summary>As <see cref="Run"/>, each row naming its own user.</summary>
    private Task<BulkOperationResult> RunRows(bool mailbox, bool grant, Func<Task<string?>>? permission, params (string Target, string User)[] rows)
    {
        var csv = new StringBuilder(mailbox ? "Target,User,FullAccess,SendAs,AutoMapping\n" : "Target,User,AccessRight\n");
        foreach (var (target, user) in rows)
            csv.Append(mailbox ? $"{target},{user},True,False,False\n" : $"{target},{user},Reviewer\n");
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv.ToString()));

        return mailbox
            ? new MailboxService(_h, _rig).ProcessMailboxPermissionsCsvAsync(stream, grant, _validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit,
                _email, Ip, Ticket, actingUser: _h.Operator, permission: CalendarPermission(permission))
            : new CalendarService(_h, _rig).ProcessCalendarPermissionsCsvAsync(stream, grant, _validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit,
                _email, Ip, Ticket, actingUser: _h.Operator, permission: CalendarPermission(permission));
    }

    /// <summary>The write command of the module and direction, as Exchange is sent it on either side.</summary>
    private static string Write(bool mailbox, bool grant) => mailbox
        ? (grant ? "Add-MailboxPermission" : "Remove-MailboxPermission")
        : (grant ? "Set-MailboxFolderPermission" : "Remove-MailboxFolderPermission");

    /// <summary>The script the single on-premises write of the module and direction sends through the on-premises session.</summary>
    private static string OnPremWriteScript(bool mailbox, bool grant) => mailbox
        ? (grant ? MailboxPermissionService.OnPremFullAccessGrantScript
            : "param($Identity, $User) Remove-MailboxPermission -Identity $Identity -User $User -AccessRights FullAccess -Confirm:$false -ErrorAction Stop")
        : (grant ? CalendarPermissionService.OnPremSetScript : CalendarPermissionService.OnPremRemoveScript);

    /// <summary>The scripts the on-premises session ran that are not reads: the on-premises writes, in order.</summary>
    private List<Hashtable> OnPremWrites() => _h.CallsTo("Invoke-Command")
        .Where(call => !((string)call["Script"]!).Contains("Get-", StringComparison.Ordinal)).ToList();

    private static string Action(bool mailbox, bool grant, bool onPrem = false) => mailbox
        ? $"Bulk{(grant ? "Add" : "Remove")}_{(onPrem ? "OnPrem_" : "")}FullAccess"
        : $"Bulk{(grant ? "Set" : "Remove")}Calendar{(onPrem ? "_OnPrem" : "")}";

    private List<JsonElement> Rows(string action) => _h.AuditRows().Where(row => row.GetProperty("action").GetString() == action).ToList();

    private List<string> PeopleTold() => _email.ReceivedCalls()
        .Where(call => call.GetMethodInfo().Name is "SendUserNotificationAsync" or "SendOwnerNotificationAsync"
            or "SendUserDigestNotificationAsync" or "SendOwnerDigestNotificationAsync")
        .SelectMany(call => call.GetArguments())
        .SelectMany(argument => argument switch
        {
            string text => [text],
            IEnumerable many => many.Cast<object?>().Select(item => item?.ToString() ?? ""),
            _ => Array.Empty<string>(),
        }).ToList();

    public static TheoryData<bool, bool> EveryModuleAndDirection => new()
    {
        { true, true }, { true, false }, { false, true }, { false, false },
    };

    // ---- each row goes to the side its mailbox lives on --------------------------------------------------------------

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task ARowForAMailboxThatLivesOnPremises_IsWrittenByTheSingleOnPremisesWrite_AndACloudRowInExchangeOnline_AsBefore(bool mailbox, bool grant)
    {
        var asked = 0;

        var bulk = await Run(mailbox, grant, () => { asked++; return Held(); }, CloudBox, OnPremBox);

        Assert.Equal(["SUCCESS", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal(2, bulk.SuccessCount);
        Assert.Equal(0, bulk.FailedCount);
        Assert.Contains("(on-premises)", bulk.Entries[1].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("(on-premises)", bulk.Entries[0].Message, StringComparison.Ordinal);

        // The on-premises row: the single on-premises write's own script, bound to the validated mailbox's GUID.
        var onPrem = Assert.Single(OnPremWrites());
        Assert.Equal(OnPremWriteScript(mailbox, grant), onPrem["Script"]);
        var identity = ExchangeWriteHarness.Argument(onPrem, 0)!;
        Assert.Contains(OnPremGuid.ToString("D"), identity, StringComparison.Ordinal);

        // Either module's write names the trustee by the on-premises account bound for the row, never as the row does.
        Assert.Equal(_trustee.Guid, Guid.Parse(ExchangeWriteHarness.Argument(onPrem, 1)!));
        if (mailbox && grant)
            Assert.Equal("False", ExchangeWriteHarness.Argument(onPrem, 2)); // the row's auto-mapping choice, passed through

        // One write on each side: the cloud row's in Exchange Online, the on-premises row's in the on-premises session.
        var writes = _h.CallsTo(Write(mailbox, grant));
        Assert.Equal(2, writes.Count);
        Assert.Contains(CloudGuid.ToString("D"), ExchangeWriteHarness.Bound(writes[0], "Identity")!.ToString(), StringComparison.Ordinal);
        Assert.Contains(OnPremGuid.ToString("D"), ExchangeWriteHarness.Bound(writes[1], "Identity")!.ToString(), StringComparison.Ordinal);

        // The module's permission is asked for each row as it is routed and again immediately before its command, on
        // either side; the cloud row opens no on-premises session.
        Assert.Equal(4, asked);
        Assert.Equal(2, _rig.Connects); // the on-premises row's location read and its write

        var cloudRow = Assert.Single(Rows(Action(mailbox, grant)));
        Assert.Equal("Success", cloudRow.GetProperty("result").GetString());
        Assert.Equal(CloudGuid.ToString("D"), cloudRow.GetProperty(ValidatedMailbox.AuditKey).GetString());
        var onPremRow = Assert.Single(Rows(Action(mailbox, grant, onPrem: true)));
        Assert.Equal("Success", onPremRow.GetProperty("result").GetString());
        Assert.Equal(OnPremBox, onPremRow.GetProperty("target").GetString());
        Assert.Equal(OnPremGuid.ToString("D"), onPremRow.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.Equal(Ticket, onPremRow.GetProperty("ticket").GetString());

        // Each row keeps the trustee as the file has it and names who its write was sent for beside it, on the side it
        // was written: Exchange Online's recipient for the cloud row, the on-premises account for the on-premises row.
        Assert.All(new[] { cloudRow, onPremRow }, row => Assert.Equal(Trustee, row.GetProperty("affectedUser").GetString()));
        Assert.Equal(ExchangeWriteHarness.UndescribedRecipient(Trustee), cloudRow.GetProperty(MailboxPermissionService.GranteeAuditKey).GetString());
        Assert.False(cloudRow.TryGetProperty(MailboxPermissionService.GranteeDirectoryAuditKey, out _));
        Assert.Equal(_trustee.Guid, Guid.Parse(onPremRow.GetProperty(MailboxPermissionService.GranteeDirectoryAuditKey).GetString()!));
        Assert.False(onPremRow.TryGetProperty(MailboxPermissionService.GranteeAuditKey, out _));

        // Both rows' people are told, by the run's one mail per person.
        var told = PeopleTold();
        Assert.Contains(told, text => text.Contains(OnPremBox, StringComparison.Ordinal));
        Assert.Contains(told, text => text.Contains(CloudBox, StringComparison.Ordinal));
    }

    // ---- a calendar's built-in entries, Default and Anonymous: no account, so nothing is bound or looked up -----------------

    private const string NoGranteeNotified = "No grantee was notified: 'Default' is a built-in entry of the calendar, not a person.";

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ACalendarRowForABuiltInEntry_IsWrittenOnEitherSideByTheEntrysOwnName_WhateverPreventSelfGrantSays(bool grant, bool selfGrantsPrevented)
    {
        // Owner rulings 2026-12-01: changed in Exchange Online as on-premises, and not put to the self-grant check. No
        // grantee notice - there is no person to tell - and the run's administrator mail names each such row.
        if (!selfGrantsPrevented)
            _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["PreventSelfGrant"] = "false" });
        _rowUser = "default";

        var bulk = await Run(mailbox: false, grant, Held, CloudBox, OnPremBox);

        Assert.Equal(["SUCCESS", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        var writes = _h.CallsTo(Write(mailbox: false, grant)); // one on each side
        Assert.Equal(2, writes.Count);
        Assert.All(writes, write => Assert.Equal("Default", ExchangeWriteHarness.Bound(write, "User")?.ToString()));
        Assert.Contains(CloudGuid.ToString("D"), ExchangeWriteHarness.Bound(writes[0], "Identity")!.ToString(), StringComparison.Ordinal);
        Assert.Contains(OnPremGuid.ToString("D"), ExchangeWriteHarness.Bound(writes[1], "Identity")!.ToString(), StringComparison.Ordinal);
        Assert.Equal("Default", ExchangeWriteHarness.Argument(Assert.Single(OnPremWrites()), 1));
        Assert.Empty(_h.CallsTo("Get-Recipient"));
        Assert.DoesNotContain(_h.Forest.Searches, search => search.Contains("=Default)", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Rows("BulkSetCalendar_SelfGrantAttempt"));
        foreach (var row in Rows(Action(mailbox: false, grant)).Concat(Rows(Action(mailbox: false, grant, onPrem: true))))
        {
            Assert.Equal("Success", row.GetProperty("result").GetString());
            Assert.Equal("default", row.GetProperty("affectedUser").GetString());
            Assert.False(row.TryGetProperty(MailboxPermissionService.GranteeDirectoryAuditKey, out _));
            Assert.False(row.TryGetProperty(MailboxPermissionService.GranteeAuditKey, out _));
        }
        Assert.Equal(2, Rows(Action(mailbox: false, grant)).Count + Rows(Action(mailbox: false, grant, onPrem: true)).Count);

        Assert.All(bulk.Entries, entry => Assert.Equal(NoGranteeNotified, entry.NoGranteeNotified));
        var mail = bulk.AdminMailDetail()!;
        Assert.Contains($"NO GRANTEE NOTIFIED - data row 1: {CloudBox} / default (", mail, StringComparison.Ordinal);
        Assert.Contains($"NO GRANTEE NOTIFIED - data row 2: {OnPremBox} / default (", mail, StringComparison.Ordinal);
        await _email.DidNotReceiveWithAnyArgs().SendUserNotificationAsync(default!, default!, default!, default!, default);
        await _email.DidNotReceiveWithAnyArgs().SendUserDigestNotificationAsync(default!, default!, default!, default);
        var told = PeopleTold();
        Assert.Contains(told, text => text.Contains(CloudBox, StringComparison.Ordinal));
        Assert.Contains(told, text => text.Contains(OnPremBox, StringComparison.Ordinal)); // the owners are still told
    }

    [Fact]
    public async Task ACalendarRemovalRowTypedAsTheFolderShowsAnOrphanedEntry_IsSentAsTyped_WithNothingBound_AndRecordsTheSid()
    {
        const string sid = "S-1-5-21-1111111111-2222222222-3333333333-4321";
        _rowUser = "NT User:" + sid;
        _h.FolderPermissionUsers.Add(_rowUser);

        var bulk = await Run(mailbox: false, grant: false, Held, CloudBox, OnPremBox);

        Assert.Equal(["SUCCESS", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.All(_h.CallsTo("Remove-MailboxFolderPermission"), write => Assert.Equal(_rowUser, ExchangeWriteHarness.Bound(write, "User")?.ToString()));
        Assert.Equal(2, _h.CallsTo("Remove-MailboxFolderPermission").Count);
        Assert.Empty(_h.CallsTo("Get-Recipient"));
        Assert.DoesNotContain(_h.Forest.Searches, search => search.Contains(sid, StringComparison.OrdinalIgnoreCase) || search.Contains("NT User", StringComparison.OrdinalIgnoreCase));
        var onPremRow = Assert.Single(Rows(Action(mailbox: false, grant: false, onPrem: true)));
        Assert.Equal(sid, onPremRow.GetProperty(MailboxPermissionService.GranteeDirectoryAuditKey).GetString());
        Assert.Equal(_rowUser, onPremRow.GetProperty("affectedUser").GetString());
    }

    // An orphaned entry removed by its SID has no person behind it: no grantee is mailed, the owners are, and the run's
    // administrators' mail says why no grantee was notified.
    [Fact]
    public async Task ACalendarRemovalRowOfAnOrphanedEntry_MailsNoGrantee_TellsTheOwners_AndSaysWhy()
    {
        const string sid = "S-1-5-21-1111111111-2222222222-3333333333-4321";
        _rowUser = "NT User:" + sid;
        _h.FolderPermissionUsers.Add(_rowUser);

        var bulk = await Run(mailbox: false, grant: false, Held, CloudBox, OnPremBox);

        Assert.Equal(["SUCCESS", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.All(bulk.Entries, entry => Assert.Equal(
            $"No grantee was notified: '{_rowUser}' is an entry of the calendar whose account cannot be found, not a person to mail.", entry.NoGranteeNotified));
        var mail = bulk.AdminMailDetail()!;
        Assert.Contains($"NO GRANTEE NOTIFIED - data row 1: {CloudBox} / {_rowUser} (", mail, StringComparison.Ordinal);
        await _email.DidNotReceiveWithAnyArgs().SendUserNotificationAsync(default!, default!, default!, default!, default);
        await _email.DidNotReceiveWithAnyArgs().SendUserDigestNotificationAsync(default!, default!, default!, default);
        var told = PeopleTold();
        Assert.Contains(told, text => text.Contains(CloudBox, StringComparison.Ordinal));
        Assert.Contains(told, text => text.Contains(OnPremBox, StringComparison.Ordinal));
    }

    // A calendar run that already holds a refusal refuses a later row at its entry, in the run's words, before its target
    // is validated or anything is looked up or sent for it; the permission is not asked again.
    [Fact]
    public async Task ACalendarRowAfterTheRunHoldsARefusal_IsRefusedAtItsEntry_InTheRunsWords_WithNothingLookedUpForIt()
    {
        var asked = 0;

        var bulk = await Run(mailbox: false, grant: true, () => { asked++; return NotHeld(); }, CloudBox, OtherCloudBox);

        Assert.Equal(["FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.All(bulk.Entries, entry => Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, entry.Message));
        Assert.Equal(1, asked);
        Assert.DoesNotContain(_resolver.ReceivedCalls(), call => call.GetArguments().Any(argument => argument?.ToString() == OtherCloudBox));
        Assert.DoesNotContain(_h.Calls.Cast<Hashtable>(), call => call.Values.Cast<object?>().Any(value =>
            value?.ToString() is { } text && (text.Contains(OtherCloudBox, StringComparison.OrdinalIgnoreCase) || text.Contains(OtherCloudGuid.ToString("D"), StringComparison.OrdinalIgnoreCase))));
        Assert.Empty(_h.CallsTo("Set-MailboxFolderPermission"));
        var rows = Rows(Action(mailbox: false, grant: true));
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(SelfGrantRefusalRecord.AuthorizationRefusalStep, row.GetProperty("refusedAt").GetString()));
    }

    // The page's own decision for a single change: a removal typed as an orphaned entry's SID has no grantee to mail; the
    // same text as a grant's user, which is bound like any grantee, is not so excused.
    [Fact]
    public void ARemovalTypedAsAnOrphanedEntrysSid_HasNoGranteeToNotify_AndTheAdministratorsMailSaysSo()
    {
        const string typed = "NT User:S-1-5-21-1111111111-2222222222-3333333333-4321";

        Assert.NotNull(CalendarPermissionService.NoGranteeNotified(typed, removal: true));
        Assert.Null(CalendarPermissionService.NoGranteeNotified(typed));
        Assert.Contains("whose account cannot be found", CalendarPermissionService.AdminMailPermission("Remove", typed, success: true, removal: true), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "network", false, false)]
    [InlineData(false, "network", true, false)]
    [InlineData(true, "system", true, false)]
    [InlineData(false, "self", false, false)]
    [InlineData(true, "Users", false, true)]
    [InlineData(false, "Users", true, true)]
    [InlineData(true, "Everyone", true, true)]
    [InlineData(false, "Everyone", false, true)]
    public async Task AnAccountOrGroupNamedLikeAWindowsPrincipal_IsBoundAndWrittenAsItself_OnPremises_WhateverPreventSelfGrantSays(
        bool mailbox, string name, bool selfGrantsPrevented, bool group)
    {
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["PreventSelfGrant"] = selfGrantsPrevented ? "true" : "false" });
        var account = group
            ? _h.Forest.AddGroup(name, mail: $"{name.ToLowerInvariant()}@contoso.test")
            : _h.Forest.AddUser(name, upn: $"{name}@contoso.test", mail: $"{name}@contoso.test", proxies: [$"SMTP:{name}@contoso.test"]);
        _h.HoldsACalendarEntry(name, account.Guid.ToString("D"));
        _rowUser = name;

        var bulk = await Run(mailbox, grant: true, Held, OnPremBox);

        var entry = Assert.Single(bulk.Entries);
        Assert.True(entry.Status == "SUCCESS", entry.Message);
        var writes = OnPremWrites();
        Assert.NotEmpty(writes);
        Assert.All(writes, write => Assert.Equal(account.Guid, Guid.Parse(ExchangeWriteHarness.Argument(write, 1)!)));
        Assert.Equal(account.Guid.ToString("D"),
            Assert.Single(Rows(Action(mailbox, grant: true, onPrem: true))).GetProperty(MailboxPermissionService.GranteeDirectoryAuditKey).GetString());
    }

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task ABareWindowsPrincipalNameThatBindsNoAccount_IsRefused_SayingHowToTypeThePrincipal(bool mailbox, bool grant)
    {
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["PreventSelfGrant"] = "false" });
        _rowUser = "network";

        var bulk = await Run(mailbox, grant, Held, OnPremBox);

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Contains(@" To name the Windows principal NT AUTHORITY\NETWORK rather than an account, type its SID (S-1-5-2) or its full name (NT AUTHORITY\NETWORK)"
            + (grant ? "; with Prevent Self-Grant on, a grant to it is refused." : "."), entry.Message, StringComparison.Ordinal);
        Assert.Empty(OnPremWrites());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABareWindowsPrincipalNameThatBindsNoOne_UnderPreventSelfGrant_OrInExchangeOnline_SaysWhatHoldsThere(bool mailbox)
    {
        _rowUser = "network"; // Prevent Self-Grant on, as by default: the check finds the name nowhere

        var bulk = await Run(mailbox, grant: true, Held, OnPremBox);

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Contains(@" To name the Windows principal NT AUTHORITY\NETWORK rather than an account, type its SID (S-1-5-2) or its full name (NT AUTHORITY\NETWORK), "
            + "on a mailbox that lives on-premises (Exchange Online holds no recipient for one); with Prevent Self-Grant on, a grant to it is refused.",
            entry.Message, StringComparison.Ordinal);
        Assert.Empty(OnPremWrites());
        Assert.Equal(@" Exchange Online holds no recipient for the Windows principal NT AUTHORITY\NETWORK: one can be named only on a mailbox that lives on-premises.",
            ExchangeServiceBase.WellKnownSpellingHint("network", onPremises: false));
    }

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task AnOnPremisesRowForAWellKnownPrincipal_IsWrittenByItsOwnName_WithNothingBoundOrLookedUp_AndNoGranteeTold(bool mailbox, bool grant)
    {
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["PreventSelfGrant"] = "false" });
        _rowUser = @"nt authority\authenticated users";
        _h.FolderPermissionUsers.Add(@"NT AUTHORITY\Authenticated Users");

        var bulk = await Run(mailbox, grant, Held, OnPremBox);

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("SUCCESS", entry.Status);
        Assert.Equal(@"NT AUTHORITY\Authenticated Users", ExchangeWriteHarness.Argument(Assert.Single(OnPremWrites()), 1));
        Assert.Empty(_h.CallsTo("Get-Recipient"));
        Assert.DoesNotContain(_h.Forest.Searches, search => search.Contains("authenticated", StringComparison.OrdinalIgnoreCase));
        var row = Assert.Single(Rows(Action(mailbox, grant, onPrem: true)));
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal(@"nt authority\authenticated users", row.GetProperty("affectedUser").GetString());
        Assert.False(row.TryGetProperty(MailboxPermissionService.GranteeDirectoryAuditKey, out _));
        await _email.DidNotReceiveWithAnyArgs().SendUserNotificationAsync(default!, default!, default!, default!, default);
        await _email.DidNotReceiveWithAnyArgs().SendUserDigestNotificationAsync(default!, default!, default!, default);
        Assert.Contains(PeopleTold(), text => text.Contains(OnPremBox, StringComparison.Ordinal)); // the owner is still told
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARowRefusedAtItsGranteesBinding_OnEitherSide_IsRecordedAsRefusedBeforeAnythingWasSent(bool mailbox)
    {
        // Exchange Online cannot be asked who the cloud row's grantee is; the forest holds nobody under the on-premises row's.
        _h.Failures["Get-Recipient"] = ExchangeWriteHarness.ServiceError("The stand-in could not look the recipient up.");

        var bulk = await RunRows(mailbox, grant: false, Held, (CloudBox, Trustee), (OnPremBox, "ghost@contoso.test"));

        Assert.Equal(["FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.StartsWith("Refused: Exchange Online could not be asked who", bulk.Entries[0].Message, StringComparison.Ordinal);
        Assert.Contains("no account or group of this forest is named 'ghost@contoso.test'", bulk.Entries[1].Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo(Write(mailbox, grant: false)));
        foreach (var row in Rows(Action(mailbox, grant: false)).Concat(Rows(Action(mailbox, grant: false, onPrem: true))))
        {
            Assert.Equal("Failed", row.GetProperty("result").GetString());
            Assert.Equal(ExchangeServiceBase.IdentityBindingRefusalStep, row.GetProperty("refusedAt").GetString());
            Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        }
        Assert.Equal(2, Rows(Action(mailbox, grant: false)).Count + Rows(Action(mailbox, grant: false, onPrem: true)).Count);
    }

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task AnOnPremisesRowForAWellKnownPrincipalTypedByItsSid_IsWrittenByThatSid_NeverByAnEnglishName(bool mailbox, bool grant)
    {
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["PreventSelfGrant"] = "false" });
        _rowUser = " S-1-5-11 ";
        _h.FolderPermissionUsers.Add("S-1-5-11");

        var bulk = await Run(mailbox, grant, Held, OnPremBox);

        var entry = Assert.Single(bulk.Entries);
        Assert.True(entry.Status == "SUCCESS", entry.Message);
        Assert.Equal("S-1-5-11", ExchangeWriteHarness.Argument(Assert.Single(OnPremWrites()), 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOnPremisesCalendarRowForAWellKnownPrincipalThatHoldsNoEntry_IsAddedByItsName_OrFailsInExchangesWords(bool exchangeRefuses)
    {
        const string invalid = "The user \"NT AUTHORITY\\Authenticated Users\" is either not valid SMTP address, or there is no matching information.";
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["PreventSelfGrant"] = "false" });
        _rowUser = @"NT AUTHORITY\Authenticated Users"; // no entry of its own on the calendar: the Set is answered so, and an Add follows
        if (exchangeRefuses)
            _h.Failures["Add-MailboxFolderPermission"] = ExchangeWriteHarness.RefusedOnPrem(invalid);

        var bulk = await Run(mailbox: false, grant: true, Held, OnPremBox);

        var entry = Assert.Single(bulk.Entries);
        var writes = OnPremWrites();
        Assert.Equal([CalendarPermissionService.OnPremSetScript, CalendarPermissionService.OnPremAddScript], writes.Select(write => (string)write["Script"]!));
        Assert.All(writes, write => Assert.Equal(_rowUser, ExchangeWriteHarness.Argument(write, 1)));
        if (exchangeRefuses)
        {
            Assert.Equal("FAILED", entry.Status);
            Assert.Contains(invalid.TrimEnd('.'), entry.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(entry.Status == "SUCCESS", entry.Message);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremisesMailboxRowExchangeAnswersAsChangingNothing_IsNoChange_InTheRowAndTheRecord_AndNobodyIsTold(bool grant)
    {
        _h.ModuleConfig.SaveModuleConfig("MailboxPermissions", new Dictionary<string, string> { ["PreventSelfGrant"] = "false" });
        _rowUser = @"NT AUTHORITY\SELF";
        _h.Warnings[Write(mailbox: true, grant)] = grant
            ? "The appropriate access control entry is already present on the object for account \"NT AUTHORITY\\SELF\"."
            : "Can't remove the access control entry on the object for account \"NT AUTHORITY\\SELF\" because the ACE isn't present.";

        var bulk = await Run(mailbox: true, grant, Held, OnPremBox);

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("SUCCESS", entry.Status);
        Assert.StartsWith(@"No change: NT AUTHORITY\SELF ", entry.Message, StringComparison.Ordinal);
        var row = Assert.Single(Rows(Action(mailbox: true, grant, onPrem: true)));
        Assert.True(row.GetProperty(MailboxPermissionService.NothingChangedAuditKey).GetBoolean());
        Assert.Empty(PeopleTold());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhileSelfGrantsArePrevented_AGrantToAWellKnownPrincipal_IsRefusedSayingWhy(bool mailbox)
    {
        _rowUser = "S-1-1-0";

        var bulk = await Run(mailbox, grant: true, Held, OnPremBox);

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Contains("'Everyone' is a well-known principal that stands for every account, so a right granted to it can be granted to you through it",
            entry.Message, StringComparison.Ordinal);
        Assert.Empty(OnPremWrites());
    }

    [Fact]
    public async Task WhileSelfGrantsArePrevented_ABuiltInEntryRowIsWritten_AndARowGrantingToTheOperatorInTheSameRunIsStillRefused()
    {
        var bulk = await RunRows(mailbox: false, grant: true, Held,
            (CloudBox, "Anonymous"), (CloudBox, ExchangeWriteHarness.OperatorUpn), (OnPremBox, "Anonymous"), (OnPremBox, ExchangeWriteHarness.OperatorUpn));

        Assert.Equal(["SUCCESS", "FAILED", "SUCCESS", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.StartsWith("Access denied", bulk.Entries[1].Message, StringComparison.Ordinal);
        Assert.StartsWith("Access denied", bulk.Entries[3].Message, StringComparison.Ordinal);
        Assert.Equal(2, Rows("BulkSetCalendar_SelfGrantAttempt").Count);
        Assert.All(Rows("BulkSetCalendar_SelfGrantAttempt"), row => Assert.Equal(ExchangeWriteHarness.OperatorUpn, row.GetProperty("affectedUser").GetString()));
        var writes = _h.CallsTo("Set-MailboxFolderPermission"); // the two built-in entry rows, one on each side
        Assert.Equal(2, writes.Count);
        Assert.All(writes, write => Assert.Equal("Anonymous", ExchangeWriteHarness.Bound(write, "User")?.ToString()));
    }

    [Fact]
    public async Task OnMailboxPermissions_AGranteeNamedDefault_IsAnOrdinaryName_PutToTheSelfGrantCheck()
    {
        // The exemption is Calendar Permissions' alone: a Full Access row for "Default" is checked as any grantee, and
        // neither Exchange nor the directory holds it, so the check could not be completed and the row is refused.
        _rowUser = "Default";

        var bulk = await Run(mailbox: true, grant: true, Held, CloudBox, OnPremBox);

        Assert.Equal(["FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.All(bulk.Entries, entry => Assert.Contains("'Default'", entry.Message, StringComparison.Ordinal));
        Assert.Empty(_h.CallsTo("Add-MailboxPermission"));
        Assert.Empty(OnPremWrites());
        Assert.All(bulk.Entries, entry => Assert.Null(entry.NoGranteeNotified));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    public async Task ThePermissionWithdrawnBetweenTwoRows_RefusesEveryLaterRow_OnEitherSide_WithNothingSent_AndSaysWhy(bool mailbox, bool grant, bool disable)
    {
        {
            var bulk = await RunWithdrawingAfterTheFirstRow(mailbox, grant, disable);

            // The first row - on-premises - was asked and written; the access goes; the cloud row after it and every
            // later row is refused, on either side, and the permission is not asked again.
            Assert.Equal(["SUCCESS", "FAILED", "FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
            Assert.Equal(1, bulk.SuccessCount);
            Assert.Equal(3, bulk.FailedCount);
            Assert.All(bulk.Entries.Skip(1), entry => Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, entry.Message));
            Assert.Equal([$"{CloudBox}/{Trustee}: {SelfGrantRefusalRecord.ReauthorizationDenied}",
                $"{OtherOnPremBox}/{Trustee}: {SelfGrantRefusalRecord.ReauthorizationDenied}",
                $"{OtherCloudBox}/{Trustee}: {SelfGrantRefusalRecord.ReauthorizationDenied}"], bulk.Errors);

            // Nothing of a later row was sent to either side, nor its location read.
            Assert.Single(OnPremWrites());
            Assert.Contains(OnPremGuid.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo(Write(mailbox, grant))), "Identity")!.ToString(),
                StringComparison.Ordinal); // the first row's write alone

            // Each refused row is recorded as the row's own change, refused at the authorization step, nothing attempted.
            var refused = Rows(Action(mailbox, grant));
            Assert.Equal(3, refused.Count);
            Assert.All(refused, row =>
            {
                Assert.Equal("Failed", row.GetProperty("result").GetString());
                Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, row.GetProperty("error").GetString());
                Assert.Equal(SelfGrantRefusalRecord.AuthorizationRefusalStep, row.GetProperty("refusedAt").GetString());
                Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
            });
            Assert.Contains($"FAILED - data row 2: {CloudBox} / {Trustee} ", bulk.AdminMailDetail(), StringComparison.Ordinal);
            Assert.False(bulk.AnyUnconfirmed);
        }
    }

    // A run over the four boxes, on-premises first, whose permission is asked as the page asks it - the module's policy
    // decided by the application's own handler over real stores - and withdrawn once the first row was written: the
    // operator's group is taken off the module, or the module is disabled.
    private async Task<BulkOperationResult> RunWithdrawingAfterTheFirstRow(bool mailbox, bool grant, bool disable)
    {
        var module = mailbox ? "MailboxPermissions" : "CalendarPermissions";
        using var stores = new JobAuthorizationStores(module, module);
        var policies = stores.Policies();
        var holder = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, ExchangeWriteHarness.OperatorLogonName),
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.GroupSid, JobAuthorizationStores.GroupSid)], "test"));
        var asks = 0;
        async Task<string?> Ask()
        {
            if (++asks == 3) // the first row asked as it was routed and again immediately before its command
            {
                if (disable) stores.DisableModule();
                else stores.RemoveAccess();
            }
            return (await policies.AuthorizeAsync(holder, null, module)).Succeeded ? null : SelfGrantRefusalRecord.ReauthorizationDenied;
        }

        var bulk = await Run(mailbox, grant, Ask, OnPremBox, CloudBox, OtherOnPremBox, OtherCloudBox);
        Assert.Equal(3, asks);
        return bulk;
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task APermissionThatCannotBeAsked_RefusesEveryRow_OnEitherSide_AndIsNeverTakenAsHeld(bool mailbox, bool grant, bool throws)
    {
        Func<Task<string?>>? permission = throws ? () => Task.FromException<string?>(new InvalidOperationException("the stand-in policy store is unreadable")) : null;

        var bulk = await Run(mailbox, grant, permission, OnPremBox, CloudBox);

        Assert.Equal(["FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.All(bulk.Entries, entry => Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, entry.Message));
        Assert.Empty(OnPremWrites());
        Assert.Empty(_h.CallsTo(Write(mailbox, grant)));
        Assert.Equal(2, bulk.FailedCount);
    }

    // A check of the operator that does not answer in time on the second row is a check that could not be made: a refusal
    // of the operator, so it stops the run. The store answering again for the third row writes nothing more - the run
    // keeps the time-out's refusal, typed, for every later row, and asks nothing more.
    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task AnOperatorCheckThatTimesOutOnTheSecondRow_StopsTheRun_ThoughTheStoreAnswersAgainForTheThird(bool mailbox, bool grant)
    {
        var bound = TimeSpan.FromSeconds(2);
        var asks = 0;
        var permission = WriteAuthorityStandIn.Permission(_ =>
        {
            // The first row is asked as it is routed and again immediately before its command; the second row's route ask stalls.
            if (Interlocked.Increment(ref asks) == 3)
                Thread.Sleep(bound * 3);
            return true;
        }, SelfGrantRefusalRecord.ReauthorizationDenied).WithBound(bound);
        var csv = new StringBuilder(mailbox ? "Target,User,FullAccess,SendAs,AutoMapping\n" : "Target,User,AccessRight\n");
        foreach (var target in new[] { CloudBox, OtherCloudBox, OnPremBox, OtherOnPremBox })
            csv.Append(mailbox ? $"{target},{Trustee},True,False,False\n" : $"{target},{Trustee},Reviewer\n");
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv.ToString()));

        var bulk = mailbox
            ? await new MailboxService(_h, _rig).ProcessMailboxPermissionsCsvAsync(stream, grant, _validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit,
                _email, Ip, Ticket, actingUser: _h.Operator, permission: permission)
            : await new CalendarService(_h, _rig).ProcessCalendarPermissionsCsvAsync(stream, grant, _validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit,
                _email, Ip, Ticket, actingUser: _h.Operator, permission: permission);

        Assert.Equal(["SUCCESS", "FAILED", "FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        // The first row's write was issued under the run's permission, so the check that could not be made does not say
        // nothing was written.
        Assert.All(bulk.Entries.Skip(1), entry => Assert.Equal(AuthorizationRecheck.UnreadableAfterAWrite, entry.Message));
        Assert.Single(_h.CallsTo(Write(mailbox, grant))); // the first row's write alone
        Assert.Empty(OnPremWrites());
        Assert.Equal(3, asks); // nothing more was asked once the check timed out
        var refused = Rows(Action(mailbox, grant)).Where(row => row.GetProperty("result").GetString() == "Failed").ToList();
        Assert.Equal(3, refused.Count);
        Assert.All(refused, row =>
        {
            Assert.Equal(AuthorizationRecheck.UnreadableAfterAWrite, row.GetProperty("error").GetString());
            Assert.Equal(SelfGrantRefusalRecord.AuthorizationRefusalStep, row.GetProperty("refusedAt").GetString());
            Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
        });
    }

    // ---- a location that cannot be read refuses the row; it is never taken for a cloud mailbox ------------------------

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task ALocationThatCannotBeRead_RefusesThatRow_WithNothingWritten_AndIsNeverTakenForACloudMailbox(bool mailbox, bool grant)
    {
        // Exchange Online holds this mailbox: a row taken for a cloud mailbox would be written there.
        _rig.Location = checkedMailbox => checkedMailbox!.ExchangeGuid == CloudGuid
            ? Task.FromException<string>(new InvalidOperationException("Exchange Online could not be asked: the stand-in session timed out."))
            : null;

        var bulk = await Run(mailbox, grant, Held, CloudBox, OtherCloudBox);

        Assert.Equal(["FAILED", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        var refusal = $"Could not determine mailbox location for {CloudBox}: Exchange Online could not be asked: the stand-in session timed out. Nothing was written.";
        Assert.Equal(refusal, bulk.Entries[0].Message);
        Assert.Equal(1, bulk.FailedCount);
        Assert.Equal(1, bulk.SuccessCount);

        // Only the second row was written, and nothing was asked of Exchange Online for the first after its check.
        var write = Assert.Single(_h.CallsTo(Write(mailbox, grant)));
        Assert.Contains(OtherCloudGuid.ToString("D"), ExchangeWriteHarness.Bound(write, "Identity")!.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(_h.Calls.Cast<Hashtable>(), call => ExchangeWriteHarness.Bound(call, "Identity")?.ToString()?.Contains(CloudGuid.ToString("D"), StringComparison.Ordinal) == true);
        Assert.Empty(OnPremWrites());

        var rows = Rows(Action(mailbox, grant));
        Assert.Equal(["Failed", "Success"], rows.Select(row => row.GetProperty("result").GetString()));
        Assert.Equal(refusal, rows[0].GetProperty("error").GetString());
        Assert.Equal(ExchangeServiceBase.LocationRefusalStep, rows[0].GetProperty("refusedAt").GetString());
        Assert.False(rows[0].GetProperty("mutationAttempted").GetBoolean());
        Assert.DoesNotContain(PeopleTold(), text => text == CloudBox || text.StartsWith(CloudBox + " ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineThatFailsTheLocationRead_RefusesTheRow_ThroughTheRealRead(bool mailbox)
    {
        _h.Failures["Get-Mailbox"] = "The stand-in could not read the mailbox.";

        var bulk = await Run(mailbox, grant: true, Held, CloudBox);

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Equal($"Could not determine mailbox location for {CloudBox}: Exchange Online could not be asked: The stand-in could not read the mailbox. Nothing was written.", entry.Message);
        Assert.Empty(_h.Writes);
        Assert.Equal(0, _rig.Connects); // on-premises is not asked about a mailbox Exchange Online did not answer for
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMailboxNeitherSideHolds_IsRefused_InTheSingleChangesWords(bool mailbox)
    {
        var bulk = await Run(mailbox, grant: true, Held, NowhereBox, CloudBox);

        Assert.Equal(["FAILED", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal($"Could not determine mailbox location for {NowhereBox}. No cloud mailbox, on-prem mailbox, or on-prem remote mailbox was found. Nothing was written.",
            bulk.Entries[0].Message);
        Assert.Equal(["Get-Mailbox", "Get-RemoteMailbox"], _h.CallsTo("Invoke-Command").Select(call => ((string)call["Script"]!).Split(' ')[1]));
        Assert.Empty(OnPremWrites());
        Assert.Single(_h.CallsTo(Write(mailbox, grant: true)));
    }

    // ---- a check that validated no mailbox is refused as every write refuses it -----------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARowWhoseCheckValidatedNoMailbox_IsRefusedInTheWordsEveryWriteRefusesItIn_NotAsAMailboxThatWasNotFound_AndNothingIsRead(bool mailbox)
    {
        var locationReads = 0;
        var asked = 0;
        _rig.Location = _ => { locationReads++; return Task.FromResult("Cloud"); };
        Func<Task<string?>> permission = () => { asked++; return Held(); };

        var route = mailbox
            ? await new MailboxService(_h, _rig).Route(CloudBox, null, permission)
            : await new CalendarService(_h, _rig).Route(CloudBox, null, permission);

        Assert.Equal($"Refused: no mailbox identity was validated for '{CloudBox}', so nothing was written. A change is written only to the mailbox the "
            + "protection check resolved, never to the address as typed.", route.Refusal);
        Assert.Equal(ValidatedMailbox.Refusal(CloudBox), route.Refusal);
        Assert.NotEqual(ExchangeServiceBase.LocationUnknown(CloudBox), route.Refusal);
        Assert.Equal(ExchangeServiceBase.MailboxIdentityRefusalStep, route.RefusedAt);
        Assert.False(route.OnPrem);
        Assert.Equal(0, locationReads);
        Assert.Equal(0, asked);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _rig.Connects);

        // A validated mailbox is still routed by where it lives.
        var routed = mailbox
            ? await new MailboxService(_h, _rig).Route(CloudBox, ExchangeWriteHarness.Validated(CloudGuid), permission)
            : await new CalendarService(_h, _rig).Route(CloudBox, ExchangeWriteHarness.Validated(CloudGuid), permission);
        Assert.Null(routed.Refusal);
        Assert.Equal(1, locationReads);
        Assert.Equal(1, asked); // a cloud row is asked the module's permission too
    }

    [Theory]
    [InlineData("MailboxPermissions.razor", "MailboxService")]
    [InlineData("CalendarPermissions.razor", "CalendarService")]
    public void ThePage_RefusesASingleChangeWhoseCheckValidatedNoMailbox_InTheSameWords_BeforeItsLocationIsRead(string file, string service)
    {
        var page = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", file));
        var single = page[page.IndexOf("private async Task SubmitSingle()", StringComparison.Ordinal)..];
        single = single[..single.IndexOf("private Task HandleCsvUpload(", StringComparison.Ordinal)];

        var guard = single.IndexOf("if (validation.Mailbox is null)", StringComparison.Ordinal);
        var refusal = single.IndexOf("result = PermissionResult.Fail(Refused(ValidatedMailbox.Refusal(target)));", StringComparison.Ordinal);
        var location = single.IndexOf($"location = await {service}.GetMailboxLocationAsync(validation.Mailbox, activity.CancellationToken);", StringComparison.Ordinal);
        Assert.True(guard > 0 && guard < refusal && refusal < location, "the refusal is made, and returned from, before the location read");
    }

    // ---- what the on-premises side needs and the run does not have ---------------------------------------------------

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task WithNoOnPremisesCredentialOrServer_EveryOnPremisesRowIsRefused_WithThePlainReason_AndTheCloudRowsAreUnaffected(bool mailbox, bool grant, bool credential)
    {
        if (credential)
            _rig.NoCredentialFor.Add("*");
        else
            _rig.ServerSet = false;

        var bulk = await Run(mailbox, grant, Held, OnPremBox, CloudBox, OtherOnPremBox);

        Assert.Equal(["FAILED", "SUCCESS", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        var reason = credential
            ? "the module's on-premises Exchange credentials could not be retrieved"
            : "on-premises Exchange is not configured (OnPremExchange:ServerUri is not set)";
        Assert.Equal($"Could not determine mailbox location for {OnPremBox}: on-premises Exchange could not be asked: {reason}. Nothing was written.", bulk.Entries[0].Message);
        Assert.Equal($"Could not determine mailbox location for {OtherOnPremBox}: on-premises Exchange could not be asked: {reason}. Nothing was written.", bulk.Entries[2].Message);
        Assert.Equal(0, _rig.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Single(_h.CallsTo(Write(mailbox, grant)));
        Assert.Equal(2, bulk.FailedCount);
    }

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task AnOnPremisesCredentialThatIsGoneByTheWrite_RefusesTheRow_AsTheSingleOnPremisesWriteDoes_WithNothingWritten(bool mailbox, bool grant)
    {
        _rig.NoCredentialFor.Add(mailbox ? "on-prem mailbox permission operation" : "on-prem calendar permission operation");

        var bulk = await Run(mailbox, grant, Held, OnPremBox, CloudBox);

        Assert.Equal(["FAILED", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal("Cannot connect to on-prem Exchange: credentials unavailable.", bulk.Entries[0].Message);
        Assert.Empty(OnPremWrites());
        Assert.Equal(1, _rig.Connects); // the location read's session; none for a write that has no credential
        Assert.Single(_h.CallsTo(Write(mailbox, grant)));
        var row = Assert.Single(Rows(Action(mailbox, grant, onPrem: true)));
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal("Cannot connect to on-prem Exchange: credentials unavailable.", row.GetProperty("error").GetString());
    }

    // ---- a failed on-premises row fails the run's count, and the rows after it still run -----------------------------

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task AnOnPremisesRowThatExchangeRefuses_IsAFailedRow_TheRunIsNotReportedClean_AndTheNextRowStillRuns(bool mailbox, bool grant)
    {
        // The stand-in refuses the write for every mailbox, on either side: the on-premises row fails where it is written.
        // One refusal, handed over in each side's own shape: the stand-in remote session makes it a remoting record on
        // the error stream, as on-premises Exchange's comes back; Exchange Online's is the module's record, thrown.
        _rig.Location = checkedMailbox => checkedMailbox!.ExchangeGuid == OnPremGuid ? null : Task.FromResult("Unknown");
        _h.Failures[Write(mailbox, grant)] = ExchangeWriteHarness.Refused("Access is denied for the stand-in.");

        var bulk = await Run(mailbox, grant, Held, OnPremBox, CloudBox);

        Assert.Equal(["FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal(0, bulk.SuccessCount);
        Assert.Equal(2, bulk.FailedCount);
        Assert.Contains("Access is denied for the stand-in", bulk.Entries[0].Message, StringComparison.Ordinal);
        Assert.Contains("(on-premises)", bulk.Entries[0].Message, StringComparison.Ordinal);
        Assert.Single(OnPremWrites());
        var row = Assert.Single(Rows(Action(mailbox, grant, onPrem: true)));
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Contains("Access is denied for the stand-in", row.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(PeopleTold());

        // The row after it ran: it was looked at, and refused for its own reason.
        Assert.Equal(ExchangeServiceBase.LocationUnknown(CloudBox), bulk.Entries[1].Message);
    }

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task TheRowsAfterAFailedOnPremisesRow_AreStillWritten_OnEachSide_AndRecordedAsWritten(bool mailbox, bool grant)
    {
        // On-premises Exchange refuses the first row's write, and only that one: the stand-in stops refusing as the
        // second write is sent.
        var writes = 0;
        _h.Failures[Write(mailbox, grant)] = ExchangeWriteHarness.Refused("Access is denied for the stand-in.");
        _h.AtCall = command =>
        {
            if (command == Write(mailbox, grant) && ++writes == 2)
                _h.Failures.Remove(Write(mailbox, grant));
        };

        var bulk = await Run(mailbox, grant, Held, OnPremBox, CloudBox, OtherOnPremBox);

        Assert.Equal(["FAILED", "SUCCESS", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal(2, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        Assert.Contains("Access is denied for the stand-in", bulk.Entries[0].Message, StringComparison.Ordinal);
        Assert.Contains("(on-premises)", bulk.Entries[0].Message, StringComparison.Ordinal);

        // All three writes were sent, each to its own mailbox: the failed row's, then the cloud row's in Exchange Online
        // and the second on-premises row's in the on-premises session.
        Assert.Equal([OnPremGuid, CloudGuid, OtherOnPremGuid], _h.CallsTo(Write(mailbox, grant)).Select(call =>
            new[] { OnPremGuid, CloudGuid, OtherOnPremGuid }.Single(guid =>
                ExchangeWriteHarness.Bound(call, "Identity")!.ToString()!.Contains(guid.ToString("D"), StringComparison.Ordinal))));
        Assert.Equal(2, OnPremWrites().Count);

        Assert.Equal(["Failed", "Success"], Rows(Action(mailbox, grant, onPrem: true)).Select(row => row.GetProperty("result").GetString()));
        Assert.Equal([OnPremBox, OtherOnPremBox], Rows(Action(mailbox, grant, onPrem: true)).Select(row => row.GetProperty("target").GetString()));
        Assert.Equal("Success", Assert.Single(Rows(Action(mailbox, grant))).GetProperty("result").GetString());

        // The written rows' people are told; the failed row's are not.
        var told = PeopleTold();
        Assert.Contains(told, text => text == CloudBox || text.StartsWith(CloudBox + " ", StringComparison.Ordinal));
        Assert.Contains(told, text => text == OtherOnPremBox || text.StartsWith(OtherOnPremBox + " ", StringComparison.Ordinal));
        Assert.DoesNotContain(told, text => text == OnPremBox || text.StartsWith(OnPremBox + " ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremisesRowWhoseSessionBreaksOnceSent_IsRecordedAsUndetermined_NeverAsApplied(bool mailbox)
    {
        _h.OnPremTransportFailures[Write(mailbox, grant: true)] = "The stand-in session was lost.";

        var bulk = await Run(mailbox, grant: true, Held, OnPremBox);

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Equal(0, bulk.SuccessCount);
        Assert.Contains("could not be confirmed", entry.Message, StringComparison.Ordinal);
        var row = Assert.Single(Rows(Action(mailbox, grant: true, onPrem: true)));
        Assert.Equal("Undetermined", row.GetProperty("result").GetString());
        Assert.Empty(PeopleTold());
    }

    // ---- a calendar level is one of the level names, and the level written is the level recorded --------------------------

    private Task<BulkOperationResult> RunCalendarLevels(params (string Target, string Level)[] rows) =>
        new CalendarService(_h, _rig).ProcessCalendarPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes("Target,User,AccessRight\n" + string.Concat(rows.Select(row => $"{row.Target},{Trustee},\"{row.Level}\"\n")))),
            isSet: true, _validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, _email, Ip, Ticket, actingUser: _h.Operator, permission: CalendarPermission(Held));

    [Theory]
    [InlineData("2")]
    [InlineData("99")]
    [InlineData("-1")]
    [InlineData("Editor,Reviewer")]
    [InlineData("Reviewer, 2")]
    [InlineData("Reviewr")]
    [InlineData("")]
    public async Task ACalendarLevelThatIsNotALevelName_IsRefusedAsTheRowsOwnError_WithNothingWritten_OnEitherSide_AndTheNextRowRuns(string typed)
    {
        var bulk = await RunCalendarLevels((CloudBox, typed), (OnPremBox, typed), (OtherCloudBox, "Reviewer"));

        Assert.Equal(["FAILED", "FAILED", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        var refusal = $"'{typed}' is not a calendar permission level. Use one of: None, Owner, PublishingEditor, Editor, PublishingAuthor, Author, "
            + "NonEditingAuthor, Reviewer, Contributor, AvailabilityOnly, LimitedDetails. Nothing was written.";
        Assert.Equal(refusal, bulk.Entries[0].Message);
        Assert.Equal(refusal, bulk.Entries[1].Message);
        Assert.Equal(2, bulk.FailedCount);

        // Nothing of the refused rows reached Exchange on either side: one write, the last row's, at the level it names.
        var write = Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Contains(OtherCloudGuid.ToString("D"), ExchangeWriteHarness.Bound(write, "Identity")!.ToString(), StringComparison.Ordinal);
        Assert.Equal("Reviewer", ExchangeWriteHarness.Bound(write, "AccessRights")?.ToString());
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        Assert.Empty(OnPremWrites());
        Assert.Equal(0, _rig.Connects);

        var refused = Rows("BulkSetCalendar_InvalidAccessRight");
        Assert.Equal(2, refused.Count);
        Assert.All(refused, row =>
        {
            Assert.Equal("Failed", row.GetProperty("result").GetString());
            Assert.Equal(refusal, row.GetProperty("error").GetString());
        });
        Assert.DoesNotContain(PeopleTold(), text => new[] { CloudBox, OnPremBox }.Any(refusedBox =>
            text == refusedBox || text.StartsWith(refusedBox + " ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("Reviewer")]
    [InlineData("reviewer")]
    [InlineData("REVIEWER")]
    [InlineData(" Reviewer ")]
    public async Task ACalendarLevelName_InAnyCase_IsWrittenAsThatLevel_AndTheRecordTheEntryAndTheMailNameTheLevelWritten(string typed)
    {
        var bulk = await RunCalendarLevels((CloudBox, typed), (OnPremBox, typed));

        Assert.Equal(["SUCCESS", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.All(bulk.Entries, entry => Assert.Equal("Reviewer", entry.Permission));
        Assert.All(_h.CallsTo("Set-MailboxFolderPermission"), call => Assert.Equal("Reviewer", ExchangeWriteHarness.Bound(call, "AccessRights")?.ToString()));
        Assert.Equal(2, _h.CallsTo("Set-MailboxFolderPermission").Count);
        Assert.Equal("Reviewer", Assert.Single(Rows("BulkSetCalendar")).GetProperty("accessRight").GetString());
        Assert.Equal("Reviewer", Assert.Single(Rows("BulkSetCalendar_OnPrem")).GetProperty("accessRight").GetString());
        Assert.Contains("Calendar Reviewer", PeopleTold());
        Assert.DoesNotContain(PeopleTold(), text => text.StartsWith("Calendar ", StringComparison.Ordinal) && text != "Calendar Reviewer");
    }

    [Fact]
    public void TheLevelNames_AreTheOnlyLevels_ANumberIsNotOne()
    {
        Assert.All(Enum.GetNames<CalendarAccessRight>(), name =>
        {
            Assert.True(CalendarPermissionService.TryParseLevel(name.ToLowerInvariant(), out var level));
            Assert.Equal(name, level.ToString());
        });
        foreach (var notALevel in new[] { "0", "1", "10", "11", "Owner,Editor", "Owner Editor", null, " " })
            Assert.False(CalendarPermissionService.TryParseLevel(notALevel, out _));
    }

    // ---- a row whose audit record was not written says so, and stays what it was ------------------------------------------

    [Theory]
    [InlineData(true, "dropped")]
    [InlineData(false, "dropped")]
    [InlineData(true, "throws")]
    [InlineData(false, "throws")]
    public async Task ACalendarCsvRowWhoseAuditRecordWasNotWritten_SaysSoInItsEntry_IsNeverAnErrorEntry_AndTheRunGoesOn(bool grant, string how)
    {
        // A written cloud row, a written on-premises row and another written cloud row: no row's record is written.
        var csv = new MemoryStream(Encoding.UTF8.GetBytes(
            $"Target,User,AccessRight\n{CloudBox},{Trustee},Reviewer\n{OnPremBox},{Trustee},Reviewer\n{OtherCloudBox},{Trustee},Reviewer\n"));
        var held = new List<FileStream>();
        var audit = _h.Audit;
        if (how == "dropped")
        {
            // The audit file of this minute and the next held with no sharing: the writer drops each row and says so.
            var now = DateTime.Now;
            held.AddRange(new[] { now, now.AddMinutes(1) }.Select(date => _h.Jsonl.GetAuditLogPaths(date).Last()).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)));
        }
        else
        {
            audit = new AuditService(null!, _h.Trace); // no writer: every record throws, as a writer that throws would
        }

        BulkOperationResult bulk;
        try
        {
            bulk = await new CalendarService(_h, _rig).ProcessCalendarPermissionsCsvAsync(csv, grant, _validator, ExchangeWriteHarness.OperatorLogonName, audit,
                _email, Ip, Ticket, actingUser: _h.Operator, permission: CalendarPermission(Held));
        }
        finally
        {
            held.ForEach(stream => stream.Dispose());
        }

        // Every row ran; each written row is still a success saying its record was not written, and none became an error entry.
        Assert.Equal(["SUCCESS", "SUCCESS", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal(3, bulk.SuccessCount);
        Assert.Equal(0, bulk.FailedCount);
        Assert.Empty(bulk.Errors);
        Assert.Equal(3, _h.CallsTo(Write(mailbox: false, grant)).Count);
        Assert.All(bulk.Entries, entry => Assert.EndsWith(" " + SelfGrantRefusalRecord.AuditRowNotWritten, entry.Message, StringComparison.Ordinal));
        Assert.StartsWith(grant ? $"{Trustee} granted Reviewer permission on the calendar of {CloudBox}" : $"Calendar permission removed for {Trustee} on the calendar of {CloudBox}",
            bulk.Entries[0].Message, StringComparison.Ordinal);
        Assert.Empty(_h.AuditRows());

        // The people of the written rows are still told: their change was made.
        Assert.Contains(PeopleTold(), text => text.Contains(CloudBox, StringComparison.Ordinal));
        Assert.Contains(PeopleTold(), text => text.Contains(OnPremBox, StringComparison.Ordinal));
    }

    // ---- the run's one administrator mail names the rows that failed -------------------------------------------------------

    private const string ReportPointer = BulkOperationResult.DataRowNumbering + "\n" + "Every row's outcome is in the run's report (Download Full Report, on the page) and in the audit log.";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheRunsAdministratorMail_NamesEachFailedRow_WithItsReason_AndFlagsARowWhoseOutcomeIsUnknownAsUnconfirmed(bool mailbox)
    {
        _h.OnPremTransportFailures[Write(mailbox, grant: true)] = "The stand-in session was lost.";

        var bulk = await Run(mailbox, grant: true, Held, CloudBox, NowhereBox, OnPremBox);

        Assert.Equal(["SUCCESS", "FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal([false, false, true], bulk.Entries.Select(entry => entry.Unconfirmed));
        Assert.True(bulk.AnyUnconfirmed);
        var right = mailbox ? "FullAccess" : "Reviewer";
        Assert.Equal(string.Join("\n",
            "2 of 3 row(s) failed; 1 of them UNCONFIRMED: the change was sent and may have been made, so check the permissions before running those rows again.",
            $"UNCONFIRMED - data row 3: {OnPremBox} / {Trustee} ({right}): {bulk.Entries[2].Message}",
            $"FAILED - data row 2: {NowhereBox} / {Trustee} ({right}): {ExchangeServiceBase.LocationUnknown(NowhereBox)}",
            ReportPointer), bulk.AdminMailDetail());
        Assert.Contains("could not be confirmed", bulk.Entries[2].Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunWithNoFailedRow_HasNoDetail_AndARunOfRefusalsAloneIsNotUnconfirmed(bool mailbox)
    {
        var clean = await Run(mailbox, grant: true, Held, CloudBox, OnPremBox);
        Assert.Null(clean.AdminMailDetail());
        Assert.False(clean.AnyUnconfirmed);

        var refused = await Run(mailbox, grant: true, NotHeld, OnPremBox);
        Assert.False(refused.AnyUnconfirmed);
        Assert.Equal($"1 of 1 row(s) failed.\nFAILED - data row 1: {OnPremBox} / {Trustee} ({(mailbox ? "FullAccess" : "Reviewer")}): {SelfGrantRefusalRecord.ReauthorizationDenied}\n{ReportPointer}",
            refused.AdminMailDetail());
    }

    // ---- the pages' own CSV handler, run through its compiled code --------------------------------------------------------

    /// <summary>
    /// The page's <c>ProcessBulk</c> over <paramref name="csv"/>, run through its compiled code (<see cref="PermissionPagesCsvRunner"/>)
    /// with this file's services over the stand-in cmdlets and an authorization service that answers each policy as
    /// <paramref name="holds"/> says.
    /// </summary>
    private async Task<(BulkOperationResult? Bulk, PermissionResult? Banner, IReadOnlyList<string> PoliciesAsked)> ProcessBulkOnThePage(bool mailbox, bool grant,
        Func<string, int, bool> holds, string csv)
    {
        var run = await PermissionPagesCsvRunner.ProcessBulkAsync(_h, mailbox ? new MailboxService(_h, _rig) : new CalendarService(_h, _rig), _validator, _email,
            grant, holds, csv, Ip, Ticket);
        return (run.Bulk, run.Banner, run.PoliciesAsked);
    }

    // A successful run of several rows on a page another account opened, with no circuit address and an address cached
    // for each account: every row's record, the run's summary and its mail name the account that clicked and carry that
    // account's address, never the page-opener's.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePage_ASuccessfulRunClickedUnderAnotherAccount_CarriesTheClickersAddressOnEveryRecord(bool mailbox)
    {
        var info = new ClientInfoService { IpAddress = "Unknown" };
        info.StoreForUser(ClickActorCases.Opener, ClickActorCases.OpenerAddress, "agent");
        info.StoreForUser(ExchangeWriteHarness.OperatorLogonName, ClickActorCases.ClickerAddress, "agent");

        var run = await PermissionPagesCsvRunner.ProcessBulkAsync(_h, mailbox ? new MailboxService(_h, _rig) : new CalendarService(_h, _rig), _validator, _email,
            grant: true, (_, _) => true, Csv(mailbox, CloudBox, OnPremBox), Ip, Ticket, (ClickActorCases.Opener, ClickActorCases.OpenerAddress, info));

        Assert.Null(run.Banner);
        Assert.NotNull(run.Bulk);
        Assert.Equal(0, run.Bulk.FailedCount);
        Assert.Equal(2, run.Bulk.SuccessCount);
        Assert.True(_h.AuditRows().Count >= 3, "a row for each member and one for the run");
        Assert.Single(_email.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendAdminNotificationAsync");
        ClickActorCases.AssertEveryRecordNames(_h.AuditRows(), _email, ExchangeWriteHarness.OperatorLogonName, ClickActorCases.ClickerAddress);
    }

    private static string Csv(bool mailbox, params string[] targets) =>
        (mailbox ? "Target,User,FullAccess,SendAs,AutoMapping\n" : "Target,User,AccessRight\n")
        + string.Concat(targets.Select(target => mailbox ? $"{target},{Trustee},True,False,False\n" : $"{target},{Trustee},Reviewer\n"));

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task ThePage_SendsOneAdministratorMailForTheRun_NamingTheFailedRows_AndMarkedUnconfirmedWhenARowsOutcomeIsUnknown(bool mailbox, bool grant)
    {
        _h.OnPremTransportFailures[Write(mailbox, grant)] = "The stand-in session was lost.";

        var (bulk, banner, _) = await ProcessBulkOnThePage(mailbox, grant, (_, _) => true, Csv(mailbox, CloudBox, NowhereBox, OnPremBox));

        Assert.Null(banner);
        Assert.NotNull(bulk);
        Assert.Equal(2, bulk.FailedCount);
        var action = mailbox ? (grant ? "BulkAdd" : "BulkRemove") : (grant ? "BulkSetCalendar" : "BulkRemoveCalendar");
        var mail = Assert.Single(_email.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendAdminNotificationAsync").GetArguments();
        Assert.Equal([ExchangeWriteHarness.OperatorLogonName, Ip, action + PermissionChangeNotifier.UnconfirmedSuffix, false, Ticket], mail.Take(5));
        Assert.Equal(PermissionChangeNotifier.AdminMailRows("Bulk Operation", "rows.csv", "3 rows"), (IReadOnlyDictionary<string, string>)mail[5]!);
        Assert.Equal([bulk.AdminMailDetail(), false], mail.Skip(6));
        var detail = (string)mail[6]!;
        Assert.StartsWith("2 of 3 row(s) failed; 1 of them UNCONFIRMED: ", detail, StringComparison.Ordinal);
        Assert.Contains($"\nUNCONFIRMED - data row 3: {OnPremBox} / {Trustee} (", detail, StringComparison.Ordinal);
        Assert.Contains($"\nFAILED - data row 2: {NowhereBox} / {Trustee} (", detail, StringComparison.Ordinal);
        Assert.EndsWith("\n" + ReportPointer, detail, StringComparison.Ordinal);
    }

    // A run whose only rows not done are rows whose outcome is unknown is mailed NOT CONFIRMED under the run's own action;
    // the failed run beside an unknown row above stays FAILED, its action marked.
    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task ThePage_MailsARunWhoseOnlyRowsNotDoneAreUnknown_AsNotConfirmed_UnderItsOwnAction(bool mailbox, bool grant)
    {
        _h.OnPremTransportFailures[Write(mailbox, grant)] = "The stand-in session was lost.";

        var (bulk, banner, _) = await ProcessBulkOnThePage(mailbox, grant, (_, _) => true, Csv(mailbox, CloudBox, OnPremBox));

        Assert.Null(banner);
        Assert.NotNull(bulk);
        Assert.Equal(1, bulk.FailedCount);
        var action = mailbox ? (grant ? "BulkAdd" : "BulkRemove") : (grant ? "BulkSetCalendar" : "BulkRemoveCalendar");
        var mail = Assert.Single(_email.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendAdminNotificationAsync").GetArguments();
        Assert.Equal([ExchangeWriteHarness.OperatorLogonName, Ip, action, false, Ticket], mail.Take(5));
        Assert.Equal([bulk.AdminMailDetail(), true], mail.Skip(6));
        Assert.Contains($"\nUNCONFIRMED - data row 2: {OnPremBox} / {Trustee} (", (string)mail[6]!, StringComparison.Ordinal);
        var (subject, _) = EmailService.ModuleNotificationMail(ExchangeWriteHarness.OperatorLogonName, Ip, (string)mail[2]!, (bool)mail[3]!, Ticket,
            (IReadOnlyDictionary<string, string>)mail[5]!, (string?)mail[6], (bool)mail[7]!);
        Assert.Equal($"[Admin] {action} - NOT CONFIRMED - Ticket #{Ticket}", subject);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePage_SendsTheRunsMailUnmarked_ForFailuresThatAreKnown_AndWithNoDetailForACleanRun(bool mailbox)
    {
        var (failed, _, _) = await ProcessBulkOnThePage(mailbox, grant: true, (_, _) => true, Csv(mailbox, CloudBox, NowhereBox));
        var action = mailbox ? "BulkAdd" : "BulkSetCalendar";
        await _email.Received(1).SendAdminNotificationAsync(ExchangeWriteHarness.OperatorLogonName, Ip, action, false, Ticket,
            PermissionAdminMail.Rows("Bulk Operation", "rows.csv", "2 rows"), failed!.AdminMailDetail(), false);
        Assert.StartsWith("1 of 2 row(s) failed.\nFAILED - data row 2: ", failed.AdminMailDetail(), StringComparison.Ordinal);

        _email.ClearReceivedCalls();
        await ProcessBulkOnThePage(mailbox, grant: true, (_, _) => true, Csv(mailbox, OtherCloudBox));
        await _email.Received(1).SendAdminNotificationAsync(ExchangeWriteHarness.OperatorLogonName, Ip, action, true, Ticket,
            PermissionAdminMail.Rows("Bulk Operation", "rows.csv", "1 rows"), null, false);
    }

    // ---- the page hands the run its module's own permission, asked before each row on either side ------------------------

    private static string ModulePolicy(bool mailbox) => mailbox ? "MailboxPermissions" : "CalendarPermissions";

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task ThePage_AsksItsModulesPermission_BeforeEachRow_OnEitherSide_AndOneWithdrawnMidRunRefusesTheRest(bool mailbox, bool grant)
    {
        // Held for the run's own two checks and the first row's two asks, then withdrawn.
        var (bulk, banner, asked) = await ProcessBulkOnThePage(mailbox, grant, (policy, before) => policy == ModulePolicy(mailbox) && before < 4,
            Csv(mailbox, OnPremBox, CloudBox, OtherOnPremBox));

        Assert.Null(banner);
        Assert.Equal(["SUCCESS", "FAILED", "FAILED"], bulk!.Entries.Select(entry => entry.Status));
        Assert.All(bulk.Entries.Skip(1), entry => Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, entry.Message));
        Assert.Single(OnPremWrites());
        Assert.Contains(OnPremGuid.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo(Write(mailbox, grant))), "Identity")!.ToString(),
            StringComparison.Ordinal); // the first row's write alone

        // The run's own two checks - at the click and before the file is handed over - then the module's policy for the first
        // row - as it is routed and before its command - and for the row it refused - asked by the page of its own
        // authorization service - and nothing after the refusal.
        Assert.Equal([ModulePolicy(mailbox), ModulePolicy(mailbox), ModulePolicy(mailbox), ModulePolicy(mailbox), ModulePolicy(mailbox)], asked);
    }

    [Theory]
    [MemberData(nameof(EveryModuleAndDirection))]
    public async Task ThePage_WritesARowOnEitherSide_UnderItsModulesPermissionAlone(bool mailbox, bool grant)
    {
        var (bulk, _, asked) = await ProcessBulkOnThePage(mailbox, grant, (policy, _) => policy == ModulePolicy(mailbox), Csv(mailbox, CloudBox, OnPremBox));

        Assert.Equal(["SUCCESS", "SUCCESS"], bulk!.Entries.Select(entry => entry.Status));
        Assert.Single(OnPremWrites());
        Assert.Single(Rows(Action(mailbox, grant, onPrem: true)));
        Assert.Equal(2, _h.CallsTo(Write(mailbox, grant)).Count); // one per side
        Assert.Equal(Enumerable.Repeat(ModulePolicy(mailbox), 6), asked); // the run's two checks, and each row as routed and before its command
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePage_RefusesTheWholeRun_BeforeTheFileIsRead_WhenTheOperatorMayNoLongerUseTheModule(bool mailbox)
    {
        var (bulk, banner, asked) = await ProcessBulkOnThePage(mailbox, grant: true, (_, _) => false, Csv(mailbox, CloudBox, OnPremBox));

        Assert.Null(bulk);
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, banner!.Message);
        Assert.Equal([ModulePolicy(mailbox)], asked);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _rig.Connects);
    }

    // ---- the bulk pane's note and README say what a run does, and where it differs from a single change ------------------

    [Theory]
    [InlineData("MailboxPermissions.razor")]
    [InlineData("CalendarPermissions.razor")]
    public void TheBulkPanesNote_SaysWhatARunDoes_WhereItDiffersFromASingleChange_AndKeepsToTheNoteLimits(string file)
    {
        var page = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", file));
        const string open = "<p class=\"text-muted small\">";
        var start = page.IndexOf(open, StringComparison.Ordinal) + open.Length;
        var note = page[start..page.IndexOf("</p>", start, StringComparison.Ordinal)];

        Assert.Equal("Each row is checked and written as a single change is, on the side its mailbox lives on. "
            + "Your permission is asked before each row and, once refused, refuses the rest; an on-premises row runs with no confirmation prompt, and a failed row does not stop the others. "
            + "A run cannot be cancelled once started; README has the rest.", note);
        Assert.True(note.Length < 350, "a pane note is under 350 characters");
        Assert.Equal(3, note.Count(c => c == '.'));
        // A run is not "the same single change": it asks no confirmation for an on-premises row and takes no cancel.
        Assert.DoesNotContain("handled as the same single change would be", page, StringComparison.Ordinal);
    }

    [Fact]
    public void README_SaysWhereACsvRunDiffersFromASingleChange_AndWhatItsAdministratorEmailCarries()
    {
        var readme = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("README.md"));
        var section = readme[readme.IndexOf("#### CSV rows for on-premises mailboxes", StringComparison.Ordinal)..];
        section = section[..section.IndexOf("### Send As on a synced mailbox", StringComparison.Ordinal)];

        foreach (var said in new[]
        {
            "- **No confirmation prompt** for a row whose mailbox is on-premises: uploading the file is the confirmation.",
            "- **No cancel**: once started, a run goes through every row.",
            "- **Permission, per row**: the module's permission is asked before each row is sent to Exchange, cloud and",
            "- **One email per person, after the run**",
            "- **One administrator email for the whole run**",
            "`BulkSetCalendar_InvalidAccessRight`",
            "marked UNCONFIRMED",
            $"at most {BulkOperationResult.AdminMailRowLimit} failed rows are listed and a reason is cut at {BulkOperationResult.AdminMailReasonLimit} characters",
            "\"The audit row could not be written.\"",
            "`MailboxIdentity`",
        })
        {
            Assert.Contains(said, section, StringComparison.Ordinal);
        }
        Assert.All(Enum.GetNames<CalendarAccessRight>(), level => Assert.Contains($"`{level}`", section, StringComparison.Ordinal));
        Assert.DoesNotContain("handles each row as the same single change would be", section, StringComparison.Ordinal);
    }

    // ---- the pages hand the run what an on-premises row needs, and say the single change's words -----------------------

    [Theory]
    [InlineData("MailboxPermissions.razor")]
    [InlineData("CalendarPermissions.razor")]
    public void ThePage_HandsTheRunItsModulesPermission_AsksNoOtherForAnOnPremisesMailbox_AndRefusesASingleChangeInTheWordsARowIsRefusedIn(string file)
    {
        var page = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", file));

        var bulk = page[page.IndexOf("private async Task ProcessBulk()", StringComparison.Ordinal)..];
        bulk = bulk[..bulk.IndexOf("private async Task ExecuteOnPrem()", StringComparison.Ordinal)];
        Assert.Contains(", recheck.Operator!, permission, firstAsk.AccountRead);",
            bulk, StringComparison.Ordinal);

        // One permission covers a mailbox on either side: no policy of its own is asked for an on-premises one.
        Assert.DoesNotContain("PermissionsOnPrem\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("escalate", page, StringComparison.OrdinalIgnoreCase);

        // The single change's refusal of a mailbox neither side holds is the sentence a CSV row is refused with.
        Assert.Contains("$\"" + ExchangeServiceBase.LocationUnknown("{target}") + "\"", page, StringComparison.Ordinal);
    }
}
