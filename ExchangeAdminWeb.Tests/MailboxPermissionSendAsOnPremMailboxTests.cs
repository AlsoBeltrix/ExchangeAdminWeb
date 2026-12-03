using System.Collections;
using System.Management.Automation;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Send As on a directory-synced mailbox that lives on-premises is written and read back on-premises and then on the
/// recipient that stands for it in Exchange Online, or it failed; and the on-premises Full Access grant passes the
/// operator's auto-mapping choice.
/// </summary>
/// <remarks>
/// The mirror of <see cref="MailboxPermissionSendAsBothSidesTests"/>, over the same pieces. Every test runs the service
/// for real against the harness's stand-in cmdlets (<see cref="ExchangeWriteHarness"/>): the Exchange Online connection
/// is the pool's connect seam, and the on-premises session, its credential and its connect are this file's overrides.
/// Nothing reaches Exchange, a directory, a vault or a mail relay.
/// </remarks>
public sealed class MailboxPermissionSendAsOnPremMailboxTests : IDisposable
{
    private const string Typed = "shared";
    private const string Primary = "shared@contoso.test";
    private const string Trustee = "jdoe@contoso.test";
    private const string TypedTrustee = "jdoe";
    private const string Denied = "Authorization denied. Nothing was written.";
    private const string MailboxAccount = "5a5a5a5a-aaaa-4bbb-8ccc-dddddddddddd";
    private const string GranteeAccount = "6b6b6b6b-eeee-4fff-8aaa-bbbbbbbbbbbb";

    /// <summary>The on-premises mailbox's own GUID: what the target check carries, and what on-premises Exchange knows it by.</summary>
    private static readonly Guid Mailbox = Guid.Parse("0c0c0c0c-1111-4222-8333-444444444444");

    /// <summary>Exchange Online's GUID for the mail user that stands for the mailbox there: what its Send As is written on.</summary>
    private static readonly Guid CloudObject = Guid.Parse("9e9e9e9e-1111-4222-8333-444444444444");
    private static readonly Guid TrusteeGuid = Guid.Parse("7c7c7c7c-1111-4222-8333-444444444444");
    private static readonly Guid AnotherMailbox = Guid.Parse("8d8d8d8d-1111-4222-8333-444444444444");

    private readonly ExchangeWriteHarness _h = new();
    private readonly string _mailboxOnPrem;

    public MailboxPermissionSendAsOnPremMailboxTests()
    {
        // Exchange Online holds no mailbox under the mailbox's GUID - only the mail user, under its own.
        _h.Mailboxes[CloudObject.ToString("D")] = MailUser(Mailbox);
        _mailboxOnPrem = _h.AddOnPremAccount(MailboxAccount);
        _h.AddRecipient(Trustee, TrusteeGuid, aliases: TypedTrustee);
    }

    public void Dispose() => _h.Dispose();

    private static Hashtable MailUser(Guid exchangeGuid) => new()
    {
        ["PrimarySmtpAddress"] = Primary,
        ["Guid"] = CloudObject,
        ["ExchangeGuid"] = exchangeGuid,
        ["RecipientTypeDetails"] = "MailUser",
        ["Identity"] = "OBJ:" + Primary,
    };

    /// <summary>The service with its on-premises credential and connect replaced, each counted.</summary>
    private sealed class Service : MailboxPermissionService
    {
        private readonly ExchangeWriteHarness _h;
        public int CredentialRequests;
        public int Connects;
        public List<TimeSpan> Pauses { get; } = [];

        public Service(ExchangeWriteHarness h, ExoConnectionPool? pool = null)
            : base(pool ?? h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["OnPremExchange:ServerUri"] = "http://onprem.invalid/PowerShell" }).Build(), null!, h.Trace)
        {
            _h = h;
            ReadBackPause = Pauses.Add; // no test sleeps: the wait between two read-backs is recorded instead
        }

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken)
        {
            CredentialRequests++;
            return Task.FromResult<(string username, string password, string domain)?>(("svc", "secret", "CONTOSO"));
        }

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            Connects++;
            _h.DefineOnPremSession(ps);
        }
    }

    private static ValidatedMailbox Synced() => ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced: true);

    private static ValidatedMailbox NotSynced() => ExchangeWriteHarness.Validated(Mailbox, synced: false);

    private static OnPremGrantee BoundGrantee => OnPremGrantee.Bound(GranteeAccount) with { ExchangeRecipient = TrusteeGuid };

    private static OnPremGrantee CloudOnlyGrantee => OnPremGrantee.NoOnPremAccount with { ExchangeRecipient = TrusteeGuid };

    private static OnPremGrantee BoundMailbox => OnPremGrantee.Bound(MailboxAccount) with { ExchangeRecipient = CloudObject };

    private static SendAsOnPrem Bound(OnPremGrantee? grantee = null, OnPremGrantee? mailbox = null) =>
        new(grantee ?? BoundGrantee, mailbox ?? BoundMailbox);

    /// <summary>What the change is allowed on, answered by <paramref name="holds"/> at each ask (the n-th ask is given n).</summary>
    private static WriteAuthority Asking(Func<int, bool> holds, string denied = WriteAuthorityStandIn.Denied)
    {
        var asked = 0;
        return WriteAuthorityStandIn.Permission(_ => holds(Interlocked.Increment(ref asked)), denied).ForTarget(TargetProtection.NotProtected);
    }

    private static Task<PermissionResult> Change(Service service, bool grant, ValidatedMailbox? mailbox, SendAsOnPrem? sides, bool fullAccess = false,
        string user = Trustee, bool autoMapping = true, OnPremGrantee? onPremGrantee = null, WriteAuthority? authority = null) => grant
        ? service.AddMailboxPermissionsOnPremAsync(Typed, mailbox, user, fullAccess, sendAs: true, TestContext.Current.CancellationToken, sides, autoMapping, onPremGrantee, authority ?? WriteAuthorityStandIn.Allowing())
        : service.RemoveMailboxPermissionsOnPremAsync(Typed, mailbox, user, fullAccess, sendAs: true, TestContext.Current.CancellationToken, sides, onPremGrantee, authority ?? WriteAuthorityStandIn.Allowing());

    private static SendAsSide Side(PermissionResult result, string side) => Assert.Single(result.SendAsSides!, s => s.Side == side);

    private static string ExoEntry => $"EXO|{CloudObject:D}|{TrusteeGuid:D}";
    private string OnPremEntry => $"AD|{_mailboxOnPrem}|{GranteeAccount}";

    private void BothInPlace()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsEntries[OnPremEntry] = true;
    }

    private static string Write(bool grant, bool cloud) => cloud
        ? (grant ? "Add-RecipientPermission" : "Remove-RecipientPermission")
        : (grant ? "Add-ADPermission" : "Remove-ADPermission");

    /// <summary>Every command sent to Exchange Online: all but those the on-premises session ran.</summary>
    private static readonly string[] ExchangeOnlineCommands =
        ["Get-Recipient", "Add-RecipientPermission", "Remove-RecipientPermission", "Get-RecipientPermission"];

    private List<string> SentToExchangeOnline() => _h.Commands.Where(ExchangeOnlineCommands.Contains).ToList();

    // ---- both sides ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASendAsOnASyncedOnPremisesMailbox_IsWrittenAndReadBackOnPremises_ThenInExchangeOnline_BoundToTheValidatedObjects(bool grant)
    {
        if (!grant)
            BothInPlace();
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound(), user: TypedTrustee);

        Assert.True(result.Success, result.Message);
        Assert.Equal(["SendAs"], result.AppliedRights);

        // On-premises: the account by its objectGUID, the grantee by theirs, written and read back.
        var remote = _h.CallsTo("Invoke-Command");
        Assert.Equal(grant
            ? [MailboxPermissionService.OnPremSendAsReadScript, MailboxPermissionService.OnPremSendAsGrantScript, MailboxPermissionService.OnPremSendAsReadScript]
            : new[] { MailboxPermissionService.OnPremSendAsReadScript, MailboxPermissionService.OnPremSendAsRevokeScript, MailboxPermissionService.OnPremSendAsReadScript },
            remote.Select(call => call["Script"]));
        Assert.All(remote, call =>
        {
            Assert.Equal(MailboxAccount, ExchangeWriteHarness.Argument(call, 0));
            Assert.Equal(GranteeAccount, ExchangeWriteHarness.Argument(call, 1));
        });
        var onPremWrite = Assert.Single(_h.CallsTo(Write(grant, cloud: false)));
        Assert.Equal(_mailboxOnPrem, ExchangeWriteHarness.Bound(onPremWrite, "Identity")?.ToString());
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Bound(onPremWrite, "User")?.ToString());

        // Exchange Online: the recipient that stands for the mailbox, by its own GUID, on the write and the read-back -
        // never the mailbox's GUID, never through Get-Mailbox, never anything typed.
        var cloudObject = CloudObject.ToString("D");
        var grantee = TrusteeGuid.ToString("D");
        var cloudWrite = Assert.Single(_h.CallsTo(Write(grant, cloud: true)));
        Assert.Equal(cloudObject, ExchangeWriteHarness.Bound(cloudWrite, "Identity")?.ToString());
        Assert.Equal(grantee, ExchangeWriteHarness.Bound(cloudWrite, "Trustee")?.ToString());
        var readBack = Assert.Single(_h.CallsTo("Get-RecipientPermission"));
        Assert.Equal(cloudObject, ExchangeWriteHarness.Bound(readBack, "Identity")?.ToString());
        Assert.Equal(grantee, ExchangeWriteHarness.Bound(readBack, "Trustee")?.ToString());
        Assert.Empty(_h.CallsTo("Get-Mailbox"));
        Assert.DoesNotContain(_h.Calls.Cast<Hashtable>(), call => new[] { "Identity", "Trustee", "User" }
            .Select(parameter => ExchangeWriteHarness.Bound(call, parameter)?.ToString())
            .Any(value => value is Typed or TypedTrustee or Trustee or Primary));

        // The order: both recipients read in Exchange Online before anything is sent on-premises; on-premises written
        // before Exchange Online; both recipients read again immediately before the Exchange Online write.
        var commands = _h.Commands.ToList();
        var firstRemote = commands.IndexOf("Invoke-Command");
        Assert.Equal(["Get-Recipient", "Get-Recipient"], commands.Take(firstRemote));
        Assert.True(commands.IndexOf(Write(grant, cloud: false)) < commands.IndexOf(Write(grant, cloud: true)));
        Assert.Equal(["Get-Recipient", "Get-Recipient", "Get-Recipient", "Get-Recipient", Write(grant, cloud: true), "Get-RecipientPermission"], SentToExchangeOnline());

        Assert.Equal(grant, _h.SendAsEntries.ContainsKey(ExoEntry));
        Assert.Equal(grant, _h.SendAsEntries.ContainsKey(OnPremEntry));
        Assert.Equal([SendAsSide.OnPremises, SendAsSide.ExchangeOnline], result.SendAsSides!.Select(side => side.Side));
        Assert.All(result.SendAsSides!, side => Assert.Equal(SendAsSideState.Confirmed, side.State));
        Assert.Equal(grant
            ? $"{TypedTrustee} has been granted SendAs on {Typed} (on-premises). Send As - on-premises: granted and confirmed; Exchange Online: granted and confirmed. {SendAsSide.WhatAConfirmedGrantRead}"
            : $"SendAs removed for {TypedTrustee} on {Typed} (on-premises). Send As - on-premises: removed and confirmed; Exchange Online: removed and confirmed.",
            result.Message);
        Assert.Equal(1, service.CredentialRequests);
        Assert.Equal(1, service.Connects);
    }

    // ---- a mailbox that is not synced has one side, as before ------------------------------------------------------------

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AnOnPremisesMailboxThatIsNotSynced_IsWrittenOnPremisesAlone_ForTheAccountBoundForTheGrantee_AndExchangeOnlineIsNeverCalled(bool grant, bool handedBothSides)
    {
        _h.AddMailbox(Primary, Mailbox); // what the on-premises Get-Mailbox answers for the mailbox's GUID
        var service = new Service(_h);

        var result = await Change(service, grant, NotSynced(), handedBothSides ? Bound() : null, user: TypedTrustee, onPremGrantee: OnPremGrantee.Bound(GranteeAccount), authority: WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        Assert.Null(result.SendAsSides);
        Assert.Empty(SentToExchangeOnline());
        Assert.Equal(0, _h.Connects);
        var remote = Assert.Single(_h.CallsTo("Invoke-Command"));
        Assert.Equal(Mailbox.ToString("D"), ExchangeWriteHarness.Argument(remote, 0));

        // The account bound for the grantee: the name typed is not handed to on-premises Exchange to resolve.
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Argument(remote, 1));
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo(Write(grant, cloud: false))), "User")?.ToString());
        Assert.Equal(Mailbox.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Mailbox")), "Identity")?.ToString());
        Assert.Empty(_h.CallsTo("Get-User"));
        Assert.Empty(_h.CallsTo("Get-ADPermission"));
        Assert.Equal(grant ? $"{TypedTrustee} has been granted SendAs on {Typed} (on-premises)." : $"SendAs removed for {TypedTrustee} on {Typed} (on-premises).", result.Message);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SendAsOnAnOnPremisesMailboxThatIsNotSynced_WhoseGranteeBindsToNoOneAccount_IsRefused_BeforeAnythingIsSent(bool grant, bool fullAccess)
    {
        var service = new Service(_h);
        var rights = fullAccess ? "Full Access and Send As" : "Send As";
        var hint = grant ? "" : " " + ExchangeServiceBase.RemovalBySidHint;

        var nothingHanded = await Change(service, grant, NotSynced(), sides: null, fullAccess);
        var noSuchAccount = await Change(service, grant, NotSynced(), sides: null, fullAccess,
            onPremGrantee: OnPremGrantee.Unbound($"no account or group of this forest is named '{Trustee}'"));

        Assert.Equal($"Refused: '{Typed}' lives on-premises, where {rights} can be written only for a grantee's on-premises account, and "
            + $"none was bound for this change. Nothing was written.{hint}", nothingHanded.Message);
        Assert.Equal($"Refused: '{Typed}' lives on-premises, where {rights} can be written only for a grantee's on-premises account, and "
            + $"no account or group of this forest is named '{Trustee}'. Nothing was written.{hint}", noSuchAccount.Message);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.Connects);
    }

    // ---- a removal typed as a SID names that entry exactly ----------------------------------------------------------------

    private const string EntrySid = "S-1-5-21-1111111111-2222222222-3333333333-4321";

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, null)]
    public async Task ARemovalTypedAsASid_NamesThatEntryExactly_OnPremisesAlone_WithNothingBoundAndNothingAskedOfExchangeOnline(bool fullAccess, bool sendAs, bool? synced)
    {
        // The entry of a holder no directory finds - a deleted account, an account of another forest - is on the mailbox
        // under its SID, and the SID is all a removal needs to name it: no binding is handed, on either side.
        _h.AddMailbox(Primary, Mailbox); // what the on-premises Get-Mailbox answers for the mailbox's GUID
        var service = new Service(_h);

        var result = await service.RemoveMailboxPermissionsOnPremAsync(Typed, ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced), $" {EntrySid.ToLowerInvariant()} ",
            fullAccess, sendAs, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        Assert.Null(result.SendAsSides);
        Assert.Empty(SentToExchangeOnline());
        Assert.Equal(0, _h.Connects);
        var writes = _h.CallsTo("Remove-MailboxPermission").Concat(_h.CallsTo("Remove-ADPermission")).ToList();
        Assert.Equal((fullAccess ? 1 : 0) + (sendAs ? 1 : 0), writes.Count);
        Assert.All(writes, write => Assert.Equal(EntrySid, ExchangeWriteHarness.Bound(write, "User")?.ToString()));
        Assert.Empty(_h.CallsTo("Get-User"));
    }

    [Theory]
    [InlineData("S-1-5-21-notasid")]
    [InlineData("S-1-5-21")]
    [InlineData("BA")]
    public async Task OnlyAnAccountsSid_IsReadAsOne_AndAGrantTypedAsASidIsBoundLikeAnyOtherName(string typed)
    {
        // A string that only looks like a SID is no entry's SID: such a removal is held to the binding, as a grant typed
        // as a SID always is. (The system's own principals' SIDs are well-known principals, below.)
        var service = new Service(_h);

        var removal = await service.RemoveMailboxPermissionsOnPremAsync(Typed, Synced(), typed, fullAccess: true, sendAs: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());
        var grant = await service.AddMailboxPermissionsOnPremAsync(Typed, Synced(), EntrySid, fullAccess: true, sendAs: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.Null(ExchangeServiceBase.TypedSid(typed));
        Assert.Equal(EntrySid, ExchangeServiceBase.TypedSid(EntrySid.ToLowerInvariant()));
        Assert.False(removal.Success);
        Assert.False(grant.Success);
        Assert.StartsWith(FullAccessOnlyForAnAccount + "none was bound for this change.", removal.Message, StringComparison.Ordinal);
        Assert.Equal(FullAccessOnlyForAnAccount + "none was bound for this change. Nothing was written.", grant.Message);
        Assert.Empty(_h.Calls);
        Assert.Equal(ExchangeServiceBase.IdentityBindingRefusalStep, removal.RefusedBeforeWrite); // refused before anything was sent
        Assert.Equal(ExchangeServiceBase.IdentityBindingRefusalStep, grant.RefusedBeforeWrite);
    }

    // ---- a well-known principal is named by its own name, and nothing is bound for it ---------------------------------------

    [Theory]
    [InlineData("S-1-5-10", @"NT AUTHORITY\SELF", true, false, true)]
    [InlineData("S-1-1-0", "Everyone", true, true, true)]
    [InlineData(@"nt authority\authenticated users", @"NT AUTHORITY\Authenticated Users", false, true, true)]
    [InlineData("S-1-5-32-544", @"BUILTIN\Administrators", true, true, false)]
    public async Task ARemovalOfAWellKnownPrincipal_NamesItByTheSidTypedOrByItsFullName_OnPremisesAlone_WithNothingBoundAndNothingAskedOfExchangeOnline(
        string typed, string fullName, bool fullAccess, bool sendAs, bool synced)
    {
        var named = typed.StartsWith("S-1-", StringComparison.Ordinal) ? typed : fullName; // a SID is sent as it is, never turned into an English name
        _h.AddMailbox(Primary, Mailbox);
        _h.SendAsEntries[$"AD|OBJ:{Primary}|{named}"] = true; // an entry of its own to remove, so the removal is sent
        var service = new Service(_h);

        var result = await service.RemoveMailboxPermissionsOnPremAsync(Typed, ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced), typed,
            fullAccess, sendAs, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        if (sendAs)
            Assert.Equal(SendAsSideState.Confirmed, Assert.Single(result.SendAsSides!, side => side.Side == SendAsSide.OnPremises).State); // read back
        else
            Assert.Null(result.SendAsSides);
        Assert.Null(result.WrittenGrantee); // no directory object is recorded for it
        Assert.Empty(SentToExchangeOnline());
        var writes = _h.CallsTo("Remove-MailboxPermission").Concat(_h.CallsTo("Remove-ADPermission")).ToList();
        Assert.Equal((fullAccess ? 1 : 0) + (sendAs ? 1 : 0), writes.Count);
        Assert.All(writes, write => Assert.Equal(named, ExchangeWriteHarness.Bound(write, "User")?.ToString()));
        Assert.Empty(_h.CallsTo("Get-User"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASendAsRemovalOfAWellKnownPrincipal_IsReadBack_AndAnInheritedAllowItLeavesIsSaid_NeverAPlainRemoval(bool synced)
    {
        const string named = "S-1-5-11"; // typed by its SID, so sent by it
        var entry = $"AD|OBJ:{Primary}|{named}";
        _h.AddMailbox(Primary, Mailbox);
        _h.SendAsEntries[entry] = true;
        _h.SendAsInherited[entry] = true; // the mailbox also inherits an allow for the principal, which no removal takes
        var service = new Service(_h);

        var result = await service.RemoveMailboxPermissionsOnPremAsync(Typed, ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced), "S-1-5-11",
            fullAccess: false, sendAs: true, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message); // the entry of its own is gone, and that decides the removal
        Assert.False(_h.SendAsEntries.ContainsKey(entry));
        var side = Assert.Single(result.SendAsSides!);
        Assert.Equal((SendAsSide.OnPremises, SendAsSideState.Confirmed, SendAsInherited.StillGrants), (side.Side, side.State, side.Inherited));
        Assert.Contains("an inherited entry still grants Send As", result.Message, StringComparison.Ordinal);
        Assert.Contains("the entry on the mailbox was removed, but an inherited entry still allows sending as this mailbox",
            MailboxPermissionService.PeopleToTellOf(result, "SendAs", grant: false), StringComparison.Ordinal);
        Assert.Equal(2, _h.CallsTo("Get-ADPermission").Count); // read before the removal and back after it
        Assert.Empty(SentToExchangeOnline());
    }

    [Theory]
    [InlineData(true, false, true)] // Full Access lives on-premises alone, on a synced mailbox too
    [InlineData(false, true, false)] // Send As on a mailbox that is not synced is written on-premises alone
    public async Task AGrantToAWellKnownPrincipal_IsWrittenByItsOwnName_WhereTheChangeIsWrittenOnPremisesAlone(bool fullAccess, bool sendAs, bool synced)
    {
        _h.AddMailbox(Primary, Mailbox);
        var service = new Service(_h);

        var result = await service.AddMailboxPermissionsOnPremAsync(Typed, ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced), @"NT AUTHORITY\SELF",
            fullAccess, sendAs, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        Assert.Null(result.WrittenGrantee);
        Assert.Empty(SentToExchangeOnline());
        var write = Assert.Single(_h.CallsTo("Add-MailboxPermission").Concat(_h.CallsTo("Add-ADPermission")));
        Assert.Equal(@"NT AUTHORITY\SELF", ExchangeWriteHarness.Bound(write, "User")?.ToString());
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public async Task AGrantToAWellKnownPrincipalTypedByItsSid_IsWrittenByThatSid_NeverByAnEnglishName(bool fullAccess, bool sendAs, bool synced)
    {
        _h.AddMailbox(Primary, Mailbox);
        var service = new Service(_h);

        var result = await service.AddMailboxPermissionsOnPremAsync(Typed, ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced), " S-1-5-32-544 ",
            fullAccess, sendAs, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        Assert.Null(result.WrittenGrantee);
        var write = Assert.Single(_h.CallsTo("Add-MailboxPermission").Concat(_h.CallsTo("Add-ADPermission")));
        Assert.Equal("S-1-5-32-544", ExchangeWriteHarness.Bound(write, "User")?.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremisesRightExchangeAnswersAsChangingNothing_IsSaidAsNoChange_AndNobodyIsToldOfIt(bool grant)
    {
        const string user = @"NT AUTHORITY\SELF";
        _h.AddMailbox(Primary, Mailbox);
        _h.Warnings[grant ? "Add-MailboxPermission" : "Remove-MailboxPermission"] = grant
            ? $"The appropriate access control entry is already present on the object \"{Primary}\" for account \"{user}\"."
            : $"Can't remove the access control entry on the object \"{Primary}\" for account \"{user}\" because the ACE isn't present.";
        var service = new Service(_h);
        var mailbox = ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, false);

        var result = grant
            ? await service.AddMailboxPermissionsOnPremAsync(Typed, mailbox, user, fullAccess: true, sendAs: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing())
            : await service.RemoveMailboxPermissionsOnPremAsync(Typed, mailbox, user, fullAccess: true, sendAs: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        Assert.Equal(["FullAccess"], result.UnchangedRights);
        Assert.Equal("", MailboxPermissionService.PeopleToTellOf(result, "FullAccess", grant));
        Assert.Equal(grant
            ? $"No change: {user} already had FullAccess on {Typed} (Exchange reported nothing to grant)."
            : $"No change: {user} did not have FullAccess on {Typed} (Exchange reported nothing to remove).",
            MailboxPermissionService.SaidAsChanged(result, user, Typed, grant).Message);
        Assert.Equal($"No change was made: FullAccess was {(grant ? "already in place" : "already absent")}.",
            MailboxPermissionService.AdminMailChanges(result, grant));
    }

    // Full Access answered as changing nothing, Send As changed: the administrators' mail names each, in its Changes row.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeWithOneRightChangedAndOneAlreadyAsAsked_MailsTheAdministratorsWhichIsWhich(bool grant)
    {
        _h.AddMailbox(Primary, Mailbox);
        _h.Warnings[grant ? "Add-MailboxPermission" : "Remove-MailboxPermission"] = grant
            ? "The appropriate access control entry is already present on the object."
            : "Can't remove the access control entry on the object because the ACE isn't present.";

        var result = await Change(new Service(_h), grant, NotSynced(), null, fullAccess: true, user: TypedTrustee,
            onPremGrantee: OnPremGrantee.Bound(GranteeAccount));

        Assert.True(result.Success, result.Message);
        Assert.Equal(["FullAccess"], result.UnchangedRights);
        Assert.Equal(["SendAs"], result.ChangedRights);
        var said = $"Changed: SendAs. Not changed, {(grant ? "already in place" : "already absent")}: FullAccess.";
        Assert.Equal(said, MailboxPermissionService.AdminMailChanges(result, grant));
        Assert.Equal(said, PermissionChangeNotifier.AdminMailRows(Typed, TypedTrustee, "FullAccess+SendAs", MailboxPermissionService.AdminMailChanges(result, grant))["Changes"]);

        // A change that changed every right it named, or that failed, has no such row.
        Assert.Null(MailboxPermissionService.AdminMailChanges(PermissionResult.Ok(), grant));
        Assert.Null(MailboxPermissionService.AdminMailChanges(PermissionResult.Fail("refused"), grant));
        Assert.False(PermissionChangeNotifier.AdminMailRows(Typed, TypedTrustee, "FullAccess", null).ContainsKey("Changes"));
    }

    [Fact]
    public async Task ASendAsGrantToAWellKnownPrincipal_OnASyncedMailbox_IsRefused_WithNothingWritten()
    {
        var service = new Service(_h);

        var result = await service.AddMailboxPermissionsOnPremAsync(Typed, Synced(), "S-1-1-0", fullAccess: true, sendAs: true, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.False(result.Success);
        Assert.Equal($"Refused: 'Everyone' is a well-known principal, which Exchange Online holds no recipient for, and Send As on '{Typed}' is written in "
            + "Exchange Online as well as on-premises. Nothing was written.", result.Message);
        Assert.Empty(_h.Calls);
    }

    // ---- Full Access with no Send As beside it: on-premises alone, and for the account bound for the grantee -------------

    private static Task<PermissionResult> FullAccessAlone(Service service, bool grant, ValidatedMailbox mailbox, OnPremGrantee? grantee, string user = Trustee) => grant
        ? service.AddMailboxPermissionsOnPremAsync(Typed, mailbox, user, fullAccess: true, sendAs: false, TestContext.Current.CancellationToken, onPremGrantee: grantee, authority: WriteAuthorityStandIn.Allowing())
        : service.RemoveMailboxPermissionsOnPremAsync(Typed, mailbox, user, fullAccess: true, sendAs: false, TestContext.Current.CancellationToken, onPremGrantee: grantee, authority: WriteAuthorityStandIn.Allowing());

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task FullAccessAlone_OnAnOnPremisesMailbox_SyncedOrNot_NamesTheAccountBoundForTheGrantee_NeverTheNameTyped_AndExchangeOnlineIsNotCalled(bool grant, bool? synced)
    {
        // The command names the account bound for the grantee, so on-premises Exchange never resolves the name typed -
        // whether the mailbox is directory-synced, is not, or its sync state was not read.
        var service = new Service(_h);

        var result = await FullAccessAlone(service, grant, ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced), OnPremGrantee.Bound(GranteeAccount), user: TypedTrustee);

        Assert.True(result.Success, result.Message);
        Assert.Equal(["FullAccess"], result.AppliedRights);
        var write = Assert.Single(_h.CallsTo(grant ? "Add-MailboxPermission" : "Remove-MailboxPermission"));
        Assert.Equal(Mailbox.ToString("D"), ExchangeWriteHarness.Bound(write, "Identity")?.ToString());
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Bound(write, "User")?.ToString());
        Assert.DoesNotContain(_h.Calls.Cast<Hashtable>(), call => new[] { "Trustee", "User" }
            .Any(parameter => ExchangeWriteHarness.Bound(call, parameter)?.ToString() is TypedTrustee or Trustee));
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Argument(Assert.Single(_h.CallsTo("Invoke-Command")), 1));

        // It is still one side: nothing of it is asked of, or written in, Exchange Online.
        Assert.Null(result.SendAsSides);
        Assert.Empty(SentToExchangeOnline());
        Assert.Equal(0, _h.Connects);
        Assert.Equal(grant ? $"{TypedTrustee} has been granted FullAccess on {Typed} (on-premises)." : $"FullAccess removed for {TypedTrustee} on {Typed} (on-premises).", result.Message);
    }

    private const string FullAccessOnlyForAnAccount =
        $"Refused: '{Typed}' lives on-premises, where Full Access can be written only for a grantee's on-premises account, and ";

    public static TheoryData<string, string> FullAccessGranteesThatBindToNoOneAccount => new()
    {
        { "nothing handed", FullAccessOnlyForAnAccount + "none was bound for this change. Nothing was written." },
        { "no account", FullAccessOnlyForAnAccount + $"no account or group of this forest is named '{Trustee}'. Nothing was written." },
        { "several", FullAccessOnlyForAnAccount + $"'{Trustee}' names more than one object in the on-premises directory. Nothing was written." },
        { "not read", FullAccessOnlyForAnAccount + $"the on-premises account of '{Trustee}' could not be read. Nothing was written." },
        { "no on-premises account", FullAccessOnlyForAnAccount + $"'{Trustee}' has none (Exchange Online reports it as not directory-synced). Nothing was written." },
    };

    [Theory]
    [MemberData(nameof(FullAccessGranteesThatBindToNoOneAccount))]
    public async Task FullAccessAlone_OnAnOnPremisesMailbox_WhoseGranteeBindsToNoOneAccount_IsRefused_InTheCombinedRefusalsWords_BeforeAnythingIsSent(string what, string refusal)
    {
        var grantee = what switch
        {
            "nothing handed" => null,
            "no account" => OnPremGrantee.Unbound($"no account or group of this forest is named '{Trustee}'"),
            "several" => OnPremGrantee.Unbound($"'{Trustee}' names more than one object in the on-premises directory"),
            "not read" => OnPremGrantee.Unbound($"the on-premises account of '{Trustee}' could not be read."),
            _ => OnPremGrantee.NoOnPremAccount,
        };
        var service = new Service(_h);

        foreach (var grant in new[] { true, false })
        {
            foreach (var mailbox in new[] { Synced(), NotSynced(), ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced: null) })
            {
                var result = await FullAccessAlone(service, grant, mailbox, grantee);

                // A removal's refusal says how an entry whose holder is not found can still be named: by its SID.
                Assert.False(result.Success);
                Assert.Equal(grant ? refusal : refusal + " " + ExchangeServiceBase.RemovalBySidHint, result.Message);
                Assert.Empty(result.AppliedRights ?? []);
                Assert.Null(result.SendAsSides);
            }
        }

        // Before a credential is asked for or a session opened: the name typed reached neither side.
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.Connects);
        Assert.StartsWith(FullAccessOnlyForAnAccount, MailboxPermissionService.FullAccessNeedsAnOnPremAccount(Typed, Trustee), StringComparison.Ordinal);
    }


    // ---- everything knowable is checked before the first write ---------------------------------------------------------

    private void AssertNothingWasSent(Service service)
    {
        Assert.Empty(_h.Writes);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(0, service.Connects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACloudObjectExchangeOnlineNoLongerHolds_IsRefused_BeforeAnythingIsWrittenOnEitherSide(bool grant)
    {
        if (!grant)
            BothInPlace();
        _h.Mailboxes.Remove(CloudObject.ToString("D"));
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal($"Refused: Exchange Online no longer holds '{Typed}', the mailbox this change was checked for ({CloudObject:D}). Nothing was written.", result.Message);
        Assert.Null(result.SendAsSides);
        AssertNothingWasSent(service);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(CloudObject.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Recipient")), "Identity")?.ToString());
    }

    [Fact]
    public async Task ACloudObjectThatNowStandsForAnotherMailbox_IsRefused_BeforeAnythingIsWritten()
    {
        _h.Mailboxes[CloudObject.ToString("D")] = MailUser(AnotherMailbox);
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal($"Refused: Exchange Online now answers for '{Typed}', the mailbox this change was checked for ({CloudObject:D}), with a different recipient. Nothing was written.", result.Message);
        AssertNothingWasSent(service);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGranteeExchangeOnlineNoLongerHolds_IsRefused_BeforeAnythingIsWrittenOnEitherSide(bool grant)
    {
        if (!grant)
            BothInPlace();
        _h.Mailboxes.Remove(TrusteeGuid.ToString("D"));
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal($"Refused: Exchange Online no longer holds '{Trustee}', the grantee this change was checked for ({TrusteeGuid:D}). Nothing was written.", result.Message);
        AssertNothingWasSent(service);
    }

    [Fact]
    public async Task AnExchangeOnlineThatCannotBeAskedForTheRecipients_IsRefused_BeforeAnythingIsWritten()
    {
        _h.Failures["Get-Recipient"] = "The stand-in could not read the recipient.";
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal(MailboxPermissionService.SendAsExchangeOnlineNotReady(Typed, "The stand-in could not read the recipient"), result.Message);
        Assert.Equal($"Refused: '{Typed}' is directory-synced, so Send As has to be written in Exchange Online as well, and Exchange Online could not be asked "
            + "for the recipients the right is written for: The stand-in could not read the recipient. Nothing was written.", result.Message);
        AssertNothingWasSent(service);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineConnectionThatCannotBeHad_LeavesAsAWriteNeverSent_AndNothingIsWrittenOnPremises(bool grant)
    {
        using var pool = new ExoConnectionPool(_h.Config, _h.ModuleConfig, _h.Enablement, NullLogger<ExoConnectionPool>.Instance, _h.Trace,
            (_, _, _) => throw new InvalidOperationException("The stand-in certificate could not be read."));
        var service = new Service(_h, pool);

        var thrown = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(() => Change(service, grant, Synced(), Bound()));

        Assert.Equal(PermissionChangeFailure.TheConnection, PermissionChangeFailure.StageOf(PermissionChangeFailure.TheWrite, thrown));
        Assert.StartsWith("Nothing was written: ", PermissionChangeFailure.Banner(PermissionChangeFailure.TheConnection, thrown), StringComparison.Ordinal);
        AssertNothingWasSent(service);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Empty(_h.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMailboxWhoseSyncStateWasNotRead_IsRefused_BeforeAnythingIsWritten(bool grant)
    {
        var service = new Service(_h);

        var result = await Change(service, grant, ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced: null), Bound());

        Assert.False(result.Success);
        Assert.Equal($"Refused: whether '{Typed}' is directory-synced could not be read, and Send As has to be written in Exchange Online as well when it is. Nothing was written.",
            result.Message);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, service.CredentialRequests);
    }

    [Fact]
    public async Task ASendAsGrantToAWellKnownPrincipal_OnAMailboxWhoseSyncStateWasNotRead_IsRefused_BeforeAnythingIsWritten()
    {
        // The one-sided grant to a principal Exchange Online holds no recipient for is written only where the mailbox is
        // known not to be synced.
        var service = new Service(_h);

        var result = await Change(service, grant: true, ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced: null), sides: null, user: "S-1-1-0");

        Assert.False(result.Success);
        Assert.Equal($"Refused: whether '{Typed}' is directory-synced could not be read, and Send As has to be written in Exchange Online as well when it is. Nothing was written.",
            result.Message);
        Assert.Equal(ExchangeServiceBase.IdentityBindingRefusalStep, result.RefusedBeforeWrite);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, service.CredentialRequests);
    }

    public static TheoryData<string, string> RefusedBindings => new()
    {
        { "nothing handed", $"Refused: '{Typed}' is directory-synced, so Send As has to be written in Exchange Online as well, and this change was not prepared for that. Nothing was written." },
        { "no cloud object", $"Refused: '{Typed}' is directory-synced, so Send As has to be written in Exchange Online as well, and the recipient that stands for it there could not be identified. Nothing was written." },
        { "cloud object unbound", $"Refused: '{Typed}' is directory-synced, so Send As has to be written in Exchange Online as well, and Exchange Online gave no object GUID for '{Typed}' to write the right on. Nothing was written." },
        { "no account", $"Refused: '{Typed}' is directory-synced, so Send As has to be written in Exchange Online as well, and its on-premises account could not be identified. Nothing was written." },
        { "grantee unbound", $"Refused: '{Typed}' is directory-synced, so Send As has to be written in Exchange Online as well, and Exchange Online holds no recipient for '{Trustee}'. Nothing was written." },
        { "grantee without a recipient", $"Refused: '{Typed}' is directory-synced, so Send As has to be written in Exchange Online as well, and Exchange Online gave no object GUID for '{Trustee}' to write the right for. Nothing was written." },
    };

    [Theory]
    [MemberData(nameof(RefusedBindings))]
    public async Task ABindingThatWasNotMade_IsRefused_InPlainWords_BeforeAnythingIsAskedOrWritten(string what, string refusal)
    {
        var sides = what switch
        {
            "nothing handed" => null,
            "no cloud object" => Bound(mailbox: OnPremGrantee.Bound(MailboxAccount)),
            "cloud object unbound" => new SendAsOnPrem(BoundGrantee,
                OnPremGrantee.Unbound($"Exchange Online gave no object GUID for '{Typed}' to write the right on")),
            "no account" => new SendAsOnPrem(BoundGrantee),
            "grantee unbound" => Bound(grantee: OnPremGrantee.Unbound($"Exchange Online holds no recipient for '{Trustee}'")),
            _ => Bound(grantee: OnPremGrantee.Bound(GranteeAccount)),
        };
        var mailbox = what is "cloud object unbound" or "no account" ? ExchangeWriteHarness.Validated(Mailbox, directoryObjectGuid: null, synced: true) : Synced();
        var service = new Service(_h);

        foreach (var grant in new[] { true, false })
        {
            var result = await Change(service, grant, mailbox, sides);

            Assert.False(result.Success);
            Assert.Equal(refusal, result.Message);
            Assert.Null(result.SendAsSides);
        }
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
        Assert.Equal(0, service.CredentialRequests);
    }

    // ---- the second side is not attempted when the first is not settled ----------------------------------------------

    [Theory]
    [InlineData(true, "refused")]
    [InlineData(false, "refused")]
    [InlineData(true, "not shown")]
    [InlineData(false, "not shown")]
    [InlineData(true, "session broke")]
    [InlineData(false, "session broke")]
    [InlineData(true, "not read back")]
    public async Task AnOnPremisesHalfThatIsNotSettled_FailsTheRight_AndExchangeOnlineIsNotWritten(bool grant, string how)
    {
        if (!grant)
            BothInPlace();
        var write = Write(grant, cloud: false);
        switch (how)
        {
            case "refused": _h.Failures[write] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in."); break;
            case "not shown": _h.LostWrites[write] = true; break;
            case "session broke": _h.OnPremTransportFailures[write] = "Processing data from the stand-in server failed."; break;
            // Stale for the write's own read-backs only, then failing: the grant is accepted and cannot be read back.
            default: _h.Failures["Get-ADPermission"] = "The stand-in could not read the entries."; break;
        }
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Empty(result.AppliedRights ?? []);
        Assert.Empty(_h.CallsTo(Write(grant, cloud: true)));
        Assert.Empty(_h.CallsTo("Get-RecipientPermission"));
        Assert.Equal(["Get-Recipient", "Get-Recipient"], SentToExchangeOnline()); // the check before the first write, and nothing after
        Assert.Equal(!grant, _h.SendAsEntries.ContainsKey(ExoEntry));

        var onPrem = Side(result, SendAsSide.OnPremises);
        var unknown = how is "session broke" or "not read back";
        Assert.Equal(how switch
        {
            "refused" => SendAsSideState.Failed,
            "not shown" => SendAsSideState.NotConfirmed,
            _ => SendAsSideState.Unknown,
        }, onPrem.State);
        var cloud = Side(result, SendAsSide.ExchangeOnline);
        Assert.Equal(SendAsSideState.NotAttempted, cloud.State);
        Assert.Equal(unknown
            ? "whether the on-premises half took is unknown, so the Exchange Online half was not attempted"
            : how == "not shown"
                ? "the on-premises half was accepted and is not confirmed, so the Exchange Online half was not attempted"
                : "the on-premises half did not succeed, so the Exchange Online half was not attempted", cloud.Reason);
        Assert.Equal(unknown, result.Unconfirmed);
        Assert.Contains("Nothing was written in Exchange Online", result.Message, StringComparison.Ordinal);
        Assert.Empty(result.HalfAppliedRights);
    }

    [Fact]
    public async Task ARevoke_WhoseOnPremisesEntriesCannotBeRead_RemovesNothingOnEitherSide()
    {
        BothInPlace();
        _h.Failures["Get-ADPermission"] = "The stand-in could not read the entries.";

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Contains("the account's on-premises Send As entries could not be read: The stand-in could not read the entries. Nothing was written in Exchange Online",
            result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Writes);
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.ExchangeOnline).State);
    }

    // ---- on-premises confirmed, Exchange Online not: a failed right, naming the sides -----------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteExchangeOnlineAcceptedThatTheReadBackDoesNotBearOut_FailsTheRight_NamingTheSides_AndRollsNothingBack(bool grant)
    {
        if (!grant)
            BothInPlace();
        _h.LostWrites[Write(grant, cloud: true)] = true;
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Empty(result.AppliedRights ?? []);
        Assert.Equal(["SendAs"], result.HalfAppliedRights);
        Assert.Equal(grant
            ? $"Failed on {Typed} (on-premises): SendAs: Send As was granted on-premises but is NOT confirmed in Exchange Online: Exchange Online accepted the grant, but reading it back "
              + "does not show it, so Send As is NOT confirmed in Exchange Online. The command was accepted and the entry does not show: check the mailbox's Send As entries in Exchange Online, where it may yet show. "
              + "Senders whose mailbox is in Exchange Online may be refused until this is checked. "
              + "The on-premises grant was left in place"
            : $"Failed on {Typed} (on-premises): SendAs: Send As was removed on-premises but is NOT confirmed in Exchange Online: Exchange Online accepted the removal, but reading it back "
              + "still shows the entry, so Send As is NOT confirmed removed in Exchange Online. The command was accepted and the entry still shows: check the mailbox's Send As entries in Exchange Online, "
              + "where the entry may yet go. An Exchange Online entry that is still there lets "
              + $"{Trustee} send as this mailbox from Exchange Online until it is removed. The on-premises removal was left in place",
            result.Message);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);

        // Exchange Online refused nothing: the write was accepted, and that side is not confirmed - never failed.
        Assert.Equal(SendAsSideState.NotConfirmed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(grant, _h.SendAsEntries.ContainsKey(OnPremEntry)); // the on-premises half stands
        Assert.Empty(_h.CallsTo(Write(!grant, cloud: false)));

        // Read three times, two seconds apart, before it is called not confirmed - and the write is sent once.
        Assert.Equal(MailboxPermissionService.ReadBackAttempts, _h.CallsTo("Get-RecipientPermission").Count);
        Assert.Equal([MailboxPermissionService.ReadBackInterval, MailboxPermissionService.ReadBackInterval], service.Pauses);
        Assert.Single(_h.CallsTo(Write(grant, cloud: true)));
    }

    [Fact]
    public async Task ExchangeOnlineRefusingTheWrite_FailsTheRight_SayingWhatWorksAndWhatDoesNot()
    {
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Contains("Send As was granted on-premises but NOT in Exchange Online: The trustee is not valid for the stand-in. "
            + "Senders whose mailbox is in Exchange Online may be refused until this is fixed. The on-premises grant was left in place", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Partial", result.Message, StringComparison.Ordinal);
        Assert.Equal(SendAsSideState.Failed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.True(Side(result, SendAsSide.ExchangeOnline).Attempted);
    }

    /// <summary>An error with no refusal named in it and no ids of a response: what a request that got no answer leaves.</summary>
    private const string NamesNoRefusal = "A server side error has occurred because of which the operation could not be completed. Please try again after some time.";

    // Whatever the error - Exchange's refusal, or one that names none - an Exchange Online half the read-back shows as
    // asked is in place: said as found, with the error kept, and the right is applied.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task AnExchangeOnlineWriteThatReturnedAnError_ThatTheMailboxShows_IsInPlace_SaidAsFound_WithTheErrorKept(bool grant, bool refused)
    {
        if (!grant)
            BothInPlace();
        const string refusal = "The stand-in gave up waiting for its answer.";
        _h.FailsAfterApplying[Write(grant, cloud: true)] = refused ? ExchangeWriteHarness.Refused(refusal) : NamesNoRefusal;

        var result = await Change(new Service(_h), grant, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.False(result.Unconfirmed);
        Assert.Single(_h.CallsTo(Write(grant, cloud: true)));
        Assert.Single(_h.CallsTo("Get-RecipientPermission"));
        var side = Side(result, SendAsSide.ExchangeOnline);
        Assert.Equal(SendAsSideState.Unchanged, side.State);
        Assert.True(side.FoundAfterError);
        Assert.Equal(MailboxPermissionService.InPlaceAfterError(grant, (refused ? refusal : NamesNoRefusal).TrimEnd('.')), side.Note);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineWriteWhoseErrorNamesNoRefusal_ThatTheMailboxDoesNotShow_IsUnknown_NeverFailed(bool grant)
    {
        if (!grant)
            BothInPlace();
        _h.Failures[Write(grant, cloud: true)] = NamesNoRefusal;
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.Equal(["SendAs"], result.UnconfirmedRights);
        Assert.Contains($"Send As was {(grant ? "granted" : "removed")} on-premises, and whether it was {(grant ? "granted" : "removed")} in Exchange Online is unknown: "
            + $"Exchange Online returned an error for the {(grant ? "grant" : "removal")} that does not show whether it took (A server side error has occurred because of which "
            + $"the operation could not be completed. Please try again after some time), and reading it back {(grant ? "does not show Send As in place" : "still shows the entry")}",
            result.Message, StringComparison.Ordinal);
        Assert.Equal(SendAsSideState.Unknown, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Single(_h.CallsTo(Write(grant, cloud: true)));
        Assert.Equal(MailboxPermissionService.ReadBackAttempts, _h.CallsTo("Get-RecipientPermission").Count);
        Assert.Equal([MailboxPermissionService.ReadBackInterval, MailboxPermissionService.ReadBackInterval], service.Pauses);
    }

    [Fact]
    public async Task AnExchangeOnlineReadBackThatFails_LeavesTheRightUnknown_NotFailed()
    {
        _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.Contains("whether it was granted in Exchange Online is unknown: Exchange Online accepted the grant, but it could not be read back: The stand-in could not read the permissions.",
            result.Message, StringComparison.Ordinal);
        Assert.Equal(SendAsSideState.Unknown, Side(result, SendAsSide.ExchangeOnline).State);
    }

    [Fact]
    public async Task ARecipientThatChangesBetweenTheSides_LeavesExchangeOnlineUnwritten_SaidWithoutClaimingNothingWasWritten()
    {
        var service = new Service(_h);
        // Authorization is asked between the sides: that is where the recipient that stands for the mailbox goes away.
        // The third ask - after the on-premises session's first command and its write - is the one before Exchange Online.
        var result = await Change(service, grant: true, Synced(), Bound(), authority: Asking(n =>
        {
            if (n == 3)
                _h.Mailboxes.Remove(CloudObject.ToString("D"));
            return true;
        }));

        Assert.False(result.Success);
        Assert.Contains($"Send As was granted on-premises but NOT in Exchange Online: Exchange Online no longer holds '{Typed}', the mailbox this change was checked for "
            + $"({CloudObject:D}). Nothing was written in Exchange Online.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Refused", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Add-RecipientPermission"));
        Assert.True(_h.SendAsEntries.ContainsKey(OnPremEntry));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(["SendAs"], result.HalfAppliedRights);
    }

    // ---- revoke: "was not there" on a side is unchanged, not failed -------------------------------------------------------

    [Fact]
    public async Task ARevoke_WhereTheOnPremisesEntryWasNotThere_IsUnchangedOnThatSide_AndExchangeOnlineIsStillCleaned()
    {
        _h.SendAsEntries[ExoEntry] = true;

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Empty(_h.CallsTo("Remove-ADPermission"));
        Assert.Single(_h.CallsTo("Remove-RecipientPermission"));
        Assert.Empty(_h.SendAsEntries);
        Assert.Equal(SendAsSideState.Unchanged, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Contains("on-premises: was not there, nothing changed; Exchange Online: removed and confirmed.", result.Message, StringComparison.Ordinal);
        Assert.Empty(result.UnchangedRights ?? []);
    }

    [Fact]
    public async Task ARevoke_WhereTheExchangeOnlineEntryWasNotThere_IsUnchangedOnThatSide_NotAFailure()
    {
        const string notThere = "Can't remove the access control entry on the object because the ACE isn't present.";
        Assert.True(ExchangeNoChangeWarning.SaysNothingChanged([notThere]));
        _h.SendAsEntries[OnPremEntry] = true;
        _h.Warnings["Remove-RecipientPermission"] = notThere;

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo("Remove-ADPermission"));
        Assert.Empty(_h.SendAsEntries);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(SendAsSideState.Unchanged, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Contains("Exchange Online: was not there, nothing changed.", result.Message, StringComparison.Ordinal);
        Assert.Empty(result.UnchangedRights ?? []); // one side changed, so the right did
    }

    [Fact]
    public async Task ARevoke_WhereNeitherSideHadTheEntry_IsASuccessThatChangedNothing()
    {
        _h.Warnings["Remove-RecipientPermission"] = "Can't remove the access control entry on the object because the ACE isn't present.";

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal(["SendAs"], result.UnchangedRights);
        Assert.Empty(result.ChangedRights);
        Assert.All(result.SendAsSides!, side => Assert.Equal(SendAsSideState.Unchanged, side.State));
    }

    // ---- the grantee --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGranteeWithNoOnPremisesAccount_NeedsNoOnPremisesEntry_AndOpensNoOnPremisesSession(bool grant)
    {
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound(grantee: CloudOnlyGrantee));

        Assert.True(result.Success, result.Message);
        Assert.Equal(["SendAs"], result.AppliedRights);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Single(_h.CallsTo(Write(grant, cloud: true)));
        Assert.Equal(SendAsSideState.NotNeeded, Side(result, SendAsSide.OnPremises).State);
        Assert.Contains($"on-premises: not needed ({Trustee} has no on-premises account, so no on-premises entry can name them); Exchange Online: ", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeWhoseOnPremisesSideIsNotNeeded_IsNotTaggedAsMadeOnPremises_WhetherItSucceedsOrFails(bool grant)
    {
        const string notNeeded = $"on-premises: not needed ({Trustee} has no on-premises account, so no on-premises entry can name them)";
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;

        var done = await Change(new Service(_h), grant, Synced(), Bound(grantee: CloudOnlyGrantee));

        Assert.Equal(grant
            ? $"{Trustee} has been granted SendAs on {Typed}. Send As - {notNeeded}; Exchange Online: granted and confirmed. {SendAsSide.WhatAConfirmedGrantRead}"
            : $"SendAs removed for {Trustee} on {Typed}. Send As - {notNeeded}; Exchange Online: removed and confirmed.", done.Message);

        _h.SendAsEntries.Clear();
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;
        _h.Failures[Write(grant, cloud: true)] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");

        var failed = await Change(new Service(_h), grant, Synced(), Bound(grantee: CloudOnlyGrantee));

        Assert.StartsWith($"Failed on {Typed}: SendAs: ", failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("(on-premises)", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FullAccessWithASendAs_ForAGranteeWithNoOnPremisesAccount_IsRefused_AndTheNameTypedIsNeverWrittenOnPremises()
    {
        // On-premises Exchange would resolve the name typed by itself - to nobody, or to an account that is not the
        // grantee the change was checked for. No account was bound, so the change is refused before anything is sent.
        _h.AddMailbox(Primary, Mailbox); // what an on-premises Add-MailboxPermission would be bound to
        _h.SendAsEntries[ExoEntry] = true;
        var service = new Service(_h);

        foreach (var grant in new[] { true, false })
        {
            var result = await Change(service, grant, Synced(), Bound(grantee: CloudOnlyGrantee), fullAccess: true);

            Assert.False(result.Success);
            Assert.Equal($"Refused: '{Typed}' lives on-premises, where Full Access can be written only for a grantee's on-premises account, and "
                + $"'{Trustee}' has none (Exchange Online reports it as not directory-synced). Nothing was written. "
                + "Send As can be changed on its own for such a grantee: it is written in Exchange Online only.", result.Message);
            Assert.Empty(result.AppliedRights ?? []);
        }

        Assert.Empty(_h.Calls);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.Connects);
        Assert.True(_h.SendAsEntries.ContainsKey(ExoEntry));

        // Send As alone, for the same grantee, is written in Exchange Online as it was.
        var alone = await Change(service, grant: false, Synced(), Bound(grantee: CloudOnlyGrantee));
        Assert.True(alone.Success, alone.Message);
        Assert.Empty(_h.CallsTo("Remove-MailboxPermission"));
        Assert.Equal(0, service.Connects);
    }

    // ---- the cancel, when the Exchange Online write is the change's first ------------------------------------------------

    [Theory]
    [InlineData(true, "during the reads")]
    [InlineData(false, "during the reads")]
    [InlineData(true, "before the connection")]
    [InlineData(false, "before the connection")]
    [InlineData(true, "during the last ask")]
    [InlineData(false, "during the last ask")]
    public async Task ACancelBeforeTheExchangeOnlineWrite_OfAGranteeWithNoOnPremisesAccount_LeavesAsAWriteNeverSent(bool grant, string when)
    {
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;
        using var cancel = new CancellationTokenSource();
        WriteAuthority authority = WriteAuthorityStandIn.Allowing();
        if (when == "during the reads")
        {
            // The first two reads are the check before anything is written; the third is made with the write's
            // connection held, immediately before the write.
            var reads = 0;
            _h.AtCall = command =>
            {
                if (command == "Get-Recipient" && ++reads == 3)
                    cancel.Cancel();
            };
        }
        else if (when == "during the last ask")
        {
            // The first ask is made before the connection is borrowed; the second, the connection held and the reads
            // done, immediately before the write: the cancel is made while that one is answered, and it allows.
            authority = Asking(n =>
            {
                if (n == 2)
                    cancel.Cancel();
                return true;
            });
        }
        else
        {
            authority = Asking(_ => { cancel.Cancel(); return true; });
        }
        var service = new Service(_h);
        var sides = Bound(grantee: CloudOnlyGrantee);

        var thrown = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(() => grant
            ? service.AddMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: false, sendAs: true, cancel.Token, sides, authority: authority)
            : service.RemoveMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: false, sendAs: true, cancel.Token, sides, authority: authority));

        Assert.True(PermissionChangeFailure.CancelledBeforeItWasSent(thrown, cancel.Token));
        Assert.Empty(_h.Writes);
        Assert.Empty(_h.CallsTo("Get-RecipientPermission"));
        Assert.Equal(!grant, _h.SendAsEntries.ContainsKey(ExoEntry));
        Assert.Equal(0, service.Connects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelOnceTheOnPremisesWriteWasSent_DoesNotStopTheExchangeOnlineWrite(bool grant)
    {
        if (!grant)
            BothInPlace();
        using var cancel = new CancellationTokenSource();
        _h.AtCall = command =>
        {
            if (command == Write(grant, cloud: false))
                cancel.Cancel();
        };
        var service = new Service(_h);

        var result = grant
            ? await service.AddMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: false, sendAs: true, cancel.Token, Bound(), authority: WriteAuthorityStandIn.Allowing())
            : await service.RemoveMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: false, sendAs: true, cancel.Token, Bound(), authority: WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo(Write(grant, cloud: true)));
    }

    // ---- authorization, re-checked before the second side ----------------------------------------------------------------

    [Fact]
    public async Task AuthorizationLostBetweenTheSides_LeavesExchangeOnlineUnwritten_AndFailsTheRight()
    {
        var asked = 0;

        // Held at the ask before the on-premises session's first command and at the one immediately before its write;
        // refused at the one before the Exchange Online side.
        var result = await Change(new Service(_h), grant: true, Synced(), Bound(), authority: Asking(n => (asked = n) <= 2, Denied));

        Assert.Equal(3, asked);
        Assert.False(result.Success);
        Assert.Contains("Send As was granted on-premises but NOT in Exchange Online: authorization was refused before the Exchange Online write (Authorization denied). "
            + "Nothing was written in Exchange Online.", result.Message, StringComparison.Ordinal);
        Assert.Null(result.RecheckRefusal); // the on-premises side stands: no refusal "with nothing written"
        Assert.Single(_h.CallsTo("Add-ADPermission"));
        Assert.Empty(_h.CallsTo("Add-RecipientPermission"));
        Assert.Equal(["Get-Recipient", "Get-Recipient"], SentToExchangeOnline());
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.ExchangeOnline).State);
    }

    [Fact]
    public async Task AnAuthorizationReCheckThatThrows_IsNeverReadAsStillAuthorized()
    {
        var result = await Change(new Service(_h), grant: true, Synced(),
            Bound(), authority: Asking(n => n <= 2 ? true : throw new InvalidOperationException("the stand-in provider is gone")));

        Assert.False(result.Success);
        Assert.Empty(_h.CallsTo("Add-RecipientPermission"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.ExchangeOnline).State);
    }

    // ---- Send As alone: the check before the entries are read claims no write -------------------------------------------

    // The first ask is made before the session's first command, which is a read; the second immediately before the
    // on-premises write. A second ask that cannot be made follows reads alone: nothing was written, and it says so.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendAsAlone_WhoseAskBeforeTheWriteCannotBeMade_SaysNothingWasWritten(bool grant)
    {
        if (!grant)
            BothInPlace();

        var result = await Change(new Service(_h), grant, Synced(), Bound(),
            authority: Asking(n => n == 1 ? true : throw new InvalidOperationException("the stand-in store is unreadable")));

        Assert.False(result.Success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, result.Message);
        Assert.True(result.RecheckRefusal!.CouldNotBeMade);
        Assert.Empty(_h.CallsTo(Write(grant, cloud: false)));
        Assert.Empty(_h.CallsTo(Write(grant, cloud: true)));
        Assert.Empty(_h.Writes);
    }

    // A cancel made while the ask before the on-premises write is answered stops it: nothing is sent, and the change
    // leaves as one the operator cancelled before anything was sent.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendAsAlone_CancelledWhileItsAskBeforeTheWriteIsAnswered_SendsNothing_AndIsSaidAsCancelled(bool grant)
    {
        if (!grant)
            BothInPlace();
        using var cancel = new CancellationTokenSource();
        var authority = Asking(n =>
        {
            if (n == 2)
                cancel.Cancel();
            return true;
        });
        var service = new Service(_h);

        var thrown = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(() => grant
            ? service.AddMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: false, sendAs: true, cancel.Token, Bound(), authority: authority)
            : service.RemoveMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: false, sendAs: true, cancel.Token, Bound(), authority: authority));

        Assert.True(PermissionChangeFailure.CancelledBeforeItWasSent(thrown, cancel.Token));
        Assert.Empty(_h.CallsTo(Write(grant, cloud: false)));
        Assert.Empty(_h.CallsTo(Write(grant, cloud: true)));
        Assert.Empty(_h.Writes);
    }

    // Full Access is written first, and the ask before the Send As write cannot be made: Full Access stands, and the
    // refusal never says nothing was written.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullAccessThenSendAs_WhoseAskBeforeTheSendAsCannotBeMade_KeepsTheAfterAWriteWording(bool grant)
    {
        if (!grant)
            BothInPlace();

        var result = await Change(new Service(_h), grant, Synced(), Bound(), fullAccess: true,
            authority: Asking(n => n == 1 ? true : throw new InvalidOperationException("the stand-in store is unreadable")));

        Assert.False(result.Success);
        Assert.Single(_h.CallsTo(grant ? "Add-MailboxPermission" : "Remove-MailboxPermission"));
        Assert.Empty(_h.CallsTo(Write(grant, cloud: false)));
        Assert.Contains("authorization could not be re-checked before the on-premises write", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was written.", result.Message, StringComparison.Ordinal);
        Assert.Null(result.RecheckRefusal);
    }

    // ---- a change can be cancelled only up to its first write ------------------------------------------------------------

    // Full Access is written first; the operator cancels as its command is sent. The change's first write went out, so
    // the cancel no longer applies: Send As is still written on both sides, behind its own asks, and the result, the
    // records and the administrators' mail say both rights were done.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullAccessThenSendAs_CancelledOnceFullAccessWasSent_CarriesSendAsThroughOnBothSides(bool grant)
    {
        if (!grant)
            BothInPlace();
        using var cancel = new CancellationTokenSource();
        _h.AtCall = command =>
        {
            if (command == (grant ? "Add-MailboxPermission" : "Remove-MailboxPermission"))
                cancel.Cancel();
        };
        var service = new Service(_h);

        var result = grant
            ? await service.AddMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: true, sendAs: true, cancel.Token, Bound(), authority: WriteAuthorityStandIn.Allowing())
            : await service.RemoveMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: true, sendAs: true, cancel.Token, Bound(), authority: WriteAuthorityStandIn.Allowing());

        Assert.True(cancel.IsCancellationRequested);
        Assert.True(result.Success, result.Message);
        Assert.Equal(["FullAccess", "SendAs"], result.AppliedRights);
        Assert.Single(_h.CallsTo(grant ? "Add-MailboxPermission" : "Remove-MailboxPermission"));
        Assert.Single(_h.CallsTo(Write(grant, cloud: false)));
        Assert.Single(_h.CallsTo(Write(grant, cloud: true)));
        Assert.Equal(grant, _h.SendAsEntries.ContainsKey(OnPremEntry));
        Assert.Equal(grant, _h.SendAsEntries.ContainsKey(ExoEntry));
        Assert.All(result.SendAsSides!, side => Assert.Equal(SendAsSideState.Confirmed, side.State));

        // The page's words.
        var said = MailboxPermissionService.SaidAsChanged(result, Trustee, Typed, grant).Message;
        Assert.Contains(grant
            ? "Send As - on-premises: granted and confirmed; Exchange Online: granted and confirmed."
            : "Send As - on-premises: removed and confirmed; Exchange Online: removed and confirmed.", said, StringComparison.Ordinal);
        Assert.DoesNotContain("cancel", said, StringComparison.OrdinalIgnoreCase);

        // The records: one row for Full Access and one per Send As side, each a success.
        Assert.True(MailboxPermissionService.RecordOnPremChange(_h.Audit, NullLogger.Instance, "the change", MailboxPermissionService.OnPremChangeActions.Single(grant),
            ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, Trustee, "INC100", grant, fullAccess: true, sendAs: true, autoMap: true, result, Synced(), null));
        var verb = grant ? "Add" : "Remove";
        var rows = _h.AuditRows();
        Assert.Equal([$"OnPrem_{verb}FullAccess", $"OnPrem_{verb}SendAs", $"{verb}SendAs"], rows.Select(r => r.GetProperty("action").GetString()));
        Assert.All(rows, r => Assert.Equal("Success", r.GetProperty("result").GetString()));

        // The administrators' mail: a success naming both sides as done, and nobody is owed a follow-up.
        Assert.Equal(grant
            ? $"FullAccess+SendAs (Send As - on-premises: granted and confirmed; Exchange Online: granted and confirmed. {SendAsSide.WhatAConfirmedGrantRead})"
            : "FullAccess+SendAs (Send As - on-premises: removed and confirmed; Exchange Online: removed and confirmed.)",
            MailboxPermissionService.RightsWithSendAsSides("FullAccess+SendAs", result, grant));
        Assert.Empty(result.HalfAppliedRights);
        Assert.False(result.Unconfirmed);
    }

    // A cancel made before the change's first write - Full Access with Send As, cancelled as the first ask is answered -
    // sends nothing on either side, and leaves as a cancel of a change never sent.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullAccessThenSendAs_CancelledBeforeTheFirstWrite_SendsNothingOnEitherSide_AndIsSaidAsCancelled(bool grant)
    {
        if (!grant)
            BothInPlace();
        using var cancel = new CancellationTokenSource();
        var authority = Asking(n =>
        {
            if (n == 1)
                cancel.Cancel();
            return true;
        });
        var service = new Service(_h);

        var thrown = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(() => grant
            ? service.AddMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: true, sendAs: true, cancel.Token, Bound(), authority: authority)
            : service.RemoveMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: true, sendAs: true, cancel.Token, Bound(), authority: authority));

        Assert.True(PermissionChangeFailure.CancelledBeforeItWasSent(thrown, cancel.Token));
        Assert.Empty(_h.Writes);
        Assert.Equal(!grant, _h.SendAsEntries.ContainsKey(OnPremEntry));
        Assert.Equal(!grant, _h.SendAsEntries.ContainsKey(ExoEntry));
    }

    // Send As alone, whose on-premises side is already as asked: the read sends nothing there, so the Exchange Online
    // write is the change's first, and a cancel made before it - as its connection is asked for, or while the ask
    // immediately before the write is answered - sends nothing on either side.
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    [InlineData(false, 3)]
    public async Task SendAsAlone_OnPremisesAlreadyAsAsked_CancelledBeforeTheExchangeOnlineWrite_SendsNothing(bool grant, int cancelledAtAsk)
    {
        if (grant)
            _h.SendAsEntries[OnPremEntry] = true; // on-premises already holds the grant
        else
            _h.SendAsEntries[ExoEntry] = true; // on-premises holds nothing to remove; Exchange Online does
        using var cancel = new CancellationTokenSource();
        var authority = Asking(n =>
        {
            if (n == cancelledAtAsk)
                cancel.Cancel();
            return true;
        });
        var service = new Service(_h);

        var thrown = await Assert.ThrowsAsync<PermissionWriteNotSubmittedException>(() => grant
            ? service.AddMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: false, sendAs: true, cancel.Token, Bound(), authority: authority)
            : service.RemoveMailboxPermissionsOnPremAsync(Typed, Synced(), Trustee, fullAccess: false, sendAs: true, cancel.Token, Bound(), authority: authority));

        Assert.True(PermissionChangeFailure.CancelledBeforeItWasSent(thrown, cancel.Token));
        Assert.Empty(_h.Writes);
        Assert.Empty(_h.CallsTo(Write(grant, cloud: true)));
        Assert.Equal(grant, _h.SendAsEntries.ContainsKey(OnPremEntry));
        Assert.Equal(!grant, _h.SendAsEntries.ContainsKey(ExoEntry));
    }

    // ---- Full Access with it, and auto-mapping ---------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullAccessAndSendAsTogether_AreBothForTheBoundGrantee_OnEverySide(bool grant)
    {
        if (!grant)
            BothInPlace();

        var result = await Change(new Service(_h), grant, Synced(), Bound(), fullAccess: true, user: TypedTrustee);

        Assert.True(result.Success, result.Message);
        Assert.Equal(["FullAccess", "SendAs"], result.AppliedRights);
        var fullAccess = Assert.Single(_h.CallsTo(grant ? "Add-MailboxPermission" : "Remove-MailboxPermission"));
        Assert.Equal(Mailbox.ToString("D"), ExchangeWriteHarness.Bound(fullAccess, "Identity")?.ToString());
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Bound(fullAccess, "User")?.ToString());
        Assert.DoesNotContain(_h.Calls.Cast<Hashtable>(), call => new[] { "Trustee", "User" }
            .Any(parameter => Equals(ExchangeWriteHarness.Bound(call, parameter)?.ToString(), TypedTrustee)));
    }

    [Fact]
    public async Task FullAccessApplied_AndSendAsMissingItsExchangeOnlineHalf_IsPartial_WithOnlyFullAccessApplied()
    {
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");

        var result = await Change(new Service(_h), grant: true, Synced(), Bound(), fullAccess: true);

        Assert.False(result.Success);
        Assert.StartsWith($"Partial: granted FullAccess on {Typed} (on-premises). Failed: SendAs: Send As was granted on-premises but NOT in Exchange Online", result.Message, StringComparison.Ordinal);
        Assert.Equal(["FullAccess"], result.AppliedRights);
        Assert.Equal(["SendAs"], result.HalfAppliedRights);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task TheOnPremisesFullAccessGrant_PassesTheOperatorsAutoMappingChoice(bool autoMapping, bool synced)
    {
        var service = new Service(_h);

        var result = await service.AddMailboxPermissionsOnPremAsync(Typed, synced ? Synced() : NotSynced(), Trustee, fullAccess: true, sendAs: false,
            TestContext.Current.CancellationToken, autoMapping: autoMapping, onPremGrantee: OnPremGrantee.Bound(GranteeAccount), authority: WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        var remote = Assert.Single(_h.CallsTo("Invoke-Command"));
        Assert.Equal(MailboxPermissionService.OnPremFullAccessGrantScript, remote["Script"]);
        Assert.Contains("-AutoMapping $AutoMapping", MailboxPermissionService.OnPremFullAccessGrantScript, StringComparison.Ordinal);
        var grantCall = Assert.Single(_h.CallsTo("Add-MailboxPermission"));
        Assert.Equal(autoMapping, ExchangeWriteHarness.Bound(grantCall, "AutoMapping"));

        // Synced or not, the grant is for the account bound for the grantee.
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Bound(grantCall, "User")?.ToString());
    }

    [Fact]
    public void ThePage_CarriesTheAutoMappingChoiceToTheOnPremisesGrant_AndItsRecord()
    {
        var page = Page();

        var staged = page.IndexOf("onPremAutoMapping = autoMap;", StringComparison.Ordinal);
        var confirm = page.IndexOf("onPremConfirmPending = true;", StringComparison.Ordinal);
        Assert.True(staged > 0 && staged < confirm, "the choice is staged with the rest of the change, before the confirmation is shown");
        Assert.Contains("var autoMap = onPremAutoMapping;", page, StringComparison.Ordinal);
        Assert.Contains("fullAccess, sendAs, onPremActivity.CancellationToken, sendAsExchangeOnline, autoMap, onPremGrantee, authority)", page, StringComparison.Ordinal);
        Assert.Contains("autoMap, opResult, onPremValidation.Mailbox, onPremServicedNote);", page, StringComparison.Ordinal);
        // The box is shown for a grant of Full Access wherever the mailbox lives, and both writes take it.
        Assert.Contains("@if (tabIndex == 0 && grantFullAccess)", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TheRowsOfAnOnPremisesChange_AreOnePerRight_EachWithItsOwnResult_UnderTheSingleChangesOrTheCsvRowsActions(bool isAdd, bool single)
    {
        // Full Access applied, Send As refused, on a mailbox that is not synced: a partial result, as the outcome builds it.
        var result = isAdd
            ? MailboxPermissionOutcome.ForGrant(Typed, Trustee, [RightOutcome.Ok("FullAccess"), RightOutcome.Failed("SendAs", "Access is denied.")], onPrem: true)
            : MailboxPermissionOutcome.ForRevoke(Typed, Trustee, [RightOutcome.Ok("FullAccess"), RightOutcome.Failed("SendAs", "Access is denied.")], onPrem: true);
        var actions = single ? MailboxPermissionService.OnPremChangeActions.Single(isAdd) : MailboxPermissionService.OnPremChangeActions.CsvRow(isAdd);

        var written = MailboxPermissionService.RecordOnPremChange(_h.Audit, NullLogger.Instance, SelfGrantRefusalRecord.OnPremChangeRecord, actions,
            ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, Trustee, "INC100", isAdd, fullAccess: true, sendAs: true, autoMap: false, result, NotSynced(),
            servicedNote: null);

        Assert.True(written);
        var verb = isAdd ? "Add" : "Remove";
        Assert.Equal(single
            ? new MailboxPermissionService.OnPremChangeActions($"OnPrem_{verb}FullAccess", $"OnPrem_{verb}SendAs", $"{verb}SendAs")
            : new MailboxPermissionService.OnPremChangeActions($"Bulk{verb}_OnPrem_FullAccess", $"Bulk{verb}_OnPrem_SendAs", $"Bulk{verb}_SendAs"), actions);
        var rows = _h.AuditRows();
        Assert.Equal([actions.FullAccess, actions.OnPremSendAs], rows.Select(row => row.GetProperty("action").GetString()));

        // The right that took is a Success row though the change failed, carrying the auto-mapping choice of a grant.
        Assert.Equal("Success", rows[0].GetProperty("result").GetString());
        Assert.Equal("FullAccess", rows[0].GetProperty("permissionType").GetString());
        static bool Unset(System.Text.Json.JsonElement row, string property) =>
            !row.TryGetProperty(property, out var value) || value.ValueKind == System.Text.Json.JsonValueKind.Null;
        if (isAdd)
            Assert.False(rows[0].GetProperty("autoMapping").GetBoolean());
        else
            Assert.True(Unset(rows[0], "autoMapping"));
        Assert.True(Unset(rows[0], "error"));
        Assert.Equal(Mailbox.ToString("D"), rows[0].GetProperty(ValidatedMailbox.AuditKey).GetString());

        Assert.Equal("Failed", rows[1].GetProperty("result").GetString());
        Assert.Equal("SendAs", rows[1].GetProperty("permissionType").GetString());
        Assert.Equal(result.Message, rows[1].GetProperty("error").GetString());
        Assert.True(Unset(rows[1], "autoMapping"));
        Assert.Equal(Mailbox.ToString("D"), rows[1].GetProperty(ValidatedMailbox.AuditKey).GetString());

        // The outcome as built names nobody as written - only a change whose commands were sent does - so neither row does.
        Assert.All(rows, row => Assert.True(Unset(row, MailboxPermissionService.GranteeDirectoryAuditKey)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task EachRightsRowOfAnOnPremisesChange_NamesTheAccountItsCommandWasSentFor_BesideTheGranteeAsTyped(bool isAdd, bool synced)
    {
        // Full Access alone on a synced mailbox, and Full Access with Send As on one that is not: every row is a right
        // written on-premises alone, for the account bound in the forest.
        _h.AddMailbox(Primary, Mailbox); // what the on-premises Get-Mailbox answers for the mailbox's GUID
        var service = new Service(_h);
        var mailbox = synced ? Synced() : NotSynced();
        var result = isAdd
            ? await service.AddMailboxPermissionsOnPremAsync(Typed, mailbox, TypedTrustee, fullAccess: true, sendAs: !synced, TestContext.Current.CancellationToken, onPremGrantee: OnPremGrantee.Bound(GranteeAccount), authority: WriteAuthorityStandIn.Allowing())
            : await service.RemoveMailboxPermissionsOnPremAsync(Typed, mailbox, TypedTrustee, fullAccess: true, sendAs: !synced, TestContext.Current.CancellationToken, onPremGrantee: OnPremGrantee.Bound(GranteeAccount), authority: WriteAuthorityStandIn.Allowing());
        Assert.True(result.Success, result.Message);

        MailboxPermissionService.RecordOnPremChange(_h.Audit, NullLogger.Instance, SelfGrantRefusalRecord.OnPremChangeRecord, MailboxPermissionService.OnPremChangeActions.Single(isAdd),
            ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, TypedTrustee, "INC100", isAdd, fullAccess: true, sendAs: !synced, autoMap: true, result, mailbox, servicedNote: null);

        var rows = _h.AuditRows();
        Assert.Equal(synced ? 1 : 2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(TypedTrustee, row.GetProperty("affectedUser").GetString());
            Assert.Equal(GranteeAccount, row.GetProperty(MailboxPermissionService.GranteeDirectoryAuditKey).GetString());
            Assert.False(row.TryGetProperty(MailboxPermissionService.GranteeAuditKey, out _)); // nothing was written in Exchange Online
        });
    }

    [Fact]
    public void TheConfirmationNote_SaysSendAsIsWrittenWhereTheGranteeExists_AndKeepsToTheNoteLimits()
    {
        var page = Page();
        var note = ConfirmationNote(page);

        Assert.Equal(TargetShown + "\n                    This mailbox is on-premises: the change runs on the on-prem Exchange server. "
            + "Each right is written only for what the User box names: one on-premises account or group, a well-known principal, or, to remove an entry, its SID. "
            + "On a synced mailbox Send As goes to each side that holds the grantee, a removal by SID to this side alone.", note.ReplaceLineEndings("\n"));
        // A grantee Exchange Online does not hold is written on-premises alone: the note may not promise Exchange Online.
        Assert.DoesNotContain("is also written in Exchange Online", page, StringComparison.Ordinal);
    }

    /// <summary>
    /// How a confirmation shows the mailbox: the staged target, in bold on a line of its own above the note, never inside
    /// the note's sentences - so the note is the same whatever the length of the address typed (the box sets none).
    /// </summary>
    private const string TargetShown = "<div class=\"fw-semibold text-break\">@onPremTarget</div>";

    /// <summary>The on-premises confirmation note of <paramref name="page"/>'s source, as written there.</summary>
    private static string ConfirmationNote(string page)
    {
        var start = page.IndexOf(TargetShown, StringComparison.Ordinal);
        return page[start..page.IndexOf("<div class=\"mt-2\">", start, StringComparison.Ordinal)].Trim();
    }

    [Theory]
    [InlineData("MailboxPermissions.razor", 3)]
    [InlineData("CalendarPermissions.razor", 2)]
    public void TheConfirmationNote_AsTheOperatorReadsIt_StaysWithinTheNoteLimits_WhateverTheTarget(string file, int sentences)
    {
        // The target is on its own line above the note, so the note as shown is its fixed text alone, for an address of
        // any length.
        var note = ConfirmationNote(File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", file)));
        Assert.StartsWith(TargetShown, note, StringComparison.Ordinal);
        var fixedText = note[TargetShown.Length..].Trim();
        Assert.DoesNotContain('<', fixedText); // nothing in it is markup, or a value
        Assert.DoesNotContain('@', fixedText);

        var shown = fixedText;
        Assert.Contains("a well-known principal, or, to remove an entry, its SID", shown, StringComparison.Ordinal); // what is written for no account

        Assert.True(shown.Length < 350, $"the note is {shown.Length} characters; a page note is under 350");
        Assert.Equal(sentences, fixedText.Count(c => c == '.'));
        Assert.True(sentences <= 3, "a page note is at most three short sentences");
    }

    // ---- who is mailed (owner ruling 2026-11-12), with the sides swapped ------------------------------------------------

    private static readonly string[] HalfAppliedMails =
        ["SendHalfOwedAdminNotificationAsync", "SendHalfAppliedUserNotificationAsync", "SendHalfAppliedOwnerNotificationAsync"];

    private EmailService Mail(bool notifyUsers = true)
    {
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        email.UserNotificationsEnabled.Returns(notifyUsers);
        return email;
    }

    private async Task<(EmailService Email, PermissionResult Result)> Notified(bool grant, SendAsOnPrem? sides = null, bool notifyUsers = true)
    {
        var email = Mail(notifyUsers);
        var result = await Change(new Service(_h), grant, Synced(), sides ?? Bound());
        await MailboxPermissionService.NotifyHalfOwedAsync(email, result, ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, Trustee,
            grant, "INC100", NullLogger.Instance);
        return (email, result);
    }

    private static List<string> Sent(EmailService email) =>
        email.ReceivedCalls().Select(call => call.GetMethodInfo().Name).Where(HalfAppliedMails.Contains).ToList();

    private static object?[] FollowUp(EmailService email) =>
        Assert.Single(email.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendHalfOwedAdminNotificationAsync").GetArguments();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnPremisesConfirmed_AndExchangeOnlineNotDone_StaysFailed_AndMailsTheAdminsAFollowUp_TheGranteeAndTheOwner_NamingExchangeOnlineAsOwed(bool grant)
    {
        if (!grant)
            BothInPlace();
        _h.Failures[Write(grant, cloud: true)] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");

        var (email, result) = await Notified(grant);

        // The right is not among the applied ones, so the plain "granted" / "removed" mails are not owed for it.
        Assert.False(result.Success);
        Assert.Empty(result.AppliedRights ?? []);
        Assert.Equal(["SendAs"], result.HalfAppliedRights);
        Assert.Equal(HalfAppliedMails, Sent(email));
        await email.Received(1).SendHalfOwedAdminNotificationAsync(ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, Trustee, grant,
            Arg.Is<string>(reason => reason.StartsWith("Exchange Online: FAILED (The trustee is not valid for the stand-in", StringComparison.Ordinal)), "INC100",
            Arg.Is<string?>(notTold => notTold == null), exchangeOnlineOwed: true);
        await email.Received(1).SendHalfAppliedUserNotificationAsync(Trustee, Typed, ExchangeWriteHarness.OperatorLogonName, grant, exchangeOnlineOwed: true);
        await email.Received(1).SendHalfAppliedOwnerNotificationAsync(Typed, Trustee, ExchangeWriteHarness.OperatorLogonName, grant, exchangeOnlineOwed: true);
    }

    [Fact]
    public async Task BothSidesConfirmed_AndAnOnPremisesHalfThatFailed_SendNoneOfTheHalfAppliedMails()
    {
        var (whole, result) = await Notified(grant: true);
        Assert.True(result.Success, result.Message);
        Assert.Empty(Sent(whole));

        _h.SendAsEntries.Clear();
        _h.Calls.Clear();
        _h.Failures["Add-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");
        var (neither, failed) = await Notified(grant: true);
        Assert.False(failed.Success);
        Assert.Empty(Sent(neither));
    }

    [Fact]
    public async Task AnExchangeOnlineHalfWhoseOutcomeIsUnknown_MailsTheAdminsTheFollowUp_AndNotThePeople()
    {
        // Refused, and the mailbox cannot be read to bear it out: unknown.
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The stand-in gave up waiting for its answer.");
        _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";

        var (email, result) = await Notified(grant: true);

        Assert.True(result.Unconfirmed);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Equal(["SendHalfOwedAdminNotificationAsync"], Sent(email));
        Assert.Equal(MailboxPermissionService.PeopleNotToldExchangeOnlineOutcomeUnknown, FollowUp(email)[7]);
        Assert.Equal(true, FollowUp(email)[8]);
    }

    [Fact]
    public async Task AnOnPremisesHalfThatWasAlreadyAbsent_MailsTheAdminsTheFollowUp_AndNotThePeopleAgain()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.Failures["Remove-RecipientPermission"] = ExchangeWriteHarness.Refused("The stand-in refused the removal.");

        var (email, result) = await Notified(grant: false);

        Assert.False(result.Success);
        Assert.Equal(SendAsSideState.Unchanged, Side(result, SendAsSide.OnPremises).State);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Equal(["SendHalfOwedAdminNotificationAsync"], Sent(email));
        Assert.Equal("the on-premises half was already absent, so nothing changed for them", FollowUp(email)[7]);
        Assert.Equal(MailboxPermissionService.PeopleNotToldOnPremAlreadyAbsent, FollowUp(email)[7]);
    }

    [Fact]
    public async Task AnOnPremisesHalfThatWasAlreadyInPlace_SaysSoOfAGrant_NeverAbsent()
    {
        _h.SendAsEntries[OnPremEntry] = true;
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The stand-in refused the grant.");

        var (email, result) = await Notified(grant: true);

        Assert.Equal(SendAsSideState.Unchanged, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(["SendHalfOwedAdminNotificationAsync"], Sent(email));
        Assert.Equal("the on-premises half was already in place, so nothing changed for them", FollowUp(email)[7]);
    }

    // ---- a run after a half-applied change tells the people only what it changed ----------------------------------------

    [Fact]
    public async Task ARunAfterAHalfAppliedGrant_FindsTheOnPremisesEntryInPlace_WritesExchangeOnlineAlone_AndTellsThePeopleOfThatSide()
    {
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");
        var first = await Change(new Service(_h), grant: true, Synced(), Bound());
        Assert.Equal(["SendAs"], first.HalfAppliedRights);
        Assert.Equal(SendAsSideState.Confirmed, Side(first, SendAsSide.OnPremises).State);

        _h.Failures.Clear();
        _h.Calls.Clear();
        var again = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.True(again.Success, again.Message);
        Assert.Equal(SendAsSideState.Unchanged, Side(again, SendAsSide.OnPremises).State);
        Assert.Equal(SendAsSideState.Confirmed, Side(again, SendAsSide.ExchangeOnline).State);
        Assert.Empty(_h.CallsTo("Add-ADPermission")); // the entry is read as in place, and not written again
        Assert.Equal(MailboxPermissionService.OnPremSendAsReadScript, Assert.Single(_h.CallsTo("Invoke-Command"))["Script"]);
        Assert.Single(_h.CallsTo("Add-RecipientPermission"));
        Assert.NotNull(first.WrittenGrantee); // the first run's on-premises write named the account
        Assert.Null(again.WrittenGrantee); // the on-premises side was only read: no command there named the account
        Assert.Contains("Send As - on-premises: already in place, nothing changed; Exchange Online: granted and confirmed.", again.Message, StringComparison.Ordinal);
        Assert.Equal(["SendAs (completed in Exchange Online; already in place on-premises)"],
            MailboxPermissionService.RightsToTellPeopleOf(again.AppliedRights!, again, grant: true));

        // A third run changes nothing on-premises, and Exchange Online says so of its side too: nothing to tell.
        _h.Warnings["Add-RecipientPermission"] = "The appropriate access control entry is already present on the object.";
        var third = await Change(new Service(_h), grant: true, Synced(), Bound());
        Assert.True(third.Success, third.Message);
        Assert.Equal(["SendAs"], third.UnchangedRights);
        Assert.Empty(MailboxPermissionService.RightsToTellPeopleOf(third.AppliedRights!, third, grant: true));
    }

    [Fact]
    public async Task AnOnPremisesReadBeforeTheGrantThatFails_SettlesNothing_AndTheGrantIsWrittenAndReadBack_AsBefore()
    {
        // On-premises Exchange's own refusal of the read: the session is sound, so the grant is still sent.
        _h.Failures["Get-ADPermission"] = "The stand-in could not read the entries.";
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.Single(_h.CallsTo("Add-ADPermission"));
        Assert.NotEqual(SendAsSideState.Unchanged, Side(result, SendAsSide.OnPremises).State);
        Assert.NotEqual(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
    }

    [Fact]
    public async Task AnOnPremisesReadBeforeTheGrant_ThatFailsBecauseTheSessionIsGone_SendsNoGrant_AndTheSideIsNotWritten_NeverUnknown()
    {
        _h.OnPremTransportFailures["Get-ADPermission"] = "Processing data from the stand-in server failed.";

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.Empty(_h.CallsTo("Add-ADPermission"));
        Assert.Empty(_h.CallsTo(Write(grant: true, cloud: true)));
        Assert.Empty(_h.SendAsEntries);
        var side = Side(result, SendAsSide.OnPremises);
        Assert.Equal(SendAsSideState.NotAttempted, side.State);
        Assert.Equal("the on-premises session failed while the account's Send As entries were read, so the grant was not sent: Processing data from the stand-in server failed", side.Reason);
        Assert.False(result.Success);
        Assert.False(result.Unconfirmed, result.Message);
        Assert.Contains("so the grant was not sent: Processing data from the stand-in server failed. Nothing was written in Exchange Online", result.Message, StringComparison.Ordinal);
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.ExchangeOnline).State);
    }

    [Fact]
    public async Task AnOnPremisesSideThatHadNothingToRemove_IsSaidAsItWasFound_NeverAsRemovedOrConfirmed_InTheMessageAndTheFollowUp()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.Failures["Remove-RecipientPermission"] = ExchangeWriteHarness.Refused("The stand-in refused the removal.");

        var (email, result) = await Notified(grant: false);

        Assert.Equal(SendAsSideState.Unchanged, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(SendAsSideState.Failed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.EndsWith("SendAs: Send As was already absent on-premises but was NOT removed in Exchange Online: The stand-in refused the removal. "
            + $"An Exchange Online entry that is still there lets {Trustee} send as this mailbox from Exchange Online until it is removed. Nothing was changed on-premises",
            result.Message, StringComparison.Ordinal);
        foreach (var overclaimed in new[] { "was removed on-premises", "left in place" })
            Assert.DoesNotContain(overclaimed, result.Message, StringComparison.Ordinal);
        Assert.Equal(true, FollowUp(email)[8]);
        Assert.Equal(true, FollowUp(email)[9]);
    }

    [Fact]
    public async Task AGranteeWithNoOnPremisesAccount_WhoseExchangeOnlineWriteFails_HasNothingInPlace_AndSendsNoneOfTheHalfAppliedMails()
    {
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");

        var (email, result) = await Notified(grant: true, Bound(grantee: CloudOnlyGrantee));

        Assert.False(result.Success);
        Assert.Equal(SendAsSideState.NotNeeded, Side(result, SendAsSide.OnPremises).State);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Empty(Sent(email));
    }

    public static TheoryData<bool, string> EveryWayTheExchangeOnlineSideCanBeLeftUnsettled => new()
    {
        { true, "failed" }, { false, "failed" }, { true, "unknown" }, { false, "unknown" }, { true, "not attempted" }, { false, "not attempted" },
    };

    [Theory]
    [MemberData(nameof(EveryWayTheExchangeOnlineSideCanBeLeftUnsettled))]
    public async Task AGranteeWithNoOnPremisesAccount_WhoseExchangeOnlineSideIsNotSettled_IsNeverSaidToHaveBeenWrittenOnPremises(bool grant, string how)
    {
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;
        WriteAuthority? authority = null;
        string cause;
        switch (how)
        {
            case "failed":
                _h.Failures[Write(grant, cloud: true)] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");
                cause = $"Send As was NOT {(grant ? "granted" : "removed")} in Exchange Online: The trustee is not valid for the stand-in.";
                break;
            case "unknown":
                // Refused, and the mailbox cannot be read to bear it out.
                _h.Failures[Write(grant, cloud: true)] = ExchangeWriteHarness.Refused("The stand-in gave up waiting for its answer.");
                _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";
                cause = $"Whether Send As was {(grant ? "granted" : "removed")} in Exchange Online is unknown: Exchange Online reported an error for the {(grant ? "grant" : "removal")} (The stand-in gave up waiting for its answer)";
                break;
            default:
                authority = Asking(_ => false, Denied);
                cause = Denied;
                break;
        }
        var email = Mail();
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound(grantee: CloudOnlyGrantee), authority: authority);
        await MailboxPermissionService.NotifyHalfOwedAsync(email, result, ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, Trustee,
            grant, "INC100", NullLogger.Instance);

        // The Exchange Online write is this change's first: a refusal before it is the change's own, with nothing written
        // on either side and no side said.
        if (authority is not null)
        {
            Assert.False(result.Success);
            Assert.Equal(cause, result.Message);
            Assert.NotNull(result.RecheckRefusal);
            Assert.Null(result.SendAsSides);
            Assert.Empty(_h.Writes);
            Assert.Equal(0, service.Connects);
            Assert.Empty(email.ReceivedCalls());
            return;
        }

        // Nothing was sent on-premises, and the on-premises side is not needed.
        Assert.False(result.Success);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.NotNeeded, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(how == "unknown", result.Unconfirmed);

        // The message - the detail of the administrators' mail - says what is true of each side.
        var notNeeded = $"Nothing was written on-premises: {Trustee} has no on-premises account, so no on-premises entry can name them.";
        Assert.Contains(cause, result.Message, StringComparison.Ordinal);
        Assert.Contains(notNeeded, result.Message, StringComparison.Ordinal);
        Assert.Contains(grant
            ? (how == "unknown" ? $"{Trustee} may not be able to send as this mailbox until this is checked" : $"{Trustee} cannot send as this mailbox until this is fixed")
            : $"An Exchange Online entry that is still there lets {Trustee} send as this mailbox until it is removed",
            result.Message, StringComparison.Ordinal);
        foreach (var untrue in new[] { "granted on-premises", "removed on-premises", "left in place", "On-premises senders", "Senders whose mailbox is in Exchange Online" })
            Assert.DoesNotContain(untrue, result.Message, StringComparison.Ordinal);
        if (how == "failed")
        {
            Assert.EndsWith($"SendAs: {cause} {notNeeded} " + (grant
                ? $"{Trustee} cannot send as this mailbox until this is fixed"
                : $"An Exchange Online entry that is still there lets {Trustee} send as this mailbox until it is removed"), result.Message, StringComparison.Ordinal);
        }

        // The rights line of the administrators' mail says the same of each side, and nothing is half-applied to follow up.
        Assert.StartsWith($"SendAs (Send As - on-premises: not needed ({Trustee} has no on-premises account, so no on-premises entry can name them); Exchange Online: ",
            MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant), StringComparison.Ordinal);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Empty(Sent(email));
    }

    [Fact]
    public async Task WithUserNotificationsSwitchedOff_TheFollowUpSaysThePeopleWereNotTold_AndTheyAreNotMailed()
    {
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");

        var (email, _) = await Notified(grant: true, notifyUsers: false);

        Assert.Equal(["SendHalfOwedAdminNotificationAsync"], Sent(email));
        Assert.Equal(MailboxPermissionService.PeopleNotToldNotificationsOff, FollowUp(email)[7]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheHalfAppliedMails_ForAnExchangeOnlineHalfOwed_SayWhatWorksNow_AndWhatWaitsForIT(bool grant)
    {
        var (adminSubject, adminBody) = EmailService.HalfOwedAdminMail("CONTOSO\\operator", "10.0.0.5", "shared@contoso.test", "jdoe@contoso.test", grant,
            "Exchange Online: FAILED (not valid)", "INC100", exchangeOnlineOwed: true);
        var (userSubject, userBody) = EmailService.HalfAppliedUserMail("shared@contoso.test", "CONTOSO\\operator", grant, exchangeOnlineOwed: true);
        var (ownerSubject, ownerBody) = EmailService.HalfAppliedOwnerMail("jdoe@contoso.test", "CONTOSO\\operator", grant, exchangeOnlineOwed: true);

        Assert.Equal($"[Exchange Admin] FOLLOW-UP - Send As {(grant ? "granted" : "removed")} on-premises, Exchange Online half owed - shared@contoso.test - Ticket #INC100", adminSubject);
        Assert.Contains(grant
            ? "Send As on shared@contoso.test for jdoe@contoso.test was granted on-premises and confirmed, but it was NOT completed in Exchange Online. An entry naming jdoe@contoso.test "
              + "(a Deny on a group they belong to is not read) is in place on-premises; nothing was written in Exchange Online (the reason below says why), so sending from a "
              + "cloud (Exchange Online) mailbox may not work until the Exchange Online entry is added."
            : "Send As on shared@contoso.test for jdoe@contoso.test was removed on-premises and confirmed, but the removal was NOT completed in Exchange Online. An Exchange Online entry may still let jdoe@contoso.test send as the mailbox from a cloud (Exchange Online) mailbox until it is removed.",
            adminBody, StringComparison.Ordinal);
        Assert.Contains("Follow-up needed: the Exchange Online half of a Send As is owed", adminBody, StringComparison.Ordinal);
        Assert.Contains("The change is recorded as failed. Complete the Exchange Online half by hand, or run the change again once the cause is fixed. "
            + "The grantee and the mailbox owner have been told that the Exchange Online part is pending.", adminBody, StringComparison.Ordinal);

        Assert.Equal(grant ? "Mailbox Access Granted - in place for on-premises mailboxes, Exchange Online pending" : "Mailbox Access Removed - Exchange Online removal pending", userSubject);
        Assert.Contains(grant
            ? "The entry for you is in place on-premises, for sending from an on-premises mailbox. Sending as this mailbox from a cloud (Exchange Online) mailbox may not work until IT completes the Exchange Online part."
            : "Your Send As access to the mailbox below has been removed on-premises. An Exchange Online entry may still allow sending as this mailbox from a cloud (Exchange Online) mailbox until IT completes the removal.",
            userBody, StringComparison.Ordinal);

        Assert.Equal(grant ? "Access to Your Mailbox Has Been Granted - Exchange Online part pending" : "Access to Your Mailbox Has Been Removed - Exchange Online removal pending", ownerSubject);
        Assert.Contains(grant
            ? "jdoe@contoso.test has been granted Send As on your mailbox. The entry for them is in place on-premises, for sending from an on-premises mailbox. Sending as your mailbox from a cloud (Exchange Online) mailbox may not work until IT completes the Exchange Online part."
            : "Send As on your mailbox has been removed for jdoe@contoso.test on-premises. An Exchange Online entry may still let them send as your mailbox from a cloud (Exchange Online) mailbox until IT completes the removal.",
            ownerBody, StringComparison.Ordinal);
        Assert.DoesNotContain("for cloud mailboxes", userSubject, StringComparison.Ordinal);
        Assert.All(new[] { adminBody, userBody, ownerBody }, body => Assert.All(body, c => Assert.True(c < 128, "the mails are plain ASCII")));
    }

    // ---- the records: one row per side ----------------------------------------------------------------------------------

    private List<System.Text.Json.JsonElement> Record(PermissionResult result, ValidatedMailbox mailbox, bool grant = true)
    {
        var verb = grant ? "Add" : "Remove";
        MailboxPermissionService.LogOnPremSendAsSide(_h.Audit, ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", $"OnPrem_{verb}SendAs", Typed, Trustee,
            "INC100", result, mailbox, extra: null);
        MailboxPermissionService.LogExchangeOnlineSendAsSide(_h.Audit, ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", $"{verb}SendAs", Typed, Trustee,
            "INC100", result, mailbox, extra: null);
        return _h.AuditRows();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothSidesConfirmed_AreRecordedAsOneRowPerSide_EachWithItsOwnResult_AndTheObjectsWritten(bool grant)
    {
        if (!grant)
            BothInPlace();
        var result = await Change(new Service(_h), grant, Synced(), Bound());

        var rows = Record(result, Synced(), grant);

        Assert.Equal(2, rows.Count);
        var onPrem = Assert.Single(rows, r => r.GetProperty("action").GetString() == (grant ? "OnPrem_AddSendAs" : "OnPrem_RemoveSendAs"));
        Assert.Equal("Success", onPrem.GetProperty("result").GetString());
        Assert.Equal("SendAs", onPrem.GetProperty("permissionType").GetString());
        Assert.Equal(SendAsSide.OnPremises, onPrem.GetProperty(MailboxPermissionService.SendAsSideAuditKey).GetString());
        Assert.Equal("Confirmed", onPrem.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.Equal(Mailbox.ToString("D"), onPrem.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.Equal(MailboxAccount, onPrem.GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
        Assert.Equal(GranteeAccount, onPrem.GetProperty(MailboxPermissionService.GranteeDirectoryAuditKey).GetString());
        Assert.False(onPrem.TryGetProperty(MailboxPermissionService.RecipientAuditKey, out _));
        Assert.False(onPrem.TryGetProperty("mutationAttempted", out _));

        var cloud = Assert.Single(rows, r => r.GetProperty("action").GetString() == (grant ? "AddSendAs" : "RemoveSendAs"));
        Assert.Equal("Success", cloud.GetProperty("result").GetString());
        Assert.Equal("SendAs", cloud.GetProperty("permissionType").GetString());
        Assert.Equal(SendAsSide.ExchangeOnline, cloud.GetProperty(MailboxPermissionService.SendAsSideAuditKey).GetString());
        Assert.Equal("Confirmed", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        // The identity written is the one the Exchange Online commands named: the recipient that stands for the mailbox,
        // never the mailbox's own GUID, which no Exchange Online command of this side was sent.
        Assert.Equal(CloudObject.ToString("D"), cloud.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.Equal(ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo(Write(grant, cloud: true))), "Identity")?.ToString(),
            cloud.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.Equal(CloudObject.ToString("D"), cloud.GetProperty(MailboxPermissionService.RecipientAuditKey).GetString());
        Assert.Equal(TrusteeGuid.ToString("D"), cloud.GetProperty(MailboxPermissionService.GranteeAuditKey).GetString());
        Assert.False(cloud.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _));
        Assert.False(cloud.TryGetProperty(MailboxPermissionService.GranteeDirectoryAuditKey, out _));
        Assert.Equal(Trustee, cloud.GetProperty("affectedUser").GetString());

        Assert.Equal($"SendAs (Send As - on-premises: {(grant ? "granted" : "removed")} and confirmed; Exchange Online: {(grant ? "granted" : "removed")} and confirmed.{(grant ? " " + SendAsSide.WhatAConfirmedGrantRead : "")})",
            MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant));
    }

    [Fact]
    public async Task OnPremisesConfirmed_AndExchangeOnlineRefusing_IsRecordedAsASuccessRowAndAFailedRow()
    {
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");
        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        var rows = Record(result, Synced());

        var onPrem = Assert.Single(rows, r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");
        Assert.Equal("Success", onPrem.GetProperty("result").GetString());
        var cloud = Assert.Single(rows, r => r.GetProperty("action").GetString() == "AddSendAs");
        Assert.Equal("Failed", cloud.GetProperty("result").GetString());
        Assert.Equal("Failed", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.Contains("The trustee is not valid for the stand-in", cloud.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(cloud.TryGetProperty("mutationAttempted", out _));
        Assert.Contains("Exchange Online: FAILED", MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant: true), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExchangeOnlineHalfNeverAttempted_IsRecordedFailed_SayingNothingWasAttempted_AndNamingNoObjectWritten()
    {
        _h.Failures["Add-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");
        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        var rows = Record(result, Synced());

        var onPrem = Assert.Single(rows, r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");
        Assert.Equal("Failed", onPrem.GetProperty("result").GetString());
        Assert.Equal(MailboxAccount, onPrem.GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
        var cloud = Assert.Single(rows, r => r.GetProperty("action").GetString() == "AddSendAs");
        Assert.Equal("Failed", cloud.GetProperty("result").GetString());
        Assert.Equal("NotAttempted", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.False(cloud.GetProperty("mutationAttempted").GetBoolean());
        Assert.False(cloud.TryGetProperty(MailboxPermissionService.RecipientAuditKey, out _));
        Assert.False(cloud.TryGetProperty(MailboxPermissionService.GranteeAuditKey, out _));
    }

    [Fact]
    public async Task AnExchangeOnlineHalfWhoseOutcomeIsUnknown_IsRecordedUndetermined()
    {
        _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";
        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        var cloud = Assert.Single(Record(result, Synced()), r => r.GetProperty("action").GetString() == "AddSendAs");

        Assert.Equal("Undetermined", cloud.GetProperty("result").GetString());
        Assert.Equal("Unknown", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
    }

    /// <summary>An exception whose message cannot be read: reading it throws <paramref name="lost"/> in its place.</summary>
    private sealed class Unreadable(Exception lost) : Exception
    {
        public override string Message => throw lost;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineCallThatThrowsOnceItsWriteWasSent_IsUnknown_AndItsRowStillNamesTheRecipientAndTheGranteeTheCommandNamed(bool grant)
    {
        if (!grant)
            BothInPlace();

        // Every failure of the write and of its read-back is made a result inside the pooled call. What is left is a
        // throw out of the call itself once the write was sent: here the wait between two read-backs throws something
        // whose own message cannot be read, so saying why the read-back failed throws in its turn.
        _h.LostWrites[Write(grant, cloud: true)] = true;
        var service = new Service(_h);
        service.ReadBackPause = _ => throw new Unreadable(new InvalidOperationException("The stand-in lost the answer."));

        var result = await Change(service, grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        var sent = Assert.Single(_h.CallsTo(Write(grant, cloud: true)));
        var side = Side(result, SendAsSide.ExchangeOnline);
        Assert.Equal(SendAsSideState.Unknown, side.State);
        Assert.Equal("the Exchange Online write was sent and its outcome was not returned: The stand-in lost the answer", side.Reason);
        Assert.True(side.Attempted);
        Assert.Equal(ExchangeWriteHarness.Bound(sent, "Identity")?.ToString(), side.DirectoryObject);
        Assert.Equal(ExchangeWriteHarness.Bound(sent, "Trustee")?.ToString(), side.Grantee);

        // The Undetermined row names what the command was sent to and for - not the mailbox, which no Exchange Online
        // command of this side named.
        var cloud = Assert.Single(Record(result, Synced(), grant), r => r.GetProperty("action").GetString() == (grant ? "AddSendAs" : "RemoveSendAs"));

        Assert.Equal("Undetermined", cloud.GetProperty("result").GetString());
        Assert.Equal("Unknown", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.Equal(CloudObject.ToString("D"), cloud.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.Equal(CloudObject.ToString("D"), cloud.GetProperty(MailboxPermissionService.RecipientAuditKey).GetString());
        Assert.Equal(TrusteeGuid.ToString("D"), cloud.GetProperty(MailboxPermissionService.GranteeAuditKey).GetString());
        Assert.False(cloud.TryGetProperty("mutationAttempted", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineWriteAnsweredNothingChanged_IsRecordedAsSent_NamingTheRecipientAndTheGranteeTheCommandNamed(bool grant)
    {
        if (!grant)
            _h.SendAsEntries[OnPremEntry] = true;
        _h.Warnings[Write(grant, cloud: true)] = grant
            ? "The appropriate access control entry is already present on the object."
            : "Can't remove the access control entry on the object because the ACE isn't present.";
        var result = await Change(new Service(_h), grant, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        var side = Side(result, SendAsSide.ExchangeOnline);
        Assert.Equal(SendAsSideState.Unchanged, side.State);
        Assert.True(side.Attempted);
        var sent = Assert.Single(_h.CallsTo(Write(grant, cloud: true)));

        var cloud = Assert.Single(Record(result, Synced(), grant), r => r.GetProperty("action").GetString() == (grant ? "AddSendAs" : "RemoveSendAs"));

        Assert.Equal("Success", cloud.GetProperty("result").GetString());
        Assert.Equal("Unchanged", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.False(cloud.TryGetProperty("mutationAttempted", out _));
        Assert.Equal(ExchangeWriteHarness.Bound(sent, "Identity")?.ToString(), cloud.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.Equal(CloudObject.ToString("D"), cloud.GetProperty(MailboxPermissionService.RecipientAuditKey).GetString());
        Assert.Equal(ExchangeWriteHarness.Bound(sent, "Trustee")?.ToString(), cloud.GetProperty(MailboxPermissionService.GranteeAuditKey).GetString());
        Assert.Equal(TrusteeGuid.ToString("D"), cloud.GetProperty(MailboxPermissionService.GranteeAuditKey).GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremisesSideTheReadFoundAsAsked_IsRecordedAsNotAttempted_NamingNoObjectWritten(bool grant)
    {
        if (grant)
            _h.SendAsEntries[OnPremEntry] = true;
        else
            _h.SendAsEntries[ExoEntry] = true;
        var result = await Change(new Service(_h), grant, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Empty(_h.CallsTo(Write(grant, cloud: false)));
        Assert.False(Side(result, SendAsSide.OnPremises).Attempted);

        var onPrem = Assert.Single(Record(result, Synced(), grant), r => r.GetProperty("action").GetString() == (grant ? "OnPrem_AddSendAs" : "OnPrem_RemoveSendAs"));

        Assert.Equal("Unchanged", onPrem.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.False(onPrem.GetProperty("mutationAttempted").GetBoolean());
        Assert.False(onPrem.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _));
        Assert.False(onPrem.TryGetProperty(MailboxPermissionService.GranteeDirectoryAuditKey, out _));
    }

    [Fact]
    public async Task AMailboxThatIsNotSynced_HasNoSideRows()
    {
        _h.AddMailbox(Primary, Mailbox);
        var result = await Change(new Service(_h), grant: true, NotSynced(), sides: null);

        Assert.Empty(Record(result, NotSynced()));
        Assert.Equal("SendAs", MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant: true));
    }

    // ---- the validator binds both objects of the mailbox ---------------------------------------------------------------

    private const string OnPremBox = "onprembox@contoso.test";
    private static readonly Guid OnPremBoxGuid = Guid.Parse("2e2e2e2e-1111-4222-8333-444444444444");
    private static readonly Guid OnPremBoxCloudObject = Guid.Parse("4a4a4a4a-1111-4222-8333-444444444444");

    /// <summary>A real validator over the stand-in forest and Graph: Exchange Online names the mailbox as a synced mail user.</summary>
    private (PermissionValidator Validator, IIdentityResolver Resolver) ValidatorForAnOnPremisesMailbox(Guid? recipientGuid)
    {
        var resolver = ExchangeWriteHarness.ExchangeKnows("unrelated@contoso.test", "unrelated@contoso.test", Guid.NewGuid());
        var account = _h.Forest.AddUser("onprembox", upn: OnPremBox, mail: OnPremBox, proxies: [$"SMTP:{OnPremBox}"]);
        _h.GraphSids["ext-" + OnPremBox] = account.Sid;
        resolver.ResolveRecipientAsync(OnPremBox).Returns(new ResolvedRecipient(OnPremBox, "ext-" + OnPremBox, "MailUser", ExistsOnPrem: true,
            ExchangeGuid: OnPremBoxGuid, RecipientGuid: recipientGuid, RecipientTypeDetails: "MailUser"));
        var vip = _h.Forest.AddUser("vip", upn: "vip@contoso.test", mail: "vip@contoso.test", proxies: ["SMTP:vip@contoso.test"]);
        return (_h.ProtectedValidator(resolver, new ProtectedPrincipalConfig { Groups = [_h.Forest.AddGroup("VIP Staff", members: [vip]).Sid!] }), resolver);
    }

    [Fact]
    public async Task TheValidator_BindsTheMailboxToItsAccount_AndToTheRecipientThatStandsForItInExchangeOnline()
    {
        var (validator, _) = ValidatorForAnOnPremisesMailbox(OnPremBoxCloudObject);
        var full = (await validator.ValidateTargetMailboxAsync(OnPremBox, _h.Operator, "MailboxPermissions")).Mailbox!;
        Assert.True(full.Synced);
        Assert.Equal(OnPremBoxGuid, full.ExchangeGuid);

        var carried = await validator.BindMailboxOnBothSidesAsync(OnPremBox, full);
        var boundBySid = await validator.BindMailboxOnBothSidesAsync(OnPremBox, ExchangeWriteHarness.Validated(OnPremBoxGuid, directoryObjectGuid: null, synced: true));

        Assert.Null(carried.Problem);
        Assert.Equal(full.DirectoryObjectGuid, carried.DirectoryObjectGuid);
        Assert.Equal(OnPremBoxCloudObject, carried.ExchangeRecipient);
        Assert.Equal(full.DirectoryObjectGuid, boundBySid.DirectoryObjectGuid);
        Assert.Equal(OnPremBoxCloudObject, boundBySid.ExchangeRecipient);
    }

    [Fact]
    public async Task TheValidator_BindsNoCloudObject_WhenExchangeOnlineGivesNone_NowNamesAnotherMailbox_OrWasNotAsked()
    {
        var (nameless, _) = ValidatorForAnOnPremisesMailbox(recipientGuid: null);
        var checkedMailbox = ExchangeWriteHarness.Validated(OnPremBoxGuid, MailboxAccount, synced: true);

        var without = await nameless.BindMailboxOnBothSidesAsync(OnPremBox, checkedMailbox);
        var another = await nameless.BindMailboxOnBothSidesAsync(OnPremBox, ExchangeWriteHarness.Validated(AnotherMailbox, MailboxAccount, synced: true));
        var notSynced = await nameless.BindMailboxOnBothSidesAsync(OnPremBox, ExchangeWriteHarness.Validated(OnPremBoxGuid, synced: false));
        var none = await nameless.BindMailboxOnBothSidesAsync(OnPremBox, null);

        Assert.Null(without.ExchangeRecipient);
        Assert.Null(without.DirectoryObjectGuid);
        Assert.Equal($"Exchange Online gave no object GUID for '{OnPremBox}' to write the right on", without.Problem);
        Assert.Null(another.ExchangeRecipient);
        Assert.Equal($"Exchange Online no longer resolves '{OnPremBox}' to the mailbox that was checked", another.Problem);
        Assert.True(notSynced.CloudOnly);
        Assert.Null(notSynced.ExchangeRecipient);
        Assert.Equal($"no mailbox was validated for '{OnPremBox}'", none.Problem);
    }

    [Fact]
    public async Task TheValidator_AsksExchangeOnlineForTheCloudObject_EvenWhenTheCheckAlreadyBoundTheAccount_AndAnUnansweredAskBindsNothing()
    {
        var (validator, resolver) = ValidatorForAnOnPremisesMailbox(OnPremBoxCloudObject);
        resolver.ResolveRecipientAsync(OnPremBox).Returns(Task.FromException<ResolvedRecipient?>(new InvalidOperationException("the stand-in session is gone")));

        var bound = await validator.BindMailboxOnBothSidesAsync(OnPremBox, ExchangeWriteHarness.Validated(OnPremBoxGuid, MailboxAccount, synced: true));

        Assert.Null(bound.ExchangeRecipient);
        Assert.Null(bound.DirectoryObjectGuid);
        Assert.False(bound.CloudOnly);
        Assert.Equal($"Exchange Online could not be asked which mailbox '{OnPremBox}' is", bound.Problem);
    }

    // ---- a grantee Exchange Online does not hold: on-premises is all the right needs -----------------------------------

    private static OnPremGrantee OnPremOnlyGrantee => OnPremGrantee.OnPremOnly(GranteeAccount);

    private const string NotInExchangeOnline = "does not exist in Exchange Online, so nothing can send as this mailbox from there on their behalf";

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task AGranteeExchangeOnlineDoesNotHold_IsWrittenAndReadBackOnPremisesAlone_AndExchangeOnlineIsNotNeeded_NorCalled(bool grant, bool cloudObjectBound)
    {
        if (!grant)
            _h.SendAsEntries[OnPremEntry] = true;
        var service = new Service(_h);
        // The recipient that stands for the mailbox is not needed either: nothing is written on it.
        var sides = Bound(grantee: OnPremOnlyGrantee, mailbox: cloudObjectBound ? BoundMailbox : OnPremGrantee.Bound(MailboxAccount));

        var result = await Change(service, grant, Synced(), sides, user: TypedTrustee);

        Assert.True(result.Success, result.Message);
        Assert.Equal(["SendAs"], result.AppliedRights);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Empty(SentToExchangeOnline());
        Assert.Equal(0, _h.Connects);
        var remote = _h.CallsTo("Invoke-Command");
        Assert.Equal(grant
            ? [MailboxPermissionService.OnPremSendAsReadScript, MailboxPermissionService.OnPremSendAsGrantScript, MailboxPermissionService.OnPremSendAsReadScript]
            : new[] { MailboxPermissionService.OnPremSendAsReadScript, MailboxPermissionService.OnPremSendAsRevokeScript, MailboxPermissionService.OnPremSendAsReadScript },
            remote.Select(call => call["Script"]));
        Assert.All(remote, call =>
        {
            Assert.Equal(MailboxAccount, ExchangeWriteHarness.Argument(call, 0));
            Assert.Equal(GranteeAccount, ExchangeWriteHarness.Argument(call, 1));
        });
        Assert.Equal(grant, _h.SendAsEntries.ContainsKey(OnPremEntry));
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);
        var cloud = Side(result, SendAsSide.ExchangeOnline);
        Assert.Equal(SendAsSideState.NotNeeded, cloud.State);
        Assert.False(cloud.Attempted);
        Assert.Equal($"{TypedTrustee} {NotInExchangeOnline}", cloud.Reason);
        Assert.Equal(grant
            ? $"{TypedTrustee} has been granted SendAs on {Typed} (on-premises). Send As - on-premises: granted and confirmed; Exchange Online: not needed ({TypedTrustee} {NotInExchangeOnline}). {SendAsSide.WhatAConfirmedGrantRead}"
            : $"SendAs removed for {TypedTrustee} on {Typed} (on-premises). Send As - on-premises: removed and confirmed; Exchange Online: not needed ({TypedTrustee} {NotInExchangeOnline}).",
            result.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGranteeExchangeOnlineDoesNotHold_WhoseOnPremisesWriteFails_IsAFailedRight_WithNothingOwedInExchangeOnline(bool grant)
    {
        if (!grant)
            _h.SendAsEntries[OnPremEntry] = true;
        _h.Failures[Write(grant, cloud: false)] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");
        var email = Mail();

        var result = await Change(new Service(_h), grant, Synced(), Bound(grantee: OnPremOnlyGrantee));
        await MailboxPermissionService.NotifyHalfOwedAsync(email, result, ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, Trustee,
            grant, "INC100", NullLogger.Instance);

        Assert.False(result.Success);
        Assert.Empty(result.AppliedRights ?? []);
        Assert.Contains("Access is denied for the stand-in", result.Message, StringComparison.Ordinal);
        Assert.Empty(SentToExchangeOnline());
        Assert.Equal(SendAsSideState.Failed, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(SendAsSideState.NotNeeded, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Empty(Sent(email));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGranteeExchangeOnlineDoesNotHold_IsACompleteRight_RecordedPerSide_WithNoneOfTheHalfAppliedMails(bool grant)
    {
        if (!grant)
            _h.SendAsEntries[OnPremEntry] = true;
        var email = Mail();

        var result = await Change(new Service(_h), grant, Synced(), Bound(grantee: OnPremOnlyGrantee));
        await MailboxPermissionService.NotifyHalfOwedAsync(email, result, ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, Trustee,
            grant, "INC100", NullLogger.Instance);
        var rows = Record(result, Synced(), grant);

        // The right is among the applied ones, so the plain "granted" / "removed" mails are owed for it, and no other.
        Assert.Equal(["SendAs"], result.AppliedRights);
        Assert.Empty(Sent(email));

        var onPrem = Assert.Single(rows, r => r.GetProperty("action").GetString() == (grant ? "OnPrem_AddSendAs" : "OnPrem_RemoveSendAs"));
        Assert.Equal("Success", onPrem.GetProperty("result").GetString());
        Assert.Equal(GranteeAccount, onPrem.GetProperty(MailboxPermissionService.GranteeDirectoryAuditKey).GetString());
        var cloud = Assert.Single(rows, r => r.GetProperty("action").GetString() == (grant ? "AddSendAs" : "RemoveSendAs"));
        Assert.Equal("Success", cloud.GetProperty("result").GetString());
        Assert.Equal(SendAsSide.ExchangeOnline, cloud.GetProperty(MailboxPermissionService.SendAsSideAuditKey).GetString());
        Assert.Equal("NotNeeded", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.False(cloud.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal($"{Trustee} {NotInExchangeOnline}", cloud.GetProperty(MailboxPermissionService.SendAsSideNoteAuditKey).GetString());
        Assert.False(cloud.TryGetProperty(MailboxPermissionService.RecipientAuditKey, out _));
        Assert.False(cloud.TryGetProperty(MailboxPermissionService.GranteeAuditKey, out _));
    }

    [Fact]
    public async Task FullAccessWithIt_ForAGranteeExchangeOnlineDoesNotHold_NamesTheBoundAccount_AndBothRightsAreApplied()
    {
        var result = await Change(new Service(_h), grant: true, Synced(), Bound(grantee: OnPremOnlyGrantee), fullAccess: true, user: TypedTrustee);

        Assert.True(result.Success, result.Message);
        Assert.Equal(["FullAccess", "SendAs"], result.AppliedRights);
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-MailboxPermission")), "User")?.ToString());
        Assert.Empty(SentToExchangeOnline());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnACloudMailbox_AGranteeExchangeOnlineDoesNotHold_IsStillRefused_AsItWas(bool grant)
    {
        _h.AddMailbox(Primary, Mailbox);
        var service = new Service(_h);
        var sides = new SendAsOnPrem(OnPremOnlyGrantee);

        var result = grant
            ? await service.AddMailboxPermissionsAsync(Typed, Synced(), Trustee, fullAccess: false, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken, sides, WriteAuthorityStandIn.Allowing())
            : await service.RemoveMailboxPermissionsAsync(Typed, Synced(), Trustee, fullAccess: false, sendAs: true, TestContext.Current.CancellationToken, sides, WriteAuthorityStandIn.Allowing());

        Assert.False(result.Success);
        Assert.Equal(MailboxPermissionService.SendAsGranteeNotBound(Typed, $"Exchange Online gave no object GUID for '{Trustee}' to write the right for"), result.Message);
        Assert.Empty(_h.Calls);
    }

    // ---- "not in Exchange Online" is Exchange Online's own answer, never a read that could not be made --------------------

    private const string ServiceAccount = "svc-relay@contoso.test";
    private const string ServiceAccountSam = "svc-relay";

    /// <summary>
    /// A real validator over the stand-in forest and Graph. The forest holds an account kept out of directory sync;
    /// Exchange Online answers "no such recipient" for every name unless a test says otherwise.
    /// </summary>
    private (PermissionValidator Validator, IIdentityResolver Resolver, SelfGrantDirectoryStandIn.Entry Account) ValidatorWithAnAccountKeptOutOfSync()
    {
        var resolver = ExchangeWriteHarness.ExchangeKnows("unrelated@contoso.test", "unrelated@contoso.test", Guid.NewGuid());
        var account = _h.Forest.AddUser(ServiceAccountSam, upn: ServiceAccount, mail: ServiceAccount, proxies: [$"SMTP:{ServiceAccount}"]);
        var vip = _h.Forest.AddUser("vip", upn: "vip@contoso.test", mail: "vip@contoso.test", proxies: ["SMTP:vip@contoso.test"]);
        return (_h.ProtectedValidator(resolver, new ProtectedPrincipalConfig { Groups = [_h.Forest.AddGroup("VIP Staff", members: [vip]).Sid!] }), resolver, account);
    }

    private static ResolvedRecipient InExchangeOnline(Guid recipientGuid, bool synced = true) =>
        new(ServiceAccount, "ext-" + ServiceAccount, "MailUser", ExistsOnPrem: synced, RecipientGuid: recipientGuid, RecipientTypeDetails: "MailUser");

    [Theory]
    [InlineData(ServiceAccount)]
    [InlineData(ServiceAccountSam)]
    public async Task AnAccountExchangeOnlineAnswersNoSuchRecipientFor_UnderEveryNameItHas_IsBoundOnPremisesOnly(string typed)
    {
        var (validator, resolver, account) = ValidatorWithAnAccountKeptOutOfSync();

        var grantee = await validator.BindGranteeOnBothSidesAsync(typed);

        Assert.Null(grantee.Problem);
        Assert.True(grantee.NotInExchangeOnline);
        Assert.False(grantee.CloudOnly);
        Assert.Null(grantee.ExchangeRecipient);
        Assert.Equal(account.Guid, Guid.Parse(grantee.DirectoryObjectGuid!));
        // Exchange Online was asked under the name typed and under the account's own names, not the typed one alone.
        await resolver.Received().ResolveRecipientAsync(ServiceAccount);
        await resolver.Received().ResolveRecipientAsync(ServiceAccountSam);

        // The binding slice 1 uses is as it was: no recipient, nothing bound.
        var cloudPath = await validator.BindGranteeOnPremAsync(typed);
        Assert.False(cloudPath.NotInExchangeOnline);
        Assert.Null(cloudPath.DirectoryObjectGuid);
        Assert.Equal($"Exchange Online holds no recipient for '{typed}'", cloudPath.Problem);
    }

    [Theory]
    [InlineData(ServiceAccount, ServiceAccount, "Exchange Online could not be asked who 'svc-relay@contoso.test' is")]
    [InlineData(ServiceAccountSam, ServiceAccountSam, "Exchange Online could not be asked who 'svc-relay' is")]
    [InlineData(ServiceAccountSam, ServiceAccount, "Exchange Online could not be asked whether it holds 'svc-relay' as 'svc-relay@contoso.test'")]
    [InlineData(ServiceAccount, ServiceAccountSam, "Exchange Online could not be asked whether it holds 'svc-relay@contoso.test' as 'svc-relay'")]
    public async Task AnExchangeOnlineThatCouldNotBeAsked_UnderAnyOfTheNames_BindsNothing_AndIsNeverReadAsNotThere(string typed, string unreadable, string problem)
    {
        var (validator, resolver, _) = ValidatorWithAnAccountKeptOutOfSync();
        resolver.ResolveRecipientAsync(unreadable).Returns(Task.FromException<ResolvedRecipient?>(new TimeoutException("the stand-in session timed out")));

        var grantee = await validator.BindGranteeOnBothSidesAsync(typed);

        Assert.False(grantee.NotInExchangeOnline);
        Assert.False(grantee.CloudOnly);
        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Null(grantee.ExchangeRecipient);
        Assert.Equal(problem, grantee.Problem);

        // And the change is refused with that reason, before anything is asked of either side or written.
        var service = new Service(_h);
        foreach (var grant in new[] { true, false })
        {
            var result = await Change(service, grant, Synced(), Bound(grantee: grantee), user: typed);
            Assert.False(result.Success);
            Assert.Equal($"Refused: '{Typed}' is directory-synced, so Send As has to be written in Exchange Online as well, and {problem}. Nothing was written.", result.Message);
        }
        Assert.Empty(_h.Calls);
        Assert.Equal(0, service.CredentialRequests);
    }

    [Fact]
    public async Task AnOnPremisesDirectoryThatCouldNotBeRead_BindsNothing_AndIsNeverReadAsNotThere()
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.WithholdDirectoryReadCredential("errored");

        var grantee = await validator.BindGranteeOnBothSidesAsync(ServiceAccount);

        Assert.False(grantee.NotInExchangeOnline);
        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal($"Exchange Online holds no recipient for '{ServiceAccount}', and its on-premises account could not be read", grantee.Problem);
    }

    [Fact]
    public async Task ANameNeitherSideHolds_BindsNothing()
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();

        var grantee = await validator.BindGranteeOnBothSidesAsync("ghost@contoso.test");

        Assert.False(grantee.NotInExchangeOnline);
        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal("neither Exchange Online nor the on-premises directory holds 'ghost@contoso.test'", grantee.Problem);
    }

    // ---- the on-premises grantee is any object a right can name, anywhere in the forest --------------------------------

    private const string RelayGroup = "Relay Senders";
    private const string RelayGroupAddress = "relay-senders@contoso.test";
    private const string FarAccount = "svc-far@fabrikam.test";
    private const string FarAccountSam = "svc-far";

    private (SelfGrantDirectoryStandIn.Entry Group, SelfGrantDirectoryStandIn.Entry Far) AGroupAndAnAccountInAnotherDomain() =>
        (_h.Forest.AddGroup(RelayGroup, mail: RelayGroupAddress),
         _h.Forest.AddUser(FarAccountSam, upn: FarAccount, mail: FarAccount, domainDn: SelfGrantDirectoryStandIn.OtherDomainDn,
             domainSid: SelfGrantDirectoryStandIn.OtherDomainSid));

    [Theory]
    [InlineData(RelayGroup, true)]
    [InlineData(RelayGroupAddress, true)]
    [InlineData(FarAccount, false)]
    [InlineData(FarAccountSam, false)]
    public async Task AGroup_OrAnAccountInAnotherDomain_ThatExchangeOnlineDoesNotHold_IsBoundOnPremisesOnly_FromTheForestsOwnCatalog(string typed, bool group)
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        var (relay, far) = AGroupAndAnAccountInAnotherDomain();

        var grantee = await validator.BindGranteeOnBothSidesAsync(typed);

        Assert.Null(grantee.Problem);
        Assert.True(grantee.NotInExchangeOnline);
        Assert.Null(grantee.ExchangeRecipient);
        Assert.Equal((group ? relay : far).Guid, Guid.Parse(grantee.DirectoryObjectGuid!));

        // One read of any class of object, by the names a grantee can be typed under, at the catalog the host's own
        // forest reports - never a user-only read of one domain.
        Assert.Contains("Get-ADForest", _h.Forest.Calls.Cast<string>());
        Assert.Equal($"Get-ADObject {SelfGrantDirectoryStandIn.GlobalCatalogEndpoint} {SelfGrantDirectory.GranteeFilter(typed, null)}",
            Assert.Single(_h.Forest.Searches));
        Assert.Equal($"(|(userPrincipalName={typed})(mail={typed})(proxyAddresses=smtp:{typed})(mailNickname={typed})(sAMAccountName={typed})(name={typed}))",
            SelfGrantDirectory.GranteeFilter(typed, null));
        Assert.Empty(_h.Forest.Errors);
    }

    // ---- the forms a grantee can be typed in: each binds one object, or the change is refused ---------------------------

    private const string FormsUpn = "svc-forms@fabrikam.test";
    private const string FormsDn = "CN=Forms Service,OU=Staff," + SelfGrantDirectoryStandIn.OtherDomainDn;

    /// <summary>An account of the other domain whose every name differs, so each form is matched by its own attribute.</summary>
    private SelfGrantDirectoryStandIn.Entry AnAccountWithEveryName() => _h.Forest.Add(new SelfGrantDirectoryStandIn.Entry
    {
        Dn = FormsDn,
        Class = "user",
        Upn = FormsUpn,
        Mail = "forms.primary@fabrikam.test",
        Sam = "svc-forms",
        Nickname = "formsalias",
        DisplayName = "Forms Display Name",
        Sid = $"{SelfGrantDirectoryStandIn.OtherDomainSid}-7001",
        PrimaryGroupId = SelfGrantDirectoryStandIn.DomainUsersRid,
        Proxies = ["SMTP:forms.primary@fabrikam.test", "smtp:forms.second@fabrikam.test"],
    });

    [Theory]
    [InlineData(FormsUpn)]
    [InlineData("forms.primary@fabrikam.test")]
    [InlineData("forms.second@fabrikam.test")]
    [InlineData("formsalias")]
    [InlineData("svc-forms")]
    [InlineData("Forms Service")]
    [InlineData(FormsDn)]
    [InlineData(@"FABRIKAM\svc-forms")]
    [InlineData(@"fabrikam.test\svc-forms")]
    [InlineData(@"fabrikam\SVC-FORMS")]
    public async Task EveryFormAGranteeCanBeTypedIn_BindsTheOneObjectItNames(string typed)
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.Forest.AddDomainCrossRefs();
        var account = AnAccountWithEveryName();

        var grantee = await validator.BindGranteeOnBothSidesAsync(typed);

        Assert.Null(grantee.Problem);
        Assert.True(grantee.NotInExchangeOnline);
        Assert.Equal(account.Guid, Guid.Parse(grantee.DirectoryObjectGuid!));
        Assert.Empty(_h.Forest.Errors);
        // The forest's domains are asked for only by a name that carries one.
        Assert.Equal(typed.Contains('\\') && !typed.Contains('='), _h.Forest.Calls.Cast<string>().Contains("Get-ADRootDSE"));
    }

    [Fact]
    public async Task ADomainQualifiedName_BindsTheAccountOfThatDomain_WhereTheBareNameIsAmbiguous()
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.Forest.AddDomainCrossRefs();
        var here = _h.Forest.AddUser("twin", upn: "twin@contoso.test");
        var there = _h.Forest.AddUser("twin", upn: "twin@fabrikam.test", domainDn: SelfGrantDirectoryStandIn.OtherDomainDn,
            domainSid: SelfGrantDirectoryStandIn.OtherDomainSid);

        Assert.Equal(here.Guid, Guid.Parse((await validator.BindGranteeOnBothSidesAsync($@"{SelfGrantDirectoryStandIn.NetBiosName}\twin")).DirectoryObjectGuid!));
        Assert.Equal(there.Guid, Guid.Parse((await validator.BindGranteeOnBothSidesAsync($@"{SelfGrantDirectoryStandIn.OtherNetBiosName}\twin")).DirectoryObjectGuid!));

        var bare = await validator.BindGranteeOnBothSidesAsync("twin");
        Assert.Null(bare.DirectoryObjectGuid);
        Assert.Equal("Exchange Online holds no recipient for 'twin', and the name matches more than one on-premises object", bare.Problem);
    }

    [Theory]
    [InlineData(@"NOSUCHDOMAIN\twin", "neither Exchange Online nor the on-premises directory holds 'NOSUCHDOMAIN\\twin'")]
    [InlineData("Forms Display Name", "neither Exchange Online nor the on-premises directory holds 'Forms Display Name'")]
    [InlineData("*", "neither Exchange Online nor the on-premises directory holds '*'")]
    [InlineData("svc-forms)(objectClass=*", "neither Exchange Online nor the on-premises directory holds 'svc-forms)(objectClass=*'")]
    public async Task ANameThatNamesNoObject_BindsNothing_ADomainTheForestDoesNotHold_ADisplayName_AndFilterCharactersTakenLiterally(string typed, string problem)
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.Forest.AddDomainCrossRefs();
        AnAccountWithEveryName();
        _h.Forest.AddUser("twin", upn: "twin@contoso.test");

        var grantee = await validator.BindGranteeOnBothSidesAsync(typed);

        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.False(grantee.NotInExchangeOnline);
        Assert.Equal(problem, grantee.Problem);
        Assert.Empty(_h.Forest.Errors); // the filter was read as sent: nothing typed became a wildcard or a clause
    }

    [Fact]
    public async Task AForestWhoseDomainsCannotBeRead_IsADomainQualifiedNameThatCouldNotBeRead_NeverOneBoundByItsNameHalf()
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.Forest.AddDomainCrossRefs();
        _h.Forest.AddUser("twin", upn: "twin@contoso.test");
        _h.Forest.Failures["Get-ADRootDSE"] = "The server is not operational.";

        var grantee = await validator.BindGranteeOnBothSidesAsync($@"{SelfGrantDirectoryStandIn.NetBiosName}\twin");

        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal(@"Exchange Online holds no recipient for 'CONTOSO\twin', and its on-premises account could not be read", grantee.Problem);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGroupExchangeOnlineDoesNotHold_IsWrittenOnPremises_ByTheObjectGuidItWasBoundTo(bool grant)
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        var (relay, _) = AGroupAndAnAccountInAnotherDomain();
        var bound = await validator.BindGranteeOnBothSidesAsync(RelayGroup);
        var entry = $"AD|{_mailboxOnPrem}|{bound.DirectoryObjectGuid}";
        if (!grant)
            _h.SendAsEntries[entry] = true;

        var result = await Change(new Service(_h), grant, Synced(), Bound(grantee: bound), user: RelayGroup);

        Assert.True(result.Success, result.Message);
        Assert.Equal(relay.Guid, Guid.Parse(ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo(Write(grant, cloud: false))), "User")!.ToString()!));
        Assert.Equal(grant, _h.SendAsEntries.ContainsKey(entry));
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(SendAsSideState.NotNeeded, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Empty(SentToExchangeOnline());
    }

    [Fact]
    public async Task ANameTwoObjectsInTheForestCarry_BindsNothing_AndTheChangeIsRefused_WithNothingWritten()
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.Forest.AddUser("shared-name", upn: "shared-name@contoso.test");
        _h.Forest.AddGroup("shared-name", domainDn: SelfGrantDirectoryStandIn.OtherDomainDn, domainSid: SelfGrantDirectoryStandIn.OtherDomainSid);

        var grantee = await validator.BindGranteeOnBothSidesAsync("shared-name");

        Assert.False(grantee.NotInExchangeOnline);
        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal("Exchange Online holds no recipient for 'shared-name', and the name matches more than one on-premises object", grantee.Problem);

        var service = new Service(_h);
        foreach (var grant in new[] { true, false })
        {
            var result = await Change(service, grant, Synced(), Bound(grantee: grantee), user: "shared-name");
            Assert.False(result.Success);
            Assert.Equal($"Refused: '{Typed}' is directory-synced, so Send As has to be written in Exchange Online as well, and {grantee.Problem}. Nothing was written.", result.Message);
        }
        Assert.Empty(_h.Calls);
        Assert.Equal(0, service.CredentialRequests);
    }

    // ---- the grantee of Full Access alone is bound by the forest lookup, and by nothing else -------------------------------

    [Theory]
    [InlineData(ServiceAccount)]
    [InlineData(ServiceAccountSam)]
    [InlineData(RelayGroup)]
    [InlineData(FarAccount)]
    public async Task TheGranteeOfFullAccessAlone_IsBoundToTheOneForestObjectItNames_AndNeitherExchangeOnlineNorGraphIsAsked(string typed)
    {
        var (validator, resolver, account) = ValidatorWithAnAccountKeptOutOfSync();
        var (group, far) = AGroupAndAnAccountInAnotherDomain();
        var named = typed switch { RelayGroup => group, FarAccount => far, _ => account };
        resolver.ClearReceivedCalls();

        var grantee = await validator.BindGranteeInForestAsync(typed);

        Assert.Null(grantee.Problem);
        Assert.Equal(named.Guid, Guid.Parse(grantee.DirectoryObjectGuid!));
        Assert.False(grantee.CloudOnly);
        Assert.False(grantee.NotInExchangeOnline);
        Assert.Null(grantee.ExchangeRecipient);

        // Nothing of such a change is written in Exchange Online, so it waits on no answer from there.
        Assert.Empty(resolver.ReceivedCalls());
        Assert.Equal(0, _h.GraphSidReads);
        Assert.Empty(_h.GraphSidSearches);
        Assert.Empty(_h.Forest.Errors);
    }

    [Fact]
    public async Task TheGranteeOfFullAccessAlone_ThatTheForestDoesNotHold_HoldsTwice_OrCouldNotBeRead_BindsNothing_AndSaysWhichItWas()
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.Forest.AddUser("shared-name", upn: "shared-name@contoso.test");
        _h.Forest.AddGroup("shared-name", domainDn: SelfGrantDirectoryStandIn.OtherDomainDn, domainSid: SelfGrantDirectoryStandIn.OtherDomainSid);

        var none = await validator.BindGranteeInForestAsync("ghost@contoso.test");
        var several = await validator.BindGranteeInForestAsync("shared-name");
        _h.Forest.Failures["Get-ADObject"] = "The server is not operational.";
        var notRead = await validator.BindGranteeInForestAsync(ServiceAccount);

        Assert.Equal("no account or group of this forest is named 'ghost@contoso.test'", none.Problem);
        Assert.Equal("'shared-name' names more than one object in the on-premises directory", several.Problem);
        Assert.Equal($"the on-premises account of '{ServiceAccount}' could not be read", notRead.Problem); // never "no such account"
        Assert.All(new[] { none, several, notRead }, unbound =>
        {
            Assert.Null(unbound.DirectoryObjectGuid);
            Assert.False(unbound.CloudOnly);
            Assert.False(unbound.NotInExchangeOnline);
        });
    }

    // ---- a name the forest resolves to a listed Windows principal it does not spell selects nothing --------------------------

    private static string SelectedAWindowsPrincipal(string typed, string sid, string fullName) =>
        $"'{typed}' resolved to the Windows principal {fullName} ({sid}), not to an account, and a name that does not spell such a "
        + $"principal never selects one: to name it deliberately, type its SID ({sid}) or its full name ({fullName})";

    [Theory]
    [InlineData("Users", 545, @"BUILTIN\Users")]
    [InlineData("Administrators", 544, @"BUILTIN\Administrators")]
    public async Task ANameTheForestResolvesToAListedWindowsPrincipal_BindsNothing_OnEitherBinder_AndSaysWhatItResolvedTo(string typed, int rid, string fullName)
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.Forest.AddGroup(typed, domainSid: "S-1-5-32", rid: rid); // the built-in group itself, as the directory holds it

        var inTheForest = await validator.BindGranteeInForestAsync(typed);
        var onBothSides = await validator.BindGranteeOnBothSidesAsync(typed);

        Assert.All(new[] { inTheForest, onBothSides }, grantee =>
        {
            Assert.Null(grantee.DirectoryObjectGuid);
            Assert.True(grantee.SelectedAWindowsPrincipal);
            Assert.Equal(SelectedAWindowsPrincipal(typed, $"S-1-5-32-{rid}", fullName), grantee.Problem);
        });
    }

    [Fact]
    public async Task ARecipientWhoseOnPremisesSidIsAListedWindowsPrincipal_BindsNothing_ThroughExchangeOnline()
    {
        var (validator, resolver, _) = ValidatorWithAnAccountKeptOutOfSync();
        var builtIn = _h.Forest.AddGroup("Users", domainSid: "S-1-5-32", rid: 545);
        _h.GraphGroupSids["ext-users"] = builtIn.Sid;
        resolver.ResolveRecipientAsync("Users").Returns(new ResolvedRecipient("users@contoso.test", "ext-users", "MailUniversalSecurityGroup",
            ExistsOnPrem: true, RecipientGuid: Guid.NewGuid(), RecipientTypeDetails: "MailUniversalSecurityGroup"));

        var grantee = await validator.BindGranteeOnPremAsync("Users");

        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal(@"the on-premises group of 'Users' could not be identified: the SID Microsoft Graph reports for it is the Windows principal BUILTIN\Users's (S-1-5-32-545), which is no account",
            grantee.Problem);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremisesChange_ForANameThatResolvesToAListedWindowsPrincipal_IsRefusedBeforeAnythingIsSent_AndAnOrdinaryGroupCarryingTheNameIsWritten(bool builtIn)
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        var group = builtIn ? _h.Forest.AddGroup("Users", domainSid: "S-1-5-32", rid: 545) : _h.Forest.AddGroup("Users"); // the same word, a domain SID
        var service = new Service(_h);

        var result = await FullAccessAlone(service, grant: true, NotSynced(), await validator.BindGranteeInForestAsync("Users"), user: "Users");

        if (builtIn)
        {
            Assert.False(result.Success);
            Assert.Equal($"Refused: '{Typed}' lives on-premises, where Full Access can be written only for a grantee's on-premises account, and "
                + SelectedAWindowsPrincipal("Users", "S-1-5-32-545", @"BUILTIN\Users") + ". Nothing was written.", result.Message);
            Assert.Equal(ExchangeServiceBase.IdentityBindingRefusalStep, result.RefusedBeforeWrite);
            Assert.Empty(_h.Calls);
            Assert.Equal(0, service.CredentialRequests);
        }
        else
        {
            Assert.True(result.Success, result.Message);
            Assert.Equal(group.Guid, Guid.Parse(ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-MailboxPermission")), "User")!.ToString()!));
        }
    }

    [Fact]
    public async Task ACsvRow_ForANameThatResolvesToAListedWindowsPrincipal_IsRefused_WithNothingSent_AndTheNextRowStillRuns()
    {
        var (validator, _, onPremEntry) = await CsvWorld();
        var granteeAccount = Guid.Parse(onPremEntry.Split('|')[2]);
        _h.Forest.AddGroup("Administrators", domainSid: "S-1-5-32", rid: 544);
        var service = new Service(_h);

        var bulk = await RunCsv(service, validator, Mail(), isAdd: true,
            MailboxCsv($"{OnPremBox},Administrators,True,False,False", $"{OnPremBox},{SyncedGrantee},True,False,False"), Held);

        Assert.Equal(["FAILED", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        // Prevent Self-Grant is on in this world: its check refuses the row first, in the binding's own words.
        Assert.Equal("Refused: " + SelectedAWindowsPrincipal("Administrators", "S-1-5-32-544", @"BUILTIN\Administrators") + ". Nothing was written.",
            bulk.Entries[0].Message);
        var write = Assert.Single(_h.CallsTo("Add-MailboxPermission"));
        Assert.Equal(granteeAccount, Guid.Parse(ExchangeWriteHarness.Bound(write, "User")!.ToString()!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACloudChange_ForARecipientWhoseSidIsAListedWindowsPrincipal_IsRefusedBeforeTheWrite_AndAnOrdinaryRecipientIsWritten(bool builtIn)
    {
        var cloudBox = Guid.Parse("4e4e4e4e-1111-4222-8333-444444444444");
        var users = Guid.Parse("3f3f3f3f-1111-4222-8333-444444444444");
        _h.AddMailbox("cloudbox@contoso.test", cloudBox);
        _h.AddRecipient("users@contoso.test", users, aliases: "Users");
        ((Hashtable)_h.Mailboxes["Users"]!)["Sid"] = builtIn ? "S-1-5-32-545" : "S-1-5-21-1111111111-2222222222-3333333333-4545";
        var service = new Service(_h);

        var result = await service.AddMailboxPermissionsAsync("cloudbox@contoso.test", ExchangeWriteHarness.Validated(cloudBox), "Users",
            fullAccess: true, sendAs: false, autoMapping: true, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.Equal(!builtIn, result.Success);
        if (builtIn)
        {
            Assert.Equal("Refused: " + SelectedAWindowsPrincipal("Users", "S-1-5-32-545", @"BUILTIN\Users") + ". Nothing was written.", result.Message);
            Assert.Equal(ExchangeServiceBase.IdentityBindingRefusalStep, result.RefusedBeforeWrite);
            Assert.Empty(_h.CallsTo("Add-MailboxPermission"));
        }
        else
        {
            Assert.Equal(users.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-MailboxPermission")), "User")?.ToString());
        }
    }

    [Theory]
    [InlineData(@"NT AUTHORITY\Authenticated Users", true)]
    [InlineData("S-1-5-11", true)]
    [InlineData(@"NT AUTHORITY\Authenticated Users", false)]
    public async Task ACloudChange_TypedAsAListedWindowsPrincipal_IsRefusedBeforeAnythingIsAsked_EvenWhereARecipientAnswersTheText(string typed, bool grant)
    {
        var cloudBox = Guid.Parse("4e4e4e4e-1111-4222-8333-444444444444");
        _h.AddMailbox("cloudbox@contoso.test", cloudBox);
        _h.AddRecipient("lookalike@contoso.test", Guid.Parse("3f3f3f3f-1111-4222-8333-555555555555"), aliases: typed);
        var service = new Service(_h);

        var result = grant
            ? await service.AddMailboxPermissionsAsync("cloudbox@contoso.test", ExchangeWriteHarness.Validated(cloudBox), typed,
                fullAccess: true, sendAs: false, autoMapping: true, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing())
            : await service.RemoveMailboxPermissionsAsync("cloudbox@contoso.test", ExchangeWriteHarness.Validated(cloudBox), typed,
                fullAccess: true, sendAs: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.False(result.Success);
        Assert.Equal($"Refused: '{typed}' names the Windows principal NT AUTHORITY\\Authenticated Users (S-1-5-11), and Exchange Online holds no "
            + "recipient for one: one can be named only on a mailbox that lives on-premises. Nothing was written.", result.Message);
        Assert.Equal(ExchangeServiceBase.IdentityBindingRefusalStep, result.RefusedBeforeWrite);
        Assert.Null(result.WrittenGrantee);
        Assert.Empty(_h.CallsTo("Get-Recipient"));
        Assert.Empty(_h.CallsTo(grant ? "Add-MailboxPermission" : "Remove-MailboxPermission"));
    }

    [Fact]
    public async Task TheGranteeOfFullAccessAlone_IsNotBound_WhileTheDirectoryReadCredentialCannotBeHad()
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.WithholdDirectoryReadCredential("errored");

        var grantee = await validator.BindGranteeInForestAsync(ServiceAccount);

        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal($"the on-premises account of '{ServiceAccount}' could not be read", grantee.Problem);
    }

    [Fact]
    public async Task TheGranteeOfFullAccessAlone_IsNotBound_WhileNoDirectoryReadCredentialIsConfigured_AndTheRefusalSaysWhereToSetIt()
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.WithholdDirectoryReadCredential("absent");

        var grantee = await validator.BindGranteeInForestAsync(ServiceAccount);

        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal($"the on-premises account of '{ServiceAccount}' could not be read: {PermissionValidator.DirectoryReadCredentialNotConfigured}", grantee.Problem);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACsvRowOfFullAccessAlone_ForASyncedOnPremisesMailbox_IsWrittenForTheGranteesBoundAccount_AndOneThatBindsNoOneAccountIsRefused_TheNextRowStillRunning(bool isAdd)
    {
        var (validator, _, onPremEntry) = await CsvWorld();
        var granteeAccount = Guid.Parse(onPremEntry.Split('|')[2]);
        _h.Forest.AddUser("twin", upn: "twin@contoso.test");
        _h.Forest.AddGroup("twin");
        var service = new Service(_h);

        var bulk = await RunCsv(service, validator, Mail(), isAdd,
            MailboxCsv($"{OnPremBox},twin,True,False,False", $"{OnPremBox},{SyncedGrantee},True,False,False"), Held);

        // The name two forest objects carry is refused in the combined refusal's words, with nothing sent; the row after
        // it is written, on-premises alone, for the one account its name finds.
        Assert.Equal(["FAILED", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal($"Refused: '{OnPremBox}' lives on-premises, where Full Access can be written only for a grantee's on-premises account, and "
            + "'twin' names more than one object in the on-premises directory. Nothing was written."
            + (isAdd ? "" : " " + ExchangeServiceBase.RemovalBySidHint), bulk.Entries[0].Message);
        var write = Assert.Single(_h.CallsTo(isAdd ? "Add-MailboxPermission" : "Remove-MailboxPermission"));
        Assert.Equal(OnPremBoxGuid.ToString("D"), ExchangeWriteHarness.Bound(write, "Identity")?.ToString());
        Assert.Equal(granteeAccount, Guid.Parse(ExchangeWriteHarness.Bound(write, "User")!.ToString()!));
        Assert.DoesNotContain(_h.Calls.Cast<Hashtable>(), call => new[] { "Trustee", "User" }
            .Any(parameter => ExchangeWriteHarness.Bound(call, parameter)?.ToString() is "twin" or SyncedGrantee));
        Assert.Empty(SentToExchangeOnline());
        Assert.Single(OnPremScripts());

        var verb = isAdd ? "Add" : "Remove";
        var rows = RowsOf($"Bulk{verb}_OnPrem_FullAccess");
        Assert.Equal(["Failed", "Success"], rows.Select(row => row.GetProperty("result").GetString()));
        Assert.Equal(bulk.Entries[0].Message, rows[0].GetProperty("error").GetString());
        Assert.Equal("twin", rows[0].GetProperty("affectedUser").GetString());
    }

    [Fact]
    public async Task AForestLookupThatFails_IsAnAccountThatCouldNotBeRead_NeverOneThatIsNotThere()
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        AGroupAndAnAccountInAnotherDomain();
        _h.Forest.Failures["Get-ADObject"] = "The server is not operational.";

        var grantee = await validator.BindGranteeOnBothSidesAsync(RelayGroup);

        Assert.False(grantee.NotInExchangeOnline);
        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal($"Exchange Online holds no recipient for '{RelayGroup}', and its on-premises account could not be read", grantee.Problem);
    }

    [Fact]
    public async Task AnObjectWithNoSid_IsNotOneARightCanName_AndIsNotBound()
    {
        var (validator, _, _) = ValidatorWithAnAccountKeptOutOfSync();
        _h.Forest.Add(new SelfGrantDirectoryStandIn.Entry
        {
            Dn = $"CN=vendor,OU=Contacts,{SelfGrantDirectoryStandIn.DomainDn}",
            Class = "contact",
            Mail = "vendor@partner.test",
        });

        var grantee = await validator.BindGranteeOnBothSidesAsync("vendor@partner.test");

        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal("neither Exchange Online nor the on-premises directory holds 'vendor@partner.test'", grantee.Problem);
    }

    [Fact]
    public async Task AnAccountExchangeOnlineHoldsUnderAnotherOfItsNames_IsBoundOnBothSides_WhenItIsSyncedFromThatAccount()
    {
        var (validator, resolver, account) = ValidatorWithAnAccountKeptOutOfSync();
        var recipientGuid = Guid.NewGuid();
        resolver.ResolveRecipientAsync(ServiceAccount).Returns(InExchangeOnline(recipientGuid));
        _h.GraphSids["ext-" + ServiceAccount] = account.Sid;

        var grantee = await validator.BindGranteeOnBothSidesAsync(ServiceAccountSam);

        Assert.Null(grantee.Problem);
        Assert.False(grantee.NotInExchangeOnline);
        Assert.Equal(account.Guid, Guid.Parse(grantee.DirectoryObjectGuid!));
        Assert.Equal(recipientGuid, grantee.ExchangeRecipient);
    }

    [Theory]
    [InlineData("another account")]
    [InlineData("cloud-only")]
    [InlineData("no object GUID")]
    public async Task ARecipientUnderOneOfTheAccountsNames_ThatIsNotShownToBeThatAccount_BindsNothing_AndIsNeverReadAsNotThere(string what)
    {
        var (validator, resolver, _) = ValidatorWithAnAccountKeptOutOfSync();
        switch (what)
        {
            case "another account":
                resolver.ResolveRecipientAsync(ServiceAccount).Returns(InExchangeOnline(Guid.NewGuid()));
                _h.GraphSids["ext-" + ServiceAccount] = _h.Forest.AddUser("someone-else").Sid;
                break;
            case "cloud-only":
                resolver.ResolveRecipientAsync(ServiceAccount).Returns(InExchangeOnline(Guid.NewGuid(), synced: false));
                break;
            default:
                resolver.ResolveRecipientAsync(ServiceAccount).Returns(new ResolvedRecipient(ServiceAccount, "ext-" + ServiceAccount, "MailUser", ExistsOnPrem: true));
                break;
        }

        var grantee = await validator.BindGranteeOnBothSidesAsync(ServiceAccountSam);

        Assert.False(grantee.NotInExchangeOnline);
        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Null(grantee.ExchangeRecipient);
        Assert.Contains(what == "no object GUID" ? "Exchange Online gave no object GUID for" : "could not be shown to be that account", grantee.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGranteeExchangeOnlineHoldsUnderTheNameTyped_IsBoundAsItWas()
    {
        var (validator, resolver, account) = ValidatorWithAnAccountKeptOutOfSync();
        var recipientGuid = Guid.NewGuid();
        resolver.ResolveRecipientAsync(ServiceAccount).Returns(InExchangeOnline(recipientGuid));
        _h.GraphSids["ext-" + ServiceAccount] = account.Sid;

        var both = await validator.BindGranteeOnBothSidesAsync(ServiceAccount);
        var asItWas = await validator.BindGranteeOnPremAsync(ServiceAccount);

        Assert.Equal(asItWas, both);
        Assert.False(both.NotInExchangeOnline);
        Assert.Equal(account.Guid, Guid.Parse(both.DirectoryObjectGuid!));
        Assert.Equal(recipientGuid, both.ExchangeRecipient);
    }

    [Fact]
    public async Task ATargetExchangeOnlineAnswersWithSeveralRecipients_IsRefusedByTheProtectionCheck_AsAmbiguous_NotAsUnavailable()
    {
        var (validator, resolver, _) = ValidatorWithAnAccountKeptOutOfSync();
        resolver.ResolveRecipientAsync("shared-name").Returns(Task.FromException<ResolvedRecipient?>(new AmbiguousRecipientException("shared-name", 2)));

        var result = await validator.ValidateTargetMailboxAsync("shared-name", _h.Operator, "MailboxPermissions");

        Assert.Equal("Access denied: This identity is ambiguous - it matches multiple directory objects. Contact your administrator.", result.Error);
        Assert.Null(result.Mailbox);
    }

    // ---- "not in Exchange Online" is asked by the account's own SID, never concluded from its names -----------------------

    private const string DirectoryObject = "ext-renamed-in-the-cloud";

    /// <summary>A recipient Exchange Online holds for the account under names the on-premises directory does not carry.</summary>
    private static ResolvedRecipient HeldUnderOtherNames(Guid recipientGuid, bool synced = true) =>
        new("relay.renamed@cloud.test", DirectoryObject, "MailUser", ExistsOnPrem: synced, RecipientGuid: recipientGuid, RecipientTypeDetails: "MailUser");

    [Theory]
    [InlineData(ServiceAccount)]
    [InlineData(ServiceAccountSam)]
    public async Task AnAccountExchangeOnlineHoldsUnderNamesTheDirectoryDoesNotCarry_IsFoundByItsOwnSid_AndBoundOnBothSides(string typed)
    {
        var (validator, resolver, account) = ValidatorWithAnAccountKeptOutOfSync();
        var recipientGuid = Guid.NewGuid();
        _h.GraphSids[DirectoryObject] = account.Sid;
        resolver.ResolveRecipientByDirectoryObjectIdAsync(DirectoryObject).Returns(HeldUnderOtherNames(recipientGuid));

        var grantee = await validator.BindGranteeOnBothSidesAsync(typed);

        // Every name answered "no such recipient", and the Exchange Online side is still owed: it is not skipped.
        await resolver.Received().ResolveRecipientAsync(ServiceAccount);
        await resolver.Received().ResolveRecipientAsync(ServiceAccountSam);
        Assert.Null(grantee.Problem);
        Assert.False(grantee.NotInExchangeOnline);
        Assert.Equal(account.Guid, Guid.Parse(grantee.DirectoryObjectGuid!));
        Assert.Equal(recipientGuid, grantee.ExchangeRecipient);
        Assert.Equal([account.Sid!], _h.GraphSidSearches);
        await resolver.Received(1).ResolveRecipientByDirectoryObjectIdAsync(DirectoryObject);
    }

    [Fact]
    public async Task AnAccountWhoseDirectoryObjectHasNoRecipientInExchangeOnline_IsBoundOnPremisesOnly_ByThatAnswer()
    {
        var (validator, resolver, account) = ValidatorWithAnAccountKeptOutOfSync();
        _h.GraphSids[DirectoryObject] = account.Sid;

        var grantee = await validator.BindGranteeOnBothSidesAsync(ServiceAccount);

        Assert.Null(grantee.Problem);
        Assert.True(grantee.NotInExchangeOnline);
        Assert.Equal(account.Guid, Guid.Parse(grantee.DirectoryObjectGuid!));
        await resolver.Received(1).ResolveRecipientByDirectoryObjectIdAsync(DirectoryObject);
    }

    [Fact]
    public async Task AnAccountNoDirectoryObjectIsSyncedFrom_IsBoundOnPremisesOnly_AndExchangeOnlineIsNotAskedByObject()
    {
        var (validator, resolver, account) = ValidatorWithAnAccountKeptOutOfSync();

        var grantee = await validator.BindGranteeOnBothSidesAsync(ServiceAccount);

        Assert.True(grantee.NotInExchangeOnline);
        Assert.Equal([account.Sid!], _h.GraphSidSearches);
        await resolver.DidNotReceiveWithAnyArgs().ResolveRecipientByDirectoryObjectIdAsync(default!);
    }

    [Fact]
    public async Task TheSearchByTheObjectsSid_IsMadeAmongUsersForAnAccount_AndAmongGroupsForAGroup_AsTheReadsByIdAskOneKind()
    {
        var (validator, _, account) = ValidatorWithAnAccountKeptOutOfSync();
        var (relay, _) = AGroupAndAnAccountInAnotherDomain();
        // A group listed under the account's SID is not the account's directory object, and is not looked at for it.
        _h.GraphGroupSids["ext-a-group-under-the-accounts-sid"] = account.Sid;

        var user = await validator.BindGranteeOnBothSidesAsync(ServiceAccount);
        var group = await validator.BindGranteeOnBothSidesAsync(RelayGroup);

        Assert.True(user.NotInExchangeOnline);
        Assert.True(group.NotInExchangeOnline);
        Assert.Equal([account.Sid!, relay.Sid!], _h.GraphSidSearches);
        Assert.Equal(new bool?[] { false, true }, _h.GraphSidSearchKinds);
    }

    [Theory]
    [InlineData("Graph could not be searched", "Microsoft Graph could not be asked for the directory object synced from it (the stand-in Graph is down)")]
    [InlineData("two directory objects", "Microsoft Graph holds 2 directory objects synced from it")]
    [InlineData("Exchange Online could not be asked", "Exchange Online could not be asked for the recipient of the directory object synced from it")]
    public async Task WhetherExchangeOnlineHoldsTheAccount_ThatCouldNotBeDetermined_BindsNothing_AndTheChangeIsRefused_WithNothingWritten(string what, string why)
    {
        var (validator, resolver, account) = ValidatorWithAnAccountKeptOutOfSync();
        switch (what)
        {
            case "Graph could not be searched":
                _h.GraphSidSearchUnanswered = "the stand-in Graph is down";
                break;
            case "two directory objects":
                _h.GraphSids[DirectoryObject] = account.Sid;
                _h.GraphSids["ext-a-second-object"] = account.Sid;
                break;
            default:
                _h.GraphSids[DirectoryObject] = account.Sid;
                resolver.ResolveRecipientByDirectoryObjectIdAsync(DirectoryObject)
                    .Returns(Task.FromException<ResolvedRecipient?>(new TimeoutException("the stand-in session timed out")));
                break;
        }

        var grantee = await validator.BindGranteeOnBothSidesAsync(ServiceAccount);

        var problem = $"whether Exchange Online holds '{ServiceAccount}' under another name could not be determined: {why}";
        Assert.Equal(problem, grantee.Problem);
        Assert.False(grantee.NotInExchangeOnline);
        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Null(grantee.ExchangeRecipient);

        var service = new Service(_h);
        foreach (var grant in new[] { true, false })
        {
            var result = await Change(service, grant, Synced(), Bound(grantee: grantee), user: ServiceAccount);
            Assert.False(result.Success);
            Assert.Equal($"Refused: '{Typed}' is directory-synced, so Send As has to be written in Exchange Online as well, and {problem}. Nothing was written.", result.Message);
        }
        Assert.Empty(_h.Calls);
        Assert.Equal(0, service.CredentialRequests);
    }

    [Fact]
    public async Task ARecipientFoundByTheAccountsSid_ThatIsNotShownToBeThatAccount_BindsNothing_AndIsNeverReadAsNotThere()
    {
        var (validator, resolver, account) = ValidatorWithAnAccountKeptOutOfSync();
        _h.GraphSids[DirectoryObject] = account.Sid;
        resolver.ResolveRecipientByDirectoryObjectIdAsync(DirectoryObject).Returns(HeldUnderOtherNames(Guid.NewGuid(), synced: false));

        var grantee = await validator.BindGranteeOnBothSidesAsync(ServiceAccount);

        Assert.False(grantee.NotInExchangeOnline);
        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Null(grantee.ExchangeRecipient);
        Assert.Equal($"Exchange Online holds a recipient for the directory object synced from '{ServiceAccount}', and it could not be shown to be that account", grantee.Problem);
    }

    // ---- a CSV row for a mailbox that lives on-premises takes the single on-premises change's path ------------------------

    private const string SyncedGrantee = "syncedgrantee@contoso.test";
    private const string CsvCloudBox = "csvcloudbox@contoso.test";
    private static readonly Guid SyncedGranteeGuid = Guid.Parse("5c5c5c5c-1111-4222-8333-444444444444");
    private static readonly Guid CsvCloudBoxGuid = Guid.Parse("6d6d6d6d-1111-4222-8333-444444444444");

    /// <summary>
    /// The stand-in world of a CSV run over an on-premises mailbox: on-premises Exchange holds the mailbox and its
    /// account, Exchange Online the mail user that stands for it and a synced grantee, and - for a second row - a cloud
    /// mailbox. Returns the validator and the Send As entries the two sides are written with.
    /// </summary>
    private IIdentityResolver? _csvResolver; // the CSV world's Exchange Online resolver, for a test that counts its lookups

    private async Task<(PermissionValidator Validator, string ExoEntry, string OnPremEntry)> CsvWorld()
    {
        var (validator, resolver) = ValidatorForAnOnPremisesMailbox(OnPremBoxCloudObject);
        _csvResolver = resolver;
        _h.AddOnPremMailbox(OnPremBox, OnPremBoxGuid);
        _h.Mailboxes[OnPremBoxCloudObject.ToString("D")] = new Hashtable
        {
            ["PrimarySmtpAddress"] = OnPremBox,
            ["Guid"] = OnPremBoxCloudObject,
            ["ExchangeGuid"] = OnPremBoxGuid,
            ["RecipientTypeDetails"] = "MailUser",
            ["Identity"] = "OBJ:" + OnPremBox,
        };

        var grantee = _h.Forest.AddUser("syncedgrantee", upn: SyncedGrantee, mail: SyncedGrantee, proxies: [$"SMTP:{SyncedGrantee}"]);
        _h.GraphSids["ext-" + SyncedGrantee] = grantee.Sid;
        _h.AddRecipient(SyncedGrantee, SyncedGranteeGuid);
        resolver.ResolveRecipientAsync(SyncedGrantee).Returns(
            new ResolvedRecipient(SyncedGrantee, "ext-" + SyncedGrantee, "UserMailbox", ExistsOnPrem: true, RecipientGuid: SyncedGranteeGuid));

        _h.AddMailbox(CsvCloudBox, CsvCloudBoxGuid);
        resolver.ResolveRecipientAsync(CsvCloudBox).Returns(
            new ResolvedRecipient(CsvCloudBox, "ext-" + CsvCloudBox, "UserMailbox", ExistsOnPrem: false, ExchangeGuid: CsvCloudBoxGuid));

        var mailboxAccount = (await validator.ValidateTargetMailboxAsync(OnPremBox, _h.Operator, "MailboxPermissions")).Mailbox!.DirectoryObjectGuid!;
        var onPremIdentity = _h.AddOnPremAccount(mailboxAccount);
        var granteeAccount = (await validator.BindGranteeOnBothSidesAsync(SyncedGrantee)).DirectoryObjectGuid!;
        Assert.Equal(grantee.Guid, Guid.Parse(granteeAccount));
        _h.Calls.Clear();
        return (validator, $"EXO|{OnPremBoxCloudObject:D}|{SyncedGranteeGuid:D}", $"AD|{onPremIdentity}|{granteeAccount}");
    }

    private static MemoryStream MailboxCsv(params string[] rows) =>
        new(System.Text.Encoding.UTF8.GetBytes("Target,User,FullAccess,SendAs,AutoMapping\n" + string.Join("\n", rows) + "\n"));

    private Task<BulkOperationResult> RunCsv(Service service, PermissionValidator validator, EmailService email, bool isAdd, MemoryStream csv,
        Func<Task<string?>>? reauthorize) =>
        RunCsv(service, validator, email, isAdd, csv, reauthorize is null ? null
            : WriteAuthorityStandIn.Permission(_ => reauthorize().GetAwaiter().GetResult() is null, SelfGrantRefusalRecord.ReauthorizationDenied));

    /// <summary>A CSV run handed <paramref name="permission"/>: none refuses every row.</summary>
    private Task<BulkOperationResult> RunCsv(Service service, PermissionValidator validator, EmailService email, bool isAdd, MemoryStream csv,
        WritePermission? permission) =>
        service.ProcessMailboxPermissionsCsvAsync(csv, isAdd, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100",
            actingUser: _h.Operator, permission: permission);

    private static Task<string?> Held() => Task.FromResult<string?>(null);

    /// <summary>The scripts the on-premises session ran that are not the location read's.</summary>
    private List<string> OnPremScripts() => _h.CallsTo("Invoke-Command").Select(call => (string)call["Script"]!)
        .Where(script => !script.Contains("Select-Object -First 1 Identity", StringComparison.Ordinal)).ToList();

    private List<System.Text.Json.JsonElement> RowsOf(string action) =>
        _h.AuditRows().Where(row => row.GetProperty("action").GetString() == action).ToList();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACsvRowNamingAMailboxThatLivesOnPremises_IsWrittenAndReadBackOnBothSides_AsTheSingleOnPremisesChangeIs(bool isAdd)
    {
        var (validator, exoEntry, onPremEntry) = await CsvWorld();
        if (!isAdd)
        {
            _h.SendAsEntries[exoEntry] = true;
            _h.SendAsEntries[onPremEntry] = true;
        }
        var email = Mail();
        var service = new Service(_h);
        var asked = 0;

        var bulk = await RunCsv(service, validator, email, isAdd, MailboxCsv($"{OnPremBox},{SyncedGrantee},True,True,False"),
            () => { Interlocked.Increment(ref asked); return Held(); });

        var entry = Assert.Single(bulk.Entries);
        Assert.True(entry.Status == "SUCCESS", entry.Message);
        Assert.Equal(1, bulk.SuccessCount);
        Assert.Equal(0, bulk.FailedCount);
        Assert.Contains("(on-premises)", entry.Message, StringComparison.Ordinal);
        Assert.Contains($"Send As - on-premises: {(isAdd ? "granted" : "removed")} and confirmed; Exchange Online: {(isAdd ? "granted" : "removed")} and confirmed.", entry.Message, StringComparison.Ordinal);

        // The single on-premises change's own commands: Full Access with the row's auto-mapping choice, Send As on the
        // account by objectGUID and read back; then Exchange Online, on the recipient that stands for the mailbox.
        var scripts = OnPremScripts();
        if (isAdd)
        {
            Assert.Equal([MailboxPermissionService.OnPremFullAccessGrantScript, MailboxPermissionService.OnPremSendAsReadScript, MailboxPermissionService.OnPremSendAsGrantScript, MailboxPermissionService.OnPremSendAsReadScript], scripts);
            var fullAccess = Assert.Single(_h.CallsTo("Invoke-Command"), call => (string)call["Script"]! == MailboxPermissionService.OnPremFullAccessGrantScript);
            Assert.Equal(OnPremBoxGuid.ToString("D"), ExchangeWriteHarness.Argument(fullAccess, 0));
            Assert.Equal("False", ExchangeWriteHarness.Argument(fullAccess, 2));
        }
        else
        {
            Assert.Equal(4, scripts.Count);
            Assert.Equal([MailboxPermissionService.OnPremSendAsReadScript, MailboxPermissionService.OnPremSendAsRevokeScript, MailboxPermissionService.OnPremSendAsReadScript], scripts.Skip(1));
        }
        var cloudWrite = Assert.Single(_h.CallsTo(Write(isAdd, cloud: true)));
        Assert.Equal(OnPremBoxCloudObject.ToString("D"), ExchangeWriteHarness.Bound(cloudWrite, "Identity")?.ToString());
        Assert.Equal(SyncedGranteeGuid.ToString("D"), ExchangeWriteHarness.Bound(cloudWrite, "Trustee")?.ToString());
        Assert.Equal(isAdd, _h.SendAsEntries.ContainsKey(exoEntry));
        Assert.Equal(isAdd, _h.SendAsEntries.ContainsKey(onPremEntry));

        // The module's permission is asked for the row before it is written, and again before the Exchange Online side.
        Assert.True(asked >= 2, $"asked {asked} time(s)");

        // One row per right and, for Send As, per side - each with its own result.
        var verb = isAdd ? "Add" : "Remove";
        Assert.Equal("Success", Assert.Single(RowsOf($"Bulk{verb}_OnPrem_FullAccess")).GetProperty("result").GetString());
        var onPremSide = Assert.Single(RowsOf($"Bulk{verb}_OnPrem_SendAs"));
        Assert.Equal("Success", onPremSide.GetProperty("result").GetString());
        Assert.Equal(SendAsSide.OnPremises, onPremSide.GetProperty(MailboxPermissionService.SendAsSideAuditKey).GetString());
        Assert.Equal("Confirmed", onPremSide.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        var cloudSide = Assert.Single(RowsOf($"Bulk{verb}_SendAs"));
        Assert.Equal("Success", cloudSide.GetProperty("result").GetString());
        Assert.Equal(SendAsSide.ExchangeOnline, cloudSide.GetProperty(MailboxPermissionService.SendAsSideAuditKey).GetString());
        Assert.Equal(OnPremBoxCloudObject.ToString("D"), cloudSide.GetProperty(MailboxPermissionService.RecipientAuditKey).GetString());
        Assert.Empty(RowsOf($"Bulk{verb}_FullAccess+SendAs"));

        // A whole row sends none of the half-applied mails; its people get the run's ordinary mail.
        Assert.Empty(Sent(email));
        Assert.Contains(email.ReceivedCalls(), call => call.GetMethodInfo().Name is "SendUserNotificationAsync" or "SendUserDigestNotificationAsync");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACsvRowWhoseExchangeOnlineHalfFails_IsAFailedRow_NamingTheSideMissing_WithItsOwnMails_AndTheNextRowStillRuns(bool isAdd)
    {
        var (validator, exoEntry, onPremEntry) = await CsvWorld();
        if (!isAdd)
        {
            _h.SendAsEntries[exoEntry] = true;
            _h.SendAsEntries[onPremEntry] = true;
        }
        _h.Failures[Write(isAdd, cloud: true)] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");
        var email = Mail();

        var bulk = await RunCsv(new Service(_h), validator, email, isAdd,
            MailboxCsv($"{OnPremBox},{SyncedGrantee},False,True,False", $"{CsvCloudBox},{SyncedGrantee},True,False,False"), Held);

        // The half-applied row is a failed row and the run is not clean; the row after it still ran.
        Assert.Equal(["FAILED", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal(1, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        Assert.Equal("Processed 2 rows: 1 succeeded, 1 failed", bulk.Summary);
        var said = $"Send As was {(isAdd ? "granted" : "removed")} on-premises but NOT in Exchange Online";
        Assert.Contains(said, bulk.Entries[0].Message, StringComparison.Ordinal);
        Assert.Contains(said, Assert.Single(bulk.Errors), StringComparison.Ordinal);
        Assert.StartsWith($"{OnPremBox}/{SyncedGrantee}: ", bulk.Errors[0], StringComparison.Ordinal);
        Assert.Equal(isAdd, _h.SendAsEntries.ContainsKey(onPremEntry)); // the on-premises half was written and left in place
        Assert.Equal(!isAdd, _h.SendAsEntries.ContainsKey(exoEntry));

        // Each side has its own row, with its own result.
        var verb = isAdd ? "Add" : "Remove";
        var onPremSide = Assert.Single(RowsOf($"Bulk{verb}_OnPrem_SendAs"));
        Assert.Equal("Success", onPremSide.GetProperty("result").GetString());
        Assert.Equal("Confirmed", onPremSide.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        var cloudSide = Assert.Single(RowsOf($"Bulk{verb}_SendAs"));
        Assert.Equal("Failed", cloudSide.GetProperty("result").GetString());
        Assert.Equal("Failed", cloudSide.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.Contains("Access is denied for the stand-in", cloudSide.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal("Success", Assert.Single(RowsOf($"Bulk{verb}_FullAccess")).GetProperty("result").GetString());

        // The row's own mails: the administrators' follow-up, and its grantee and owner told which senders it works for.
        Assert.Equal(HalfAppliedMails.Order(), Sent(email).Order());
        Assert.Equal(OnPremBox, FollowUp(email)[2]);
        Assert.Equal(SyncedGrantee, FollowUp(email)[3]);

        // The ordinary mails go for the second row alone.
        var told = email.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name is "SendUserNotificationAsync" or "SendOwnerNotificationAsync"
                or "SendUserDigestNotificationAsync" or "SendOwnerDigestNotificationAsync")
            .SelectMany(call => call.GetArguments()).OfType<string>().ToList();
        Assert.Contains(CsvCloudBox, told);
        Assert.DoesNotContain(OnPremBox, told);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACsvRowForAnOnPremisesMailbox_FromAnOperatorWhoNoLongerHoldsTheModulesPermission_IsRefused_AndNothingIsReadOrWrittenOnEitherSide(bool isAdd)
    {
        var (validator, _, _) = await CsvWorld();
        var email = Mail();
        var service = new Service(_h);

        var bulk = await RunCsv(service, validator, email, isAdd, MailboxCsv($"{OnPremBox},{SyncedGrantee},True,True,False"),
            () => Task.FromResult<string?>(SelfGrantRefusalRecord.ReauthorizationDenied));

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, entry.Message);
        Assert.Equal(0, bulk.SuccessCount);
        Assert.Empty(_h.Writes);
        Assert.Empty(OnPremScripts());
        Assert.Empty(SentToExchangeOnline());
        Assert.Equal(0, service.Connects); // asked before the location read: no session is opened for the row
        Assert.DoesNotContain(email.ReceivedCalls(), call => call.GetMethodInfo().Name.StartsWith("Send", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACsvRunGivenNoPermissionToAsk_RefusesASyncedSendAsRowOnAnOnPremisesMailbox_BeforeAnythingIsReadOrWritten()
    {
        var (validator, _, _) = await CsvWorld();
        var service = new Service(_h);

        var bulk = await RunCsv(service, validator, Mail(), isAdd: true, MailboxCsv($"{OnPremBox},{SyncedGrantee},False,True,False"), reauthorize: null);

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, entry.Message);
        Assert.Empty(_h.Writes);
        Assert.Empty(OnPremScripts());
        Assert.Equal(0, service.Connects);
        var row = Assert.Single(RowsOf("BulkAdd_SendAs"));
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(SelfGrantRefusalRecord.AuthorizationRefusalStep, row.GetProperty("refusedAt").GetString());
    }

    [Fact]
    public async Task ThePage_HandsItsCsvRunTheModulesPermission_WhichASyncedOnPremisesSendAsRowAsksAgainBeforeItsExchangeOnlineSide()
    {
        var (validator, _, onPremEntry) = await CsvWorld();

        // The operator holds the module's permission for the run's check and when the row is routed, and no longer when
        // its Exchange Online side is about to be written: the page's own re-check, run through its compiled code.
        var run = await PermissionPagesCsvRunner.ProcessBulkAsync(_h, new Service(_h), validator, Mail(), grant: true,
            (policy, before) => policy == "MailboxPermissions" && before < 5, // the run's two, the row as routed, before its first command and before its on-premises write
            $"Target,User,FullAccess,SendAs,AutoMapping\n{OnPremBox},{SyncedGrantee},False,True,False\n");

        var entry = Assert.Single(run.Bulk!.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Contains("Send As was granted on-premises but NOT in Exchange Online: authorization was refused before the Exchange Online write "
            + "(Authorization denied). Nothing was written in Exchange Online.", entry.Message, StringComparison.Ordinal);
        Assert.True(_h.SendAsEntries.ContainsKey(onPremEntry));
        Assert.Single(_h.CallsTo("Add-ADPermission"));
        Assert.Empty(_h.CallsTo("Add-RecipientPermission"));
        Assert.Equal(Enumerable.Repeat("MailboxPermissions", 6), run.PoliciesAsked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACsvRow_WhosePermissionIsWithdrawnOnceItIsRouted_IsRefusedImmediatelyBeforeItsCommand_WithNothingSent(bool isAdd)
    {
        var (validator, _, _) = await CsvWorld();
        var asked = 0;

        // Held when the row is routed - the location read done after it - and withdrawn from then on.
        var bulk = await RunCsv(new Service(_h), validator, Mail(), isAdd,
            MailboxCsv($"{OnPremBox},{SyncedGrantee},True,False,False", $"{CsvCloudBox},{SyncedGrantee},True,False,False"),
            () => Task.FromResult(Interlocked.Increment(ref asked) == 1 ? null : SelfGrantRefusalRecord.ReauthorizationDenied));

        Assert.Equal(["FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.All(bulk.Entries, entry => Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, entry.Message));
        Assert.Empty(_h.CallsTo(isAdd ? "Add-MailboxPermission" : "Remove-MailboxPermission"));
        var verb = isAdd ? "Add" : "Remove";
        var row = Assert.Single(RowsOf($"Bulk{verb}_OnPrem_FullAccess"));
        Assert.Equal(SelfGrantRefusalRecord.AuthorizationRefusalStep, row.GetProperty("refusedAt").GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ASingleChange_WhosePermissionIsWithdrawnBeforeItsFirstCommand_SendsNothing_AndIsRefusedAtAuthorization(bool grant, bool onPremises)
    {
        _h.AddMailbox(Primary, Mailbox);
        _h.AddMailbox(CsvCloudBox, CsvCloudBoxGuid);
        var service = new Service(_h);
        const string Withdrawn = SelfGrantRefusalRecord.ReauthorizationDenied;
        var ct = TestContext.Current.CancellationToken;

        var result = onPremises
            ? grant
                ? await service.AddMailboxPermissionsOnPremAsync(Typed, NotSynced(), Trustee, fullAccess: true, sendAs: false, ct, onPremGrantee: OnPremGrantee.Bound(GranteeAccount), authority: WriteAuthorityStandIn.Refusing(Withdrawn))
                : await service.RemoveMailboxPermissionsOnPremAsync(Typed, NotSynced(), Trustee, fullAccess: true, sendAs: false, ct, onPremGrantee: OnPremGrantee.Bound(GranteeAccount), authority: WriteAuthorityStandIn.Refusing(Withdrawn))
            : grant
                ? await service.AddMailboxPermissionsAsync(CsvCloudBox, ExchangeWriteHarness.Validated(CsvCloudBoxGuid), Trustee, fullAccess: true, sendAs: false, autoMapping: true, ct, authority: WriteAuthorityStandIn.Refusing(Withdrawn))
                : await service.RemoveMailboxPermissionsAsync(CsvCloudBox, ExchangeWriteHarness.Validated(CsvCloudBoxGuid), Trustee, fullAccess: true, sendAs: false, ct, authority: WriteAuthorityStandIn.Refusing(Withdrawn));

        Assert.False(result.Success);
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, result.Message);
        Assert.Equal(SelfGrantRefusalRecord.AuthorizationRefusalStep, result.RefusedBeforeWrite);
        Assert.Null(result.WrittenGrantee);
        Assert.Empty(_h.CallsTo(grant ? "Add-MailboxPermission" : "Remove-MailboxPermission"));
        Assert.Equal(onPremises ? 1 : 0, service.Connects); // asked with the session open, before anything was sent on it
    }

    [Fact]
    public async Task ARowAfterTheRunHoldsARefusal_IsRefusedAtItsEntry_InTheRunsWords_WithNothingLookedUpForIt()
    {
        var (validator, _, _) = await CsvWorld();

        // The first row is refused as it is routed; the next names a target nobody holds, the one after a real mailbox.
        var bulk = await RunCsv(new Service(_h), validator, Mail(), isAdd: true,
            MailboxCsv($"{OnPremBox},{SyncedGrantee},True,False,False", $"ghost@contoso.test,{SyncedGrantee},True,False,False", $"{CsvCloudBox},{SyncedGrantee},True,False,False"),
            () => Task.FromResult<string?>(SelfGrantRefusalRecord.ReauthorizationDenied));

        // Nothing was asked of Exchange Online, the forest or Graph for the later rows' targets.
        Assert.DoesNotContain(_csvResolver!.ReceivedCalls(), call => call.GetArguments().Any(argument =>
            argument?.ToString() is "ghost@contoso.test" or CsvCloudBox));
        Assert.DoesNotContain(_h.Calls.Cast<Hashtable>(), call => call.Values.Cast<object?>().Any(value => value?.ToString() is "ghost@contoso.test" or CsvCloudBox));

        Assert.Equal(["FAILED", "FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.All(bulk.Entries, entry => Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, entry.Message));
        var later = RowsOf("BulkAdd_FullAccess");
        Assert.Equal(3, later.Count); // every row, each as the row's own change - the later ones never an excluded target
        Assert.All(later, row => Assert.Equal(SelfGrantRefusalRecord.AuthorizationRefusalStep, row.GetProperty("refusedAt").GetString()));
        Assert.Empty(RowsOf("BulkAdd_ExcludedTarget"));
        Assert.Empty(_h.Writes);
    }

    [Fact]
    public async Task ACsvRunsPermissionRefusedAtARowsSecondSide_IsTheRunsRefusal_AndALaterRowIsRefusedInItsWords_ThoughTheStoreRecovers()
    {
        var (validator, _, onPremEntry) = await CsvWorld();
        var asked = 0;

        // Held when the first row is routed, before its first command and before its on-premises write, refused before its
        // Exchange Online side, held again from then on.
        var bulk = await RunCsv(new Service(_h), validator, Mail(), isAdd: true,
            MailboxCsv($"{OnPremBox},{SyncedGrantee},False,True,False", $"{OnPremBox},{SyncedGrantee},True,False,False"),
            () => Task.FromResult(Interlocked.Increment(ref asked) == 4 ? SelfGrantRefusalRecord.ReauthorizationDenied : null));

        Assert.Equal(["FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.Contains("Send As was granted on-premises but NOT in Exchange Online: authorization was refused before the Exchange Online write",
            bulk.Entries[0].Message, StringComparison.Ordinal); // the first side's own outcome is kept
        Assert.True(_h.SendAsEntries.ContainsKey(onPremEntry));
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, bulk.Entries[1].Message);
        Assert.Empty(_h.CallsTo("Add-MailboxPermission")); // the later row sent nothing
        Assert.Empty(_h.CallsTo("Add-RecipientPermission"));
        Assert.Equal(4, asked); // the remembered refusal is not asked again
    }

    // ---- the page hands the service what the Exchange Online half needs --------------------------------------------------

    [Fact]
    public void ThePage_BindsBothSidesBeforeTheOnPremisesWrite_RecordsEachSide_AndSendsTheHalfOwedMails()
    {
        var page = Page();
        var onPrem = page[page.IndexOf("private async Task ExecuteOnPrem()", StringComparison.Ordinal)..];

        var bind = onPrem.IndexOf("new SendAsOnPrem(await Validator.BindGranteeOnBothSidesAsync(user), await Validator.BindMailboxOnBothSidesAsync(target, onPremValidation.Mailbox))", StringComparison.Ordinal);
        var write = onPrem.IndexOf("await MailboxService.AddMailboxPermissionsOnPremAsync(target, onPremValidation.Mailbox, user, fullAccess, sendAs, onPremActivity.CancellationToken, sendAsExchangeOnline, autoMap, onPremGrantee, authority)", StringComparison.Ordinal);
        Assert.True(bind > 0 && write > bind, "both objects of the mailbox and the grantee are bound before the grant is written");
        Assert.Contains("sendAs && onPremValidation.Mailbox?.Synced == true", onPrem, StringComparison.Ordinal);
        Assert.Contains("await MailboxService.RemoveMailboxPermissionsOnPremAsync(target, onPremValidation.Mailbox, user, fullAccess, sendAs, onPremActivity.CancellationToken, sendAsExchangeOnline, onPremGrantee, authority)", onPrem, StringComparison.Ordinal);

        // A change that is not bound on both sides has its grantee bound too, from the forest, before the write: the page
        // asks the service's own rule whether the change is one, and hands the binding to the grant and the removal.
        var bindInForest = onPrem.IndexOf("var onPremGrantee = MailboxPermissionService.GranteeIsBoundInTheForest(onPremValidation.Mailbox, sendAs)", StringComparison.Ordinal);
        Assert.True(bindInForest > bind && bindInForest < write, "the grantee of a change written on-premises alone is bound before the write");
        Assert.Contains("? await Validator.BindGranteeInForestAsync(user)", onPrem[bindInForest..write], StringComparison.Ordinal);

        // The module's permission and the protection check are asked before the bindings, where they were.
        var validated = onPrem.IndexOf("await Validator.ValidateTargetMailboxAsync(", StringComparison.Ordinal);
        var gate = onPrem.IndexOf("if (firstAsk.Refusal is { } refusal)", StringComparison.Ordinal);
        Assert.True(gate > 0 && gate < validated && validated < bind);

        // Each side's row is written by the piece a CSV row's are written by, handed the single change's action names.
        Assert.Contains("MailboxPermissionService.RecordOnPremChange(Audit, Logger, SelfGrantRefusalRecord.OnPremChangeRecord,", onPrem, StringComparison.Ordinal);
        Assert.Contains("MailboxPermissionService.OnPremChangeActions.Single(isAdd), currentUser, clientIpAddress, target, user, ticket, isAdd, fullAccess, sendAs,", onPrem, StringComparison.Ordinal);
        Assert.Contains("MailboxPermissionService.RightsWithSendAsSides(permType, opResult, isAdd, oneSide)", onPrem, StringComparison.Ordinal);
        Assert.Contains("await MailboxPermissionService.NotifyHalfOwedAsync(Email, opResult, currentUser, clientIpAddress, target, user, isAdd, ticket, Logger);", onPrem, StringComparison.Ordinal);

        // The person mails still go only for the rights the result names as applied.
        // (what they are told is PeopleToTellOf's one answer, held by its own test).
        Assert.Contains("var notifyPerm = MailboxPermissionService.PeopleToTellOf(opResult, permType, isAdd);", onPrem, StringComparison.Ordinal);
        Assert.Contains("if (notifyPerm.Length > 0)", onPrem, StringComparison.Ordinal);

        // One permission covers the mailbox on either side: the re-check before the Exchange Online side is the module's own.
        Assert.DoesNotContain("ReauthorizeOnPremAsync", page, StringComparison.Ordinal);
        Assert.DoesNotContain("PermissionsOnPrem\"", page, StringComparison.Ordinal);
    }

    private static string Page() => File.ReadAllText(Path.Combine(RepoRoot(), "Components", "Pages", "MailboxPermissions.razor"));

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ExchangeAdminWeb.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
