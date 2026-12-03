using System.Collections;
using System.Management.Automation;
using System.Text;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Send As on a cloud mailbox that has an on-premises account is written and read back on both sides, or it failed.
/// </summary>
/// <remarks>
/// Directory sync does not carry Send As, so a grant made in Exchange Online alone leaves a sender on the on-premises
/// side refused. Every test here runs the service for real against the harness's stand-in cmdlets
/// (<see cref="ExchangeWriteHarness"/>): the Exchange Online connection is the pool's connect seam, and the on-premises
/// session, its credential and its connect are this file's overrides. Nothing reaches Exchange, a directory, a vault or
/// a mail relay.
/// </remarks>
public sealed class MailboxPermissionSendAsBothSidesTests : IDisposable
{
    private const string Typed = "shared";
    private const string Trustee = "jdoe@contoso.test";
    private const string Denied = "Authorization denied. Nothing was written.";
    private static readonly Guid Mailbox = Guid.Parse("0c0c0c0c-1111-4222-8333-444444444444");
    private const string MailboxAccount = "5a5a5a5a-aaaa-4bbb-8ccc-dddddddddddd";
    private const string GranteeAccount = "6b6b6b6b-eeee-4fff-8aaa-bbbbbbbbbbbb";

    private readonly ExchangeWriteHarness _h = new();
    private readonly string _mailboxOnPrem;

    public MailboxPermissionSendAsBothSidesTests()
    {
        _h.AddMailbox("shared@contoso.test", Mailbox);
        _mailboxOnPrem = _h.AddOnPremAccount(MailboxAccount);
        _h.AddRecipient(Trustee, TrusteeGuid, aliases: TypedTrustee);
    }

    public void Dispose() => _h.Dispose();

    /// <summary>The service with its on-premises credential and connect replaced, each counted.</summary>
    private sealed class Service : MailboxPermissionService
    {
        private readonly ExchangeWriteHarness _h;
        public int CredentialRequests;
        public int Connects;
        public bool SecretUnset;
        public string? ConnectFails;
        public List<TimeSpan> Pauses { get; } = [];

        public Service(ExchangeWriteHarness h, string? serverUri = "http://onprem.invalid/PowerShell")
            : base(h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["OnPremExchange:ServerUri"] = serverUri }).Build(), null!, h.Trace)
        {
            _h = h;
            ReadBackPause = Pauses.Add; // no test sleeps: the wait between two read-backs is recorded instead
        }

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken)
        {
            CredentialRequests++;
            return Task.FromResult<(string username, string password, string domain)?>(SecretUnset ? null : ("svc", "secret", "CONTOSO"));
        }

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            Connects++;
            if (ConnectFails is { } failure)
                throw new InvalidOperationException(failure);
            _h.DefineOnPremSession(ps);
        }
    }

    private static ValidatedMailbox Synced() => ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced: true);

    private static ValidatedMailbox CloudOnly() => ExchangeWriteHarness.Validated(Mailbox, synced: false);

    /// <summary>Exchange Online's own GUID for the grantee: what its binding carries, and what Exchange Online is told.</summary>
    private static readonly Guid TrusteeGuid = Guid.Parse("7c7c7c7c-1111-4222-8333-444444444444");
    private static readonly Guid SomeoneElse = Guid.Parse("8d8d8d8d-1111-4222-8333-444444444444");

    /// <summary>An alias the operator could have typed for the grantee - never what a synced mailbox's write is bound to.</summary>
    private const string TypedTrustee = "jdoe";

    private static OnPremGrantee BoundGrantee => OnPremGrantee.Bound(GranteeAccount) with { ExchangeRecipient = TrusteeGuid };

    private static OnPremGrantee CloudOnlyGrantee => OnPremGrantee.NoOnPremAccount with { ExchangeRecipient = TrusteeGuid };

    private static SendAsOnPrem Bound() => new(BoundGrantee);

    /// <summary>What the change is allowed on, answered by <paramref name="holds"/> at each ask (the n-th ask is given n).</summary>
    private static WriteAuthority Asking(Func<int, bool> holds, string denied = Denied)
    {
        var asked = 0;
        return WriteAuthorityStandIn.Permission(_ => holds(Interlocked.Increment(ref asked)), denied).ForTarget(TargetProtection.NotProtected);
    }

    /// <summary>A recipient as the resolver answers it, with a GUID of its own; a grantee is also known to the stand-in Exchange by it.</summary>
    private ResolvedRecipient Named(ResolvedRecipient recipient, bool grantee = true)
    {
        var guid = Guid.NewGuid();
        if (grantee)
            _h.AddRecipient(recipient.PrimarySmtpAddress, guid);
        return recipient with { RecipientGuid = guid };
    }

    private static Task<PermissionResult> Change(Service service, bool grant, ValidatedMailbox? mailbox, SendAsOnPrem? onPrem, bool fullAccess = false,
        WriteAuthority? authority = null) => grant
        ? service.AddMailboxPermissionsAsync(Typed, mailbox, Trustee, fullAccess, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken, onPrem, authority ?? WriteAuthorityStandIn.Allowing())
        : service.RemoveMailboxPermissionsAsync(Typed, mailbox, Trustee, fullAccess, sendAs: true, TestContext.Current.CancellationToken, onPrem, authority ?? WriteAuthorityStandIn.Allowing());

    private static SendAsSide Side(PermissionResult result, string side) => Assert.Single(result.SendAsSides!, s => s.Side == side);

    /// <summary>The Exchange Online entry: under the recipient's GUID, on a synced mailbox and on a cloud-only one alike.</summary>
    private string ExoEntry => $"EXO|{Mailbox:D}|{TrusteeGuid:D}";
    private string OnPremEntry => $"AD|{_mailboxOnPrem}|{GranteeAccount}";

    // ---- the mailbox's sync state decides, and is never guessed -------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACloudOnlyMailbox_IsWrittenInExchangeOnlineAlone_AndOpensNoOnPremisesSession(bool grant)
    {
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;
        var service = new Service(_h);

        var result = await Change(service, grant, CloudOnly(), onPrem: null);

        Assert.True(result.Success, result.Message);
        Assert.Null(result.SendAsSides);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(grant, _h.SendAsEntries.ContainsKey(ExoEntry));
        Assert.DoesNotContain("on-premises", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMailboxWhoseSyncStateWasNotRead_IsRefused_BeforeAnythingIsWritten(bool grant)
    {
        var service = new Service(_h);

        var result = await Change(service, grant, ExchangeWriteHarness.Validated(Mailbox, MailboxAccount, synced: null), Bound());

        Assert.False(result.Success);
        Assert.Equal(MailboxPermissionService.SendAsSyncStateUnknown(Typed), result.Message);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
        Assert.Equal(0, service.CredentialRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASyncedMailboxWithNoOnPremisesAccountBound_IsRefused_BeforeAnythingIsWritten(bool grant)
    {
        var service = new Service(_h);

        var result = await Change(service, grant, ExchangeWriteHarness.Validated(Mailbox, directoryObjectGuid: null, synced: true), Bound());

        Assert.False(result.Success);
        Assert.Equal(MailboxPermissionService.SendAsNoDirectoryObject(Typed), result.Message);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
        Assert.Equal(0, service.CredentialRequests);
    }

    [Fact]
    public async Task ASyncedMailboxHandedNothingForItsOnPremisesHalf_IsRefused_BeforeAnythingIsWritten()
    {
        var result = await Change(new Service(_h), grant: true, Synced(), onPrem: null);

        Assert.False(result.Success);
        Assert.Equal(MailboxPermissionService.SendAsOnPremHalfNotPrepared(Typed), result.Message);
        Assert.Empty(_h.Calls);
    }

    [Fact]
    public async Task FullAccessAlone_OnASyncedMailbox_IsNotHeldToAnyOfIt()
    {
        var service = new Service(_h);

        var result = await service.AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Mailbox, null, synced: null), Trustee,
            fullAccess: true, sendAs: false, autoMapping: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        Assert.Null(result.SendAsSides);
        Assert.Equal(0, service.CredentialRequests);
    }

    // ---- a synced mailbox: both sides -----------------------------------------------------------------------------

    [Fact]
    public async Task AGrantOnASyncedMailbox_IsWrittenAndReadBackOnBothSides_BoundToTheValidatedObjects()
    {
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal(["SendAs"], result.AppliedRights);

        // Exchange Online: the mailbox GUID, then the read-back.
        Assert.Equal(Mailbox.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-RecipientPermission")), "Identity"));
        Assert.Equal(Mailbox.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-RecipientPermission")), "Identity"));

        // On-premises: one pipeline for the write and one for the read, each bound to the two objectGUIDs.
        var remote = _h.CallsTo("Invoke-Command");
        Assert.Equal([MailboxPermissionService.OnPremSendAsReadScript, MailboxPermissionService.OnPremSendAsGrantScript, MailboxPermissionService.OnPremSendAsReadScript],
            remote.Select(call => call["Script"]));
        Assert.All(remote, call =>
        {
            Assert.Equal(MailboxAccount, ExchangeWriteHarness.Argument(call, 0));
            Assert.Equal(GranteeAccount, ExchangeWriteHarness.Argument(call, 1));
        });
        Assert.All(_h.CallsTo("Get-User"), call => Assert.Equal(MailboxAccount, ExchangeWriteHarness.Bound(call, "Identity")?.ToString()));
        var write = Assert.Single(_h.CallsTo("Add-ADPermission"));
        Assert.Equal(_mailboxOnPrem, ExchangeWriteHarness.Bound(write, "Identity")?.ToString());
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Bound(write, "User")?.ToString());
        Assert.Equal("Send As", ExchangeWriteHarness.Bound(write, "ExtendedRights")?.ToString());

        // The on-premises account is never found through Get-Mailbox, and never by anything typed.
        Assert.Single(_h.CallsTo("Get-Mailbox")); // the Exchange Online bind of the validated mailbox, and no other
        Assert.DoesNotContain(remote, call => ExchangeWriteHarness.Argument(call, 0) == Typed || ExchangeWriteHarness.Argument(call, 1) == Trustee);

        Assert.True(_h.SendAsEntries.ContainsKey(ExoEntry));
        Assert.True(_h.SendAsEntries.ContainsKey(OnPremEntry));
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal($"{Trustee} has been granted SendAs rights to {Typed}. "
            + "Send As - Exchange Online: granted and confirmed; on-premises: granted and confirmed. "
            + "Confirmed from the grantee's own entries; a Deny on a group the grantee belongs to is not read.", result.Message);
        Assert.Equal(1, service.CredentialRequests);
        Assert.Equal(1, service.Connects);
    }

    [Fact]
    public async Task ARevokeOnASyncedMailbox_IsRemovedAndReadBackOnBothSides()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsEntries[OnPremEntry] = true;

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal(Mailbox.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Remove-RecipientPermission")), "Identity"));
        var remote = _h.CallsTo("Invoke-Command");
        Assert.Equal(
            [MailboxPermissionService.OnPremSendAsReadScript, MailboxPermissionService.OnPremSendAsRevokeScript, MailboxPermissionService.OnPremSendAsReadScript],
            remote.Select(call => call["Script"]));
        var removed = Assert.Single(_h.CallsTo("Remove-ADPermission"));
        Assert.Equal(_mailboxOnPrem, ExchangeWriteHarness.Bound(removed, "Identity")?.ToString());
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Bound(removed, "User")?.ToString());
        Assert.Empty(_h.SendAsEntries);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal($"SendAs rights removed for {Trustee} on {Typed}. "
            + "Send As - Exchange Online: removed and confirmed; on-premises: removed and confirmed.", result.Message);
    }

    [Fact]
    public async Task ARevoke_WhereTheOnPremisesEntryWasNotThere_IsUnchangedOnThatSide_NotAFailure()
    {
        _h.SendAsEntries[ExoEntry] = true;

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Empty(_h.CallsTo("Remove-ADPermission"));
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.Unchanged, Side(result, SendAsSide.OnPremises).State);
        Assert.Contains("on-premises: was not there, nothing changed", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARevoke_WhereOnlyTheOnPremisesEntryIsThere_RemovesIt_SoAMailboxFixedByHandCanBeCleanedUp()
    {
        _h.SendAsEntries[OnPremEntry] = true;

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo("Remove-ADPermission"));
        Assert.Empty(_h.SendAsEntries);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);
    }

    // ---- one side missing is a failed right, and the message names the side ----------------------------------------

    [Fact]
    public async Task ExchangeOnlineWritten_AndOnPremisesRefusing_FailsTheRight_NamesBothSides_AndRollsNothingBack()
    {
        _h.Failures["Add-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Empty(result.AppliedRights ?? []);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: on-premises Exchange refused the write: ", result.Message, StringComparison.Ordinal);
        Assert.Contains("Access is denied for the stand-in", result.Message, StringComparison.Ordinal);
        Assert.Contains("On-premises senders may be refused until this is fixed. The Exchange Online grant was left in place", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Partial", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Remove-RecipientPermission"));
        Assert.True(_h.SendAsEntries.ContainsKey(ExoEntry));
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.Failed, Side(result, SendAsSide.OnPremises).State);
        Assert.True(Side(result, SendAsSide.OnPremises).Attempted);
    }

    [Fact]
    public async Task ExchangeOnlineRefusing_FailsTheRight_AndTheOnPremisesHalfIsNotAttempted()
    {
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains("The trustee is not valid for the stand-in", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.Failed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
        Assert.False(Side(result, SendAsSide.OnPremises).Attempted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheOnPremisesSecretUnset_IsRefused_WithThatReason_BeforeAnythingIsWrittenOnEitherSide_AndRecordedAtTheCredentialStep(bool grant)
    {
        var service = new Service(_h) { SecretUnset = true };

        var result = await Change(service, grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal(ExchangeServiceBase.OnPremCredentialRefusalStep, result.RefusedBeforeWrite);
        Assert.Equal(MailboxPermissionService.SendAsOnPremNotReady(Typed,
            $"{ExchangeServiceBase.OnPremCredentialsUnavailable} (check that the module's on-premises secret is set)"), result.Message);
        Assert.EndsWith("Nothing was written.", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
        Assert.Equal(0, service.Connects);
        Assert.Null(result.SendAsSides);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task TheOnPremisesServerUnset_IsRefused_WithThatReason_BeforeAnythingIsWritten_AndAsksForNoCredential(string? serverUri)
    {
        var service = new Service(_h, serverUri);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal(MailboxPermissionService.SendAsOnPremNotReady(Typed, ExchangeServiceBase.OnPremNotConfigured), result.Message);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.Connects);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(null, false)]
    public async Task AGranteeWithNoOnPremisesAccount_NeedsNeitherTheServerNorTheSecret(string? serverUri, bool secretSet)
    {
        var service = new Service(_h, serverUri) { SecretUnset = !secretSet };

        var result = await Change(service, grant: true, Synced(), new SendAsOnPrem(CloudOnlyGrantee));

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, service.CredentialRequests);
    }

    [Fact]
    public async Task AnOnPremisesSessionThatCannotOpen_FailsTheRight_WithThatReason()
    {
        var service = new Service(_h) { ConnectFails = "The stand-in server refused the session." };

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains("on-premises Exchange could not be reached: The stand-in server refused the session", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
    }

    [Fact]
    public async Task AnOnPremisesAccountExchangeDoesNotHold_FailsTheRight_AndNoEntryIsWritten()
    {
        _h.OnPremAccounts.Clear();

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains("NOT on-premises", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Add-ADPermission"));
        Assert.Equal(SendAsSideState.Failed, Side(result, SendAsSide.OnPremises).State);
    }

    [Fact]
    public async Task AnOnPremisesSessionThatBreaksOnceTheWriteIsSent_LeavesTheRightUnconfirmed_NotFailed()
    {
        _h.OnPremTransportFailures["Add-ADPermission"] = "Processing data from the stand-in server failed.";

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed);
        Assert.Equal(["SendAs"], result.UnconfirmedRights);
        Assert.Contains("whether it was granted on-premises is unknown", result.Message, StringComparison.Ordinal);
        Assert.Equal(SendAsSideState.Unknown, Side(result, SendAsSide.OnPremises).State);
    }

    [Fact]
    public async Task FullAccessApplied_AndSendAsMissingItsOnPremisesHalf_IsPartial_WithOnlyFullAccessApplied()
    {
        _h.Failures["Add-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");

        var result = await Change(new Service(_h), grant: true, Synced(), Bound(), fullAccess: true);

        Assert.False(result.Success);
        Assert.StartsWith($"Partial: granted FullAccess on {Typed}. Failed: SendAs: Send As was granted in Exchange Online but NOT on-premises", result.Message, StringComparison.Ordinal);
        Assert.Equal(["FullAccess"], result.AppliedRights);
    }

    // ---- the read-back decides ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteExchangeOnlineAcceptedThatTheReadBackDoesNotBearOut_FailsTheRight_AndOnPremisesIsNotAttempted(bool grant)
    {
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;
        _h.LostWrites[grant ? "Add-RecipientPermission" : "Remove-RecipientPermission"] = true;
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains(grant ? "NOT confirmed in Exchange Online" : "NOT confirmed removed in Exchange Online", result.Message, StringComparison.Ordinal);
        Assert.Empty(result.AppliedRights ?? []);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);

        // Read three times, two seconds apart, before it is called not confirmed - and the write is sent once.
        Assert.Equal(MailboxPermissionService.ReadBackAttempts, _h.CallsTo("Get-RecipientPermission").Count);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], service.Pauses);
        Assert.Single(_h.CallsTo(grant ? "Add-RecipientPermission" : "Remove-RecipientPermission"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineReadThatLagsTheWrite_IsReadAgain_AndTheRightIsConfirmedOnTheSecondRead(bool grant)
    {
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;
        _h.StaleReads["Get-RecipientPermission"] = 1;
        _h.StaleReadsShow["Get-RecipientPermission"] = !grant;
        var service = new Service(_h);

        var result = await Change(service, grant, CloudOnly(), onPrem: null);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, _h.CallsTo("Get-RecipientPermission").Count);
        Assert.Equal([MailboxPermissionService.ReadBackInterval], service.Pauses);
        Assert.Single(_h.CallsTo(grant ? "Add-RecipientPermission" : "Remove-RecipientPermission"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremisesReadThatLagsTheWrite_IsReadAgain_AndTheRightIsConfirmedOnTheSecondRead(bool grant)
    {
        if (!grant)
        {
            _h.SendAsEntries[ExoEntry] = true;
            _h.SendAsEntries[OnPremEntry] = true;
        }
        // A grant and a removal each read once before they write; that read and the first read-back are the stale ones.
        _h.StaleReads["Get-ADPermission"] = 2;
        _h.StaleReadsShow["Get-ADPermission"] = !grant;
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(3, _h.CallsTo("Get-ADPermission").Count);
        Assert.Equal([MailboxPermissionService.ReadBackInterval], service.Pauses);
        Assert.Single(_h.CallsTo(grant ? "Add-ADPermission" : "Remove-ADPermission"));
    }

    [Fact]
    public void ARead_IsMadeAtMostThreeTimes_WithAPauseBetween_AndStopsAtTheFirstThatShowsWhatWasWritten()
    {
        var reads = 0;
        var pauses = new List<TimeSpan>();

        Assert.True(MailboxPermissionService.ReadBackShows(true, () => ++reads == 3, pauses.Add));
        Assert.Equal(3, reads);
        Assert.Equal(2, pauses.Count);

        reads = 0;
        pauses.Clear();
        Assert.False(MailboxPermissionService.ReadBackShows(true, () => { reads++; return false; }, pauses.Add));
        Assert.Equal(3, reads);
        Assert.Equal(2, pauses.Count);

        reads = 0;
        pauses.Clear();
        Assert.True(MailboxPermissionService.ReadBackShows(false, () => { reads++; return false; }, pauses.Add));
        Assert.Equal(1, reads);
        Assert.Empty(pauses);
    }

    [Fact]
    public async Task ACloudOnlyMailbox_IsHeldToTheExchangeOnlineReadBackToo()
    {
        _h.LostWrites["Add-RecipientPermission"] = true;

        var result = await Change(new Service(_h), grant: true, CloudOnly(), onPrem: null);

        Assert.False(result.Success);
        Assert.Contains("NOT confirmed in Exchange Online", result.Message, StringComparison.Ordinal);
        Assert.Empty(result.AppliedRights ?? []);
    }

    [Fact]
    public async Task AnExchangeOnlineReadBackThatFails_LeavesTheRightUnknown_NotFailed_SayingTheGrantWasAccepted()
    {
        _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";

        var result = await Change(new Service(_h), grant: true, CloudOnly(), onPrem: null);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.Equal(["SendAs"], result.UnconfirmedRights);
        Assert.Contains("Exchange Online accepted the grant, but it could not be read back: The stand-in could not read the permissions.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("on-premises", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnASyncedMailbox_AnExchangeOnlineReadBackThatFails_IsUnknown_AndOnPremisesIsNotWrittenOnItsStrength()
    {
        _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.True(result.Unconfirmed, result.Message);
        Assert.Contains("it could not be read back: The stand-in could not read the permissions. Nothing was written on-premises.", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, service.Connects);
        Assert.Equal(SendAsSideState.Unknown, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
    }

    [Fact]
    public async Task AnOnPremisesReadBackThatFails_LeavesThatSideUnknown_NotFailed_AndItsRowUndetermined()
    {
        _h.Failures["Get-ADPermission"] = "The stand-in could not read the entries.";

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.Contains("Send As was granted in Exchange Online, and whether it was granted on-premises is unknown: on-premises Exchange accepted the write, but the account's Send As entries could not be read back: The stand-in could not read the entries.",
            result.Message, StringComparison.Ordinal);
        Assert.Equal(SendAsSideState.Unknown, Side(result, SendAsSide.OnPremises).State);
        Assert.Single(_h.CallsTo("Add-ADPermission"));
        var onPrem = Assert.Single(Record(result, Synced()), r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");
        Assert.Equal("Undetermined", onPrem.GetProperty("result").GetString());
    }

    [Fact]
    public async Task AReadBackThatAnswersThreeTimesWithoutTheWrite_IsStillAFailedRight_NotAnUnknownOne()
    {
        _h.LostWrites["Add-ADPermission"] = true;

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Equal(SendAsSideState.NotConfirmed, Side(result, SendAsSide.OnPremises).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteOnPremisesAcceptedThatTheReadBackDoesNotBearOut_FailsTheRight_NamingTheSide(bool grant)
    {
        if (!grant)
        {
            _h.SendAsEntries[ExoEntry] = true;
            _h.SendAsEntries[OnPremEntry] = true;
        }
        _h.LostWrites[grant ? "Add-ADPermission" : "Remove-ADPermission"] = true;

        var result = await Change(new Service(_h), grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains(grant
            ? "Send As was granted in Exchange Online but is NOT confirmed on-premises: on-premises Exchange accepted the write, but reading the account's Send As entries back does not show it."
            : "Send As was removed in Exchange Online but is NOT confirmed on-premises: on-premises Exchange accepted the removal, but reading the account's Send As entries back still shows it.",
            result.Message, StringComparison.Ordinal);
        Assert.Empty(result.AppliedRights ?? []);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.NotConfirmed, Side(result, SendAsSide.OnPremises).State);
    }

    [Fact]
    public async Task AnOnPremisesReadBeforeTheGrant_ThatFailsBecauseTheSessionIsGone_SendsNoGrantOnPremises_AndFailsTheRight_NotUnknown()
    {
        _h.OnPremTransportFailures["Get-ADPermission"] = "Processing data from the stand-in server failed.";

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.Empty(_h.CallsTo("Add-ADPermission"));
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
        Assert.False(result.Success);
        Assert.False(result.Unconfirmed, result.Message);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: the on-premises session failed while the account's Send As entries were read, "
            + "so the grant was not sent: Processing data from the stand-in server failed. Nothing was written on-premises.", result.Message, StringComparison.Ordinal);
        var onPrem = Assert.Single(Record(result, Synced()), r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");
        Assert.Equal("Failed", onPrem.GetProperty("result").GetString());
        Assert.False(onPrem.GetProperty("mutationAttempted").GetBoolean());
    }

    [Fact]
    public async Task ARevoke_WhoseOnPremisesEntriesCannotBeRead_FailsTheRight_AndRemovesNothingOnPremises()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsEntries[OnPremEntry] = true;
        _h.Failures["Get-ADPermission"] = "The stand-in could not read the entries.";

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains("Send As was removed in Exchange Online but NOT on-premises: the account's on-premises Send As entries could not be read", result.Message, StringComparison.Ordinal);
        Assert.Contains($"lets {Trustee} send as this mailbox from on-premises until it is removed. The Exchange Online removal was left in place", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Remove-ADPermission"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
    }

    [Theory]
    [InlineData("Send-As", false, false, false, true)]
    [InlineData("Send As", false, false, false, true)]
    [InlineData("send-as", false, false, true, true)]
    [InlineData("Send-As", true, false, false, false)]
    [InlineData("Send-As", false, true, false, true)]
    [InlineData("Send-As", false, true, true, false)]
    [InlineData("Receive-As", false, false, false, false)]
    public void AnOnPremisesRow_ShowsSendAs_OnlyWhenItAllowsIt_AndIsTheAccountsOwnWhenAsked(
        string right, bool deny, bool inherited, bool ownEntriesOnly, bool expected)
    {
        var row = new PSObject();
        row.Properties.Add(new PSNoteProperty("ExtendedRights", new ArrayList { right }));
        row.Properties.Add(new PSNoteProperty("Deny", deny));
        row.Properties.Add(new PSNoteProperty("IsInherited", inherited));

        var reading = MailboxPermissionService.OnPremReading([row]);

        Assert.Equal(expected, ownEntriesOnly ? reading.Allows : reading.Allows || reading.InheritedAllows);
        Assert.Equal(deny && right != "Receive-As", reading.Denies);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("None", true)]
    [InlineData("All", true)]
    [InlineData("SelfAndChildren", true)]
    [InlineData("Descendents", false)]
    [InlineData("descendents", false)]
    [InlineData("Children", false)]
    public void AnOnPremisesRow_ThatAppliesOnlyBelowTheAccount_IsNotCounted_AsAnAllowOrADeny(string? inheritanceType, bool counted)
    {
        PSObject Row(bool deny)
        {
            var row = new PSObject();
            row.Properties.Add(new PSNoteProperty("ExtendedRights", new ArrayList { "Send-As" }));
            row.Properties.Add(new PSNoteProperty("Deny", deny));
            row.Properties.Add(new PSNoteProperty("IsInherited", false));
            if (inheritanceType is not null)
                row.Properties.Add(new PSNoteProperty("InheritanceType", inheritanceType));
            return row;
        }

        var allow = MailboxPermissionService.OnPremReading([Row(deny: false)]);
        var deny = MailboxPermissionService.OnPremReading([Row(deny: true)]);

        Assert.Equal(counted, allow.Allows);
        Assert.Equal(counted, allow.Grants);
        Assert.Equal(counted, deny.Denies);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremisesEntryThatAppliesOnlyBelowTheAccount_IsNotReadAsInPlace_BeforeTheWrite_OrByTheReadBack(bool grant)
    {
        // The account carries an allow of the grantee's own that applies to the objects below it only. For a grant it is
        // not "already in place": the write is sent, and the read-back does not confirm a grant it cannot see. For a
        // removal there is no entry of the grantee's that applies to the account, so nothing is removed.
        _h.OnPremSendAsBelowOnly[OnPremEntry] = true;
        if (grant)
            _h.LostWrites["Add-ADPermission"] = true;
        else
            _h.SendAsEntries[ExoEntry] = true;

        var result = await Change(new Service(_h), grant, Synced(), Bound());

        var side = Side(result, SendAsSide.OnPremises);
        if (grant)
        {
            Assert.Single(_h.CallsTo("Add-ADPermission"));
            Assert.Equal(SendAsSideState.NotConfirmed, side.State);
            Assert.False(result.Success);
        }
        else
        {
            Assert.Empty(_h.CallsTo("Remove-ADPermission"));
            Assert.Equal(SendAsSideState.Unchanged, side.State);
            Assert.True(result.Success, result.Message);
        }
    }

    // ---- a Deny entry overrides a grant: the grant is not confirmed while one is there --------------------------------

    [Fact]
    public async Task AGrantExchangeOnlineAccepted_WithADenyEntryForTheGrantee_IsNotConfirmed_NamingTheDeny_AndIsReadOnce()
    {
        _h.SendAsDenies[ExoEntry] = true;
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains("Exchange Online accepted the grant, but a Deny entry for the grantee is on the mailbox and overrides it, so Send As is NOT confirmed in Exchange Online",
            result.Message, StringComparison.Ordinal);
        Assert.Empty(result.AppliedRights ?? []);
        Assert.Single(_h.CallsTo("Get-RecipientPermission")); // a Deny does not go away by waiting
        Assert.Empty(service.Pauses);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
    }

    [Fact]
    public async Task AGrantOnPremisesAccepted_WithADenyEntryForTheGrantee_IsNotConfirmed_NamingTheDeny()
    {
        _h.SendAsDenies[OnPremEntry] = true;
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains("Send As was granted in Exchange Online but is NOT confirmed on-premises: on-premises Exchange accepted the write, but a Deny entry for the grantee is on the account and overrides it.",
            result.Message, StringComparison.Ordinal);
        Assert.Equal(SendAsSideState.NotConfirmed, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(2, _h.CallsTo("Get-ADPermission").Count); // the read before the write, and one read-back: a Deny ends it
        Assert.Empty(service.Pauses);
    }

    // "Already in place" on-premises is the confirmation's own question: an entry of the grantee's own that is in effect.
    // One that is there and in doubt is not - the grant is written, and read back.
    [Theory]
    [InlineData("an allow of unreported inheritance beside an inherited Deny", true)]
    [InlineData("an allow written on the account beside an inherited Deny", false)]
    public async Task AnOnPremisesEntryThatIsInDoubt_IsNotAlreadyInPlace_SoTheGrantIsWritten_WhileOneInEffectIsLeftAsItIs(string entries, bool written)
    {
        _h.SendAsDenies[OnPremEntry] = ExchangeWriteHarness.InheritedDeny;
        if (written)
            _h.OnPremSendAsOfUnreportedInheritance[OnPremEntry] = true;
        else
            _h.SendAsEntries[OnPremEntry] = true;
        Assert.NotEmpty(entries);

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal(written ? 1 : 0, _h.CallsTo("Add-ADPermission").Count);
        Assert.Equal(written ? SendAsSideState.Confirmed : SendAsSideState.Unchanged, Side(result, SendAsSide.OnPremises).State);
    }

    // ---- a write Exchange Online accepted and the read-back does not confirm: not confirmed, never refused ------------

    [Theory]
    [InlineData(true, "not shown", true)]
    [InlineData(true, "not shown", false)]
    [InlineData(true, "a Deny", true)]
    [InlineData(true, "in doubt", true)]
    [InlineData(false, "not shown", true)]
    [InlineData(false, "not shown", false)]
    public async Task AWriteExchangeOnlineAccepted_ThatTheReadBackDoesNotConfirm_IsThatSideNotConfirmed_SaidAsWritten_AndTheOtherSideIsNotAttempted(
        bool grant, string how, bool synced)
    {
        // Nothing refused the write. What the read-back leaves open is whether the entry is in effect: the side is not
        // confirmed, the message says the entry was written and what to look at, and - as when the on-premises side
        // comes first and is not confirmed - the other side is not written on top of it.
        if (!grant)
        {
            _h.SendAsEntries[ExoEntry] = true;
            _h.SendAsEntries[OnPremEntry] = true;
        }
        switch (how)
        {
            case "not shown": _h.LostWrites[grant ? "Add-RecipientPermission" : "Remove-RecipientPermission"] = true; break;
            case "a Deny": _h.SendAsDenies[ExoEntry] = true; break;
            default:
                _h.LostWrites["Add-RecipientPermission"] = true;
                _h.SendAsInherited[ExoEntry] = true;
                _h.SendAsDenies[ExoEntry] = ExchangeWriteHarness.InheritedDeny;
                break;
        }
        var service = new Service(_h);

        var result = await Change(service, grant, synced ? Synced() : CloudOnly(), synced ? Bound() : null);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Empty(result.AppliedRights ?? []);
        // What Exchange established - the command was accepted - and what the read-back showed; never that an entry was
        // written, which the stand-in that drops the write shows is not known.
        Assert.Contains(grant ? "Exchange Online accepted the grant, but " : "Exchange Online accepted the removal, but ", result.Message, StringComparison.Ordinal);
        Assert.Contains("The command was accepted and " + how switch
        {
            "a Deny" => "the read-back shows the Deny: Send As is in effect only once that Deny entry is removed.",
            "in doubt" => "the read-back leaves it in doubt: check the Deny entry that puts it in doubt.",
            _ => grant
                ? "the entry does not show: check the mailbox's Send As entries in Exchange Online, where it may yet show."
                : "the entry still shows: check the mailbox's Send As entries in Exchange Online, where the entry may yet go.",
        }, result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(grant ? "The grant was written" : "The removal was written", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("refused", result.Message, StringComparison.OrdinalIgnoreCase);

        var cloud = Side(result, SendAsSide.ExchangeOnline);
        Assert.Equal(SendAsSideState.NotConfirmed, cloud.State);
        Assert.True(cloud.Attempted);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Null(MailboxPermissionService.HalfOwed(result));

        if (synced)
        {
            Assert.EndsWith("Nothing was written on-premises.", result.Message, StringComparison.Ordinal);
            var onPrem = Side(result, SendAsSide.OnPremises);
            Assert.Equal(SendAsSideState.NotAttempted, onPrem.State);
            Assert.Equal("the Exchange Online half was accepted and is not confirmed, so the on-premises half was not attempted", onPrem.Reason);
            Assert.Empty(_h.CallsTo("Invoke-Command"));
            Assert.Equal(0, service.Connects);
        }
        else
        {
            Assert.Single(result.SendAsSides!); // a cloud-only mailbox has the one side, and its row says what became of it
            Assert.DoesNotContain("on-premises", result.Message, StringComparison.Ordinal);
        }

        // The change's own row is the Exchange Online side's: Failed, as a side that is not confirmed is filed, and
        // marked as accepted and not confirmed - not as a write that side refused.
        var row = Assert.Single(Record(result, synced ? Synced() : CloudOnly()), r => r.GetProperty("action").GetString() == "AddSendAs");
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal("NotConfirmed", row.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.StartsWith("SendAs (Send As - Exchange Online: NOT confirmed (Exchange Online accepted the ", MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant),
            StringComparison.Ordinal);
    }

    // A grant Exchange Online answers as changing nothing - the entry already there - beside a Deny that overrides it:
    // Exchange's answer is kept, and nothing is said to have been accepted as a change or written.
    [Fact]
    public async Task AnExchangeOnlineGrantAnsweredAsChangingNothing_BesideADeny_KeepsThatAnswer_AndIsNotConfirmed()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsDenies[ExoEntry] = true;
        _h.Warnings["Add-RecipientPermission"] = "The appropriate access control entry is already present on the object.";

        var result = await Change(new Service(_h), grant: true, CloudOnly(), onPrem: null);

        Assert.False(result.Success);
        Assert.Contains("Exchange Online answered that the grant changed nothing, but a Deny entry for the grantee is on the mailbox and overrides it, so Send As is NOT confirmed "
            + "in Exchange Online. Exchange answered that nothing changed and the read-back shows the Deny: Send As is in effect only once that Deny entry is removed.",
            result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("accepted the grant", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("was written", result.Message, StringComparison.Ordinal);
        Assert.Equal(SendAsSideState.NotConfirmed, Side(result, SendAsSide.ExchangeOnline).State);
    }

    // A Deny need not name Send As to deny it: one that denies full control of the account, or every extended right on
    // it, is weighed by Windows before any allow. The read-back counts it, and so does the read before the write.
    [Theory]
    [InlineData(ExchangeWriteHarness.FullControlDeny, false)]
    [InlineData(ExchangeWriteHarness.AllExtendedRightsDeny, false)]
    [InlineData(ExchangeWriteHarness.FullControlDeny, true)]
    [InlineData(ExchangeWriteHarness.AllExtendedRightsDeny, true)]
    public async Task AGrantOnPremises_BesideADenyThatCarriesSendAsWithoutNamingIt_IsNotConfirmed_AndIsNeverAlreadyInPlace(string deny, bool entryAlreadyThere)
    {
        _h.SendAsDenies[OnPremEntry] = deny;
        if (entryAlreadyThere)
            _h.SendAsEntries[OnPremEntry] = true; // the grantee's own named entry, which the Deny overrides
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains("Send As was granted in Exchange Online but is NOT confirmed on-premises: on-premises Exchange accepted the write, but a Deny entry for the grantee is on the account and overrides it.",
            result.Message, StringComparison.Ordinal);
        Assert.Equal(SendAsSideState.NotConfirmed, Side(result, SendAsSide.OnPremises).State);
        Assert.Single(_h.CallsTo("Add-ADPermission")); // not "already in place": the Deny stands against the entry
        Assert.Equal(2, _h.CallsTo("Get-ADPermission").Count); // a Deny ends the read-back at once
        Assert.Empty(service.Pauses);
    }

    [Theory]
    [InlineData("GenericAll", true, true)]
    [InlineData("ExtendedRight", true, true)]
    [InlineData("983551", true, true)] // full control by its number
    [InlineData("GenericAll", false, false)] // an allow through full control is not the entry this change writes
    [InlineData("ReadProperty", true, false)] // a Deny of something that carries no Send As
    public void AnOnPremisesRowThatNamesNoExtendedRight_CountsAsADenyWhenItCarriesSendAs_AndNeverAsThisChangesAllow(string accessRights, bool deny, bool counted)
    {
        PSObject Row(string? inheritanceType = null)
        {
            var row = new PSObject();
            row.Properties.Add(new PSNoteProperty("AccessRights", new ArrayList { accessRights }));
            row.Properties.Add(new PSNoteProperty("ExtendedRights", null));
            row.Properties.Add(new PSNoteProperty("Deny", deny));
            row.Properties.Add(new PSNoteProperty("IsInherited", false));
            if (inheritanceType is not null)
                row.Properties.Add(new PSNoteProperty("InheritanceType", inheritanceType));
            return row;
        }
        var named = new PSObject();
        named.Properties.Add(new PSNoteProperty("ExtendedRights", new ArrayList { "Send-As" }));
        named.Properties.Add(new PSNoteProperty("Deny", false));
        named.Properties.Add(new PSNoteProperty("IsInherited", false));

        var alone = MailboxPermissionService.OnPremReading([Row()]);
        var besideTheNamedAllow = MailboxPermissionService.OnPremReading([named, Row()]);
        var belowTheAccountOnly = MailboxPermissionService.OnPremReading([named, Row("Descendents")]);

        Assert.False(alone.Allows);
        Assert.False(alone.Grants);
        Assert.Equal(deny && counted, alone.Denies);
        Assert.Equal(!(deny && counted), besideTheNamedAllow.Grants);
        Assert.True(belowTheAccountOnly.Grants); // an entry that applies only below the account denies nothing on it
    }

    // ---- a removal that leaves an inherited entry says so, and is not failed for it ------------------------------------

    [Fact]
    public async Task ARemoval_ThatLeavesAnInheritedEntryOnEachSide_SaysSoForEachSide_AndIsStillASuccess()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsEntries[OnPremEntry] = true;
        _h.SendAsInherited[ExoEntry] = true;
        _h.SendAsInherited[OnPremEntry] = true;

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal($"SendAs rights removed for {Trustee} on {Typed}. Send As - "
            + "Exchange Online: removed and confirmed, but an inherited entry still grants Send As; "
            + "on-premises: removed and confirmed, but an inherited entry still grants Send As.", result.Message);
        Assert.Equal(MailboxPermissionService.InheritedEntryStillGrants, Side(result, SendAsSide.ExchangeOnline).Note);
        Assert.Equal(MailboxPermissionService.InheritedEntryStillGrants, Side(result, SendAsSide.OnPremises).Note);

        var rows = Record(result, Synced());
        Assert.All(rows, row => Assert.Equal(MailboxPermissionService.InheritedEntryStillGrants,
            row.GetProperty(MailboxPermissionService.SendAsSideNoteAuditKey).GetString()));
    }

    [Fact]
    public async Task ARemoval_WhereTheOnPremisesEntryWasNotThere_ButAnInheritedOneIs_SaysSo()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsInherited[OnPremEntry] = true;

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Empty(_h.CallsTo("Remove-ADPermission"));
        Assert.Contains("on-premises: was not there, nothing changed, but an inherited entry still grants Send As.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Exchange Online: removed and confirmed, but", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARemovalOnACloudOnlyMailbox_ThatLeavesAnInheritedEntry_SaysSoInItsMessage()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsInherited[ExoEntry] = true;

        var result = await Change(new Service(_h), grant: false, CloudOnly(), onPrem: null);

        Assert.True(result.Success, result.Message);
        Assert.Equal($"SendAs rights removed for {Trustee} on {Typed}. Note: an inherited entry still grants Send As in Exchange Online, so {Trustee} can still send as this mailbox.",
            result.Message);
    }

    // The grantee and the owner are told what is true of a removal that leaves an inherited entry: the entry on the
    // mailbox went, and the right did not. The administrators' mail and the row say the same.
    [Theory]
    [InlineData("both sides", "")]
    [InlineData("on-premises only", " (on-premises)")]
    [InlineData("a cloud-only mailbox", "")]
    public async Task ARemoval_ThatLeavesAnInheritedEntry_TellsThePeopleTheEntryWasRemoved_AndThatTheyCanStillSend_NeverOnlyRemoved(string where, string side)
    {
        var cloudOnly = where == "a cloud-only mailbox";
        _h.SendAsEntries[ExoEntry] = true;
        if (where != "on-premises only")
            _h.SendAsInherited[ExoEntry] = true;
        if (!cloudOnly)
        {
            _h.SendAsEntries[OnPremEntry] = true;
            _h.SendAsInherited[OnPremEntry] = true;
        }

        var result = await Change(new Service(_h), grant: false, cloudOnly ? CloudOnly() : Synced(), cloudOnly ? null : Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal([$"SendAs - the entry on the mailbox was removed, but an inherited entry still allows sending as this mailbox{side}"],
            MailboxPermissionService.RightsToTellPeopleOf(result.ChangedRights, result, grant: false));

        // The administrators' mail, and the change's own row, say it of the side.
        Assert.Contains("but an inherited entry still grants Send As", MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant: false), StringComparison.Ordinal);
        if (where != "on-premises only")
        {
            var row = Assert.Single(Record(result, cloudOnly ? CloudOnly() : Synced()), r => r.GetProperty("action").GetString() == "AddSendAs");
            Assert.Equal(MailboxPermissionService.InheritedEntryStillGrants, row.GetProperty(MailboxPermissionService.SendAsSideNoteAuditKey).GetString());
        }
    }

    // An inherited allow beside an inherited Deny may still let the grantee send: which of the two wins the rows do not
    // say. A removal that leaves that says the doubt - on the side, to the people, and on a cloud-only mailbox.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ARemoval_ThatLeavesAnInheritedEntryInDoubt_SaysTheDoubt_OnTheSide_AndToThePeople(bool synced, bool entryWasThere)
    {
        const string doubt = "an inherited entry may still grant Send As (an inherited Deny may override it)";
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsInherited[ExoEntry] = true;
        _h.SendAsDenies[ExoEntry] = ExchangeWriteHarness.InheritedDeny;
        if (synced)
        {
            if (entryWasThere)
                _h.SendAsEntries[OnPremEntry] = true;
            _h.SendAsInherited[OnPremEntry] = true;
            _h.SendAsDenies[OnPremEntry] = ExchangeWriteHarness.InheritedDeny;
        }

        var result = await Change(new Service(_h), grant: false, synced ? Synced() : CloudOnly(), synced ? Bound() : null);

        Assert.True(result.Success, result.Message);
        Assert.Equal(doubt, Side(result, SendAsSide.ExchangeOnline).Note);
        Assert.Equal(SendAsInherited.MayStillGrant, Side(result, SendAsSide.ExchangeOnline).Inherited);
        Assert.Equal([$"SendAs{(synced && !entryWasThere ? " (removed in Exchange Online; already absent on-premises)" : "")} - "
            + "the entry on the mailbox was removed, but an inherited entry may still allow sending as this mailbox"],
            MailboxPermissionService.RightsToTellPeopleOf(result.ChangedRights, result, grant: false));
        if (synced)
        {
            Assert.Contains($"on-premises: {(entryWasThere ? "removed and confirmed" : "was not there, nothing changed")}, but {doubt}", result.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.EndsWith($"Note: {doubt} in Exchange Online, so {Trustee} may still be able to send as this mailbox.", result.Message, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("still grants", result.Message, StringComparison.Ordinal);
    }

    // Full control of the account lets its holder send as the mailbox. A removal of the named entry does not take it,
    // and whether the named entry is gone is what decides the removal: what still grants is said beside it.
    [Fact]
    public async Task ARemovalOnPremises_ThatLeavesAnInheritedFullControlAllow_IsASuccess_AndSaysTheGranteeCanStillSend()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsEntries[OnPremEntry] = true;
        _h.SendAsInherited[OnPremEntry] = ExchangeWriteHarness.InheritedFullControl;

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo("Remove-ADPermission"));
        var onPrem = Side(result, SendAsSide.OnPremises);
        Assert.Equal((SendAsSideState.Confirmed, SendAsInherited.StillGrants, MailboxPermissionService.WiderRightStillGrants), (onPrem.State, onPrem.Inherited, onPrem.Note));
        Assert.Contains($"on-premises: removed and confirmed, but {MailboxPermissionService.WiderRightStillGrants}.", result.Message, StringComparison.Ordinal);
        Assert.Equal(["SendAs - the entry on the mailbox was removed, but an entry giving wider rights still allows sending as this mailbox (on-premises)"],
            MailboxPermissionService.RightsToTellPeopleOf(result.ChangedRights, result, grant: false));
    }

    // Two sides that leave different things are told apart: one where the grantee can still send, one where they may.
    [Fact]
    public async Task ARemoval_WhoseSidesLeaveDifferentInheritedOutcomes_TellsEachSideItsOwn()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsInherited[ExoEntry] = true;
        _h.SendAsEntries[OnPremEntry] = true;
        _h.SendAsInherited[OnPremEntry] = true;
        _h.SendAsDenies[OnPremEntry] = ExchangeWriteHarness.InheritedDeny;

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal(["SendAs - the entry on the mailbox was removed, but an inherited entry still allows sending as this mailbox (in Exchange Online), "
            + "and an inherited entry may still allow sending as this mailbox (on-premises)"],
            MailboxPermissionService.RightsToTellPeopleOf(result.ChangedRights, result, grant: false));
    }

    // A removal confirmed on the first side that leaves an inherited entry there, and is not confirmed on the second:
    // nobody is told the access ended on the first side. The result, the follow-up and both people's mails say the
    // entry went and the grantee can still send from there.
    [Fact]
    public async Task ARemoval_ThatLeavesAnInheritedEntryOnTheFirstSide_AndIsNotConfirmedOnTheSecond_NeverSaysTheFirstSideRemovedTheAccess()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsInherited[ExoEntry] = true;
        _h.SendAsEntries[OnPremEntry] = true;
        _h.LostWrites["Remove-ADPermission"] = true;

        var (email, result) = await Notified(new Service(_h), grant: false, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal(SendAsSideState.NotConfirmed, Side(result, SendAsSide.OnPremises).State);
        Assert.Contains("The Send As entry was removed in Exchange Online but is NOT confirmed on-premises: ", result.Message, StringComparison.Ordinal);
        Assert.Contains($"Note: {MailboxPermissionService.InheritedEntryStillGrants} in Exchange Online, so {Trustee} can still send as this mailbox from Exchange Online.",
            result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Send As was removed", result.Message, StringComparison.Ordinal);

        Assert.Equal(HalfAppliedMails, Sent(email));
        var followUp = Assert.Single(email.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendHalfOwedAdminNotificationAsync").GetArguments();
        Assert.Equal(SendAsInherited.StillGrants, followUp[12]);
        await email.Received(1).SendHalfAppliedUserNotificationAsync(Trustee, Typed, ExchangeWriteHarness.OperatorLogonName, false, false, true, SendAsInherited.StillGrants);
        await email.Received(1).SendHalfAppliedOwnerNotificationAsync(Typed, Trustee, ExchangeWriteHarness.OperatorLogonName, false, false, true, SendAsInherited.StillGrants);

        var (adminSubject, adminBody) = EmailService.HalfOwedAdminMail("CONTOSO\\operator", "10.0.0.5", "shared@contoso.test", "jdoe@contoso.test", false,
            "on-premises: NOT confirmed", "INC100", owed: SendAsOwed.WrittenNotConfirmed, settledSideStillAllows: SendAsInherited.StillGrants);
        var (userSubject, userBody) = EmailService.HalfAppliedUserMail("shared@contoso.test", "CONTOSO\\operator", false, false, true, SendAsInherited.StillGrants);
        var (ownerSubject, ownerBody) = EmailService.HalfAppliedOwnerMail("jdoe@contoso.test", "CONTOSO\\operator", false, false, true, SendAsInherited.StillGrants);
        Assert.Contains("Send As entry removed in Exchange Online and still allowed there", adminSubject, StringComparison.Ordinal);
        Assert.Contains("for jdoe@contoso.test had its own entry removed in Exchange Online and confirmed,", adminBody, StringComparison.Ordinal);
        Assert.Contains("An entry the removal does not take - inherited, or for a wider right - still lets jdoe@contoso.test send as the mailbox from a cloud mailbox.",
            adminBody, StringComparison.Ordinal);
        Assert.Contains("Your own Send As entry on the mailbox below has been removed in Exchange Online, but another entry there still allows you to send as this mailbox "
            + "from a cloud (Exchange Online) mailbox.", userBody, StringComparison.Ordinal);
        Assert.Contains("The Send As entry for jdoe@contoso.test on your mailbox has been removed in Exchange Online, but another entry there still lets them send as your "
            + "mailbox from a cloud (Exchange Online) mailbox.", ownerBody, StringComparison.Ordinal);
        Assert.All(new[] { adminSubject, adminBody, userSubject, userBody, ownerSubject, ownerBody }, said =>
        {
            Assert.DoesNotContain("Send As access to the mailbox below has been removed", said, StringComparison.Ordinal);
            Assert.DoesNotContain("Send As on your mailbox has been removed", said, StringComparison.Ordinal);
            Assert.DoesNotContain("was removed in Exchange Online and confirmed", said, StringComparison.Ordinal);
            Assert.DoesNotContain("Access to Your Mailbox Has Been Removed", said, StringComparison.Ordinal);
            Assert.DoesNotContain("Mailbox Access Removed", said, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task ARemoval_ThatLeavesNoInheritedEntry_TellsThePeopleOfTheRightAsBefore()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsEntries[OnPremEntry] = true;
        var both = await Change(new Service(_h), grant: false, Synced(), Bound());
        Assert.Equal(["SendAs"], MailboxPermissionService.RightsToTellPeopleOf(both.ChangedRights, both, grant: false));

        _h.SendAsEntries[ExoEntry] = true;
        var cloudOnly = await Change(new Service(_h), grant: false, CloudOnly(), onPrem: null);
        Assert.Null(cloudOnly.SendAsSides);
        Assert.Equal(["SendAs"], MailboxPermissionService.RightsToTellPeopleOf(cloudOnly.ChangedRights, cloudOnly, grant: false));
    }

    [Fact]
    public async Task ARemoval_ThatLeavesNoInheritedEntry_SaysNothingOfOne_AndAnInheritedEntryUnderADenyIsNotOne()
    {
        _h.SendAsEntries[ExoEntry] = true;
        _h.SendAsEntries[OnPremEntry] = true;
        _h.SendAsInherited[OnPremEntry] = true;
        _h.SendAsDenies[OnPremEntry] = true;

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain("inherited", result.Message, StringComparison.Ordinal);
    }

    // ---- an Exchange Online write that threw may still have taken: it is read before it is called failed -----------

    [Fact]
    public async Task AnExchangeOnlineWriteThatThrew_AndCannotBeReadBack_IsUnknown_NotFailed()
    {
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The stand-in gave up waiting for its answer.");
        _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";

        var result = await Change(new Service(_h), grant: true, CloudOnly(), onPrem: null);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.Contains("and whether it took could not be read back: The stand-in could not read the permissions.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("on-premises", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExchangeOnlineWriteExchangeRefused_ThatTheMailboxDoesNotShow_IsStillAFailedRight_ReadAsPatientlyAsAnAcceptedWrite()
    {
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");
        var service = new Service(_h);

        var result = await Change(service, grant: true, CloudOnly(), onPrem: null);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Contains("The trustee is not valid for the stand-in", result.Message, StringComparison.Ordinal);
        // One immediate read can miss a change the refusal followed: it is read three times before it is called failed.
        Assert.Equal(MailboxPermissionService.ReadBackAttempts, _h.CallsTo("Get-RecipientPermission").Count);
        Assert.Equal([MailboxPermissionService.ReadBackInterval, MailboxPermissionService.ReadBackInterval], service.Pauses);
        Assert.Single(_h.CallsTo("Add-RecipientPermission"));
    }

    [Fact]
    public async Task AnExchangeOnlineWriteExchangeRefused_ThatShowsOnlyOnALaterRead_IsInPlace_NotFailed()
    {
        // The refusal followed a change that was made - the module sent the request again, say - and the first read
        // back is stale.
        _h.FailsAfterApplying["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The stand-in gave up waiting for its answer.");
        _h.StaleReads["Get-RecipientPermission"] = 1;
        _h.StaleReadsShow["Get-RecipientPermission"] = false;
        var service = new Service(_h);

        var result = await Change(service, grant: true, CloudOnly(), onPrem: null);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, _h.CallsTo("Get-RecipientPermission").Count);
        Assert.Equal([MailboxPermissionService.ReadBackInterval], service.Pauses);
        // Found in place after an error is its own outcome, on a cloud-only mailbox as on a synced one. The banner: in
        // place, the error, not known whether this change made it so - never "granted".
        var note = MailboxPermissionService.InPlaceAfterError(granted: true, "The stand-in gave up waiting for its answer");
        Assert.Equal($"SendAs for {Trustee} on {Typed}: {note}.", result.Message);
        Assert.DoesNotContain("has been granted", result.Message, StringComparison.Ordinal);
        Assert.Equal(["SendAs"], result.UnchangedRights);
        Assert.Empty(result.ChangedRights);

        // The record: the change's own row names the side, its state and the note that keeps the error.
        var side = Assert.Single(result.SendAsSides!);
        Assert.True(side.FoundAfterError);
        var row = MailboxPermissionService.WithExchangeOnlineSendAsSide(null, result)!;
        Assert.Equal(nameof(SendAsSideState.Unchanged), row[MailboxPermissionService.SendAsSideStateAuditKey]);
        Assert.Equal(note, row[MailboxPermissionService.SendAsSideNoteAuditKey]);

        // The mails: the people are told nothing of it, and the administrators' rights line says so, with the error.
        Assert.Empty(MailboxPermissionService.RightsToTellPeopleOf(["SendAs"], result, grant: true));
        var rights = MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant: true);
        Assert.Contains(note, rights, StringComparison.Ordinal);
        Assert.EndsWith($" {MailboxPermissionService.PeopleNotToldOfAFoundSide})", rights, StringComparison.Ordinal);
    }

    // ---- an error that names no refusal says nothing of whether the write took: the mailbox decides, read patiently ----

    /// <summary>An error with no refusal named in it and no ids of a response: what a request that got no answer leaves.</summary>
    private const string NamesNoRefusal = "A server side error has occurred because of which the operation could not be completed. Please try again after some time.";

    private const string ReturnedNoRefusal = "that does not show whether it took (A server side error has occurred because of which the operation could not be completed. Please try again after some time)";

    // Whatever the error - Exchange's refusal, or one that names none - a write the mailbox then shows as asked is in
    // place: said as found, never as granted or removed by this change, with the error kept; and the other side is written.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task AnExchangeOnlineWriteThatReturnedAnError_ThatTheMailboxShows_IsInPlace_SaidAsFound_WithTheErrorKept_AndOnPremisesIsWritten(bool grant, bool refused)
    {
        if (!grant)
        {
            _h.SendAsEntries[ExoEntry] = true;
            _h.SendAsEntries[OnPremEntry] = true;
        }
        var command = grant ? "Add-RecipientPermission" : "Remove-RecipientPermission";
        const string refusal = "The stand-in gave up waiting for its answer.";
        _h.FailsAfterApplying[command] = refused ? ExchangeWriteHarness.Refused(refusal) : NamesNoRefusal;
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.False(result.Unconfirmed);
        Assert.Single(_h.CallsTo(command)); // read, never written again
        Assert.Single(_h.CallsTo("Get-RecipientPermission"));
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(grant, _h.SendAsEntries.ContainsKey(OnPremEntry));

        // The Exchange Online side: as a side that had nothing to change is handled, and said as it was found.
        var side = Side(result, SendAsSide.ExchangeOnline);
        var error = (refused ? refusal : NamesNoRefusal).TrimEnd('.');
        Assert.Equal(SendAsSideState.Unchanged, side.State);
        Assert.True(side.FoundAfterError);
        Assert.True(side.Attempted);
        Assert.Equal(MailboxPermissionService.InPlaceAfterError(grant, error), side.Note);
        Assert.Equal($"Exchange Online: {(grant ? "in place" : "not there")}, but Exchange Online returned an error for the {(grant ? "grant" : "removal")} ({error}); "
            + $"read back, Send As is {(grant ? "in place" : "not there")} in Exchange Online, and whether this change made it so is not known", side.Describe(grant));
        // The people are told of what this change did: the on-premises half alone. The other half is said as it is
        // now - never as "already" so, which nothing shows.
        Assert.Equal([$"SendAs ({(grant ? "completed" : "removed")} on-premises; {(grant ? "in place" : "absent")} in Exchange Online)"],
            MailboxPermissionService.RightsToTellPeopleOf(["SendAs"], result, grant));
    }

    // The Exchange Online half found in place after an error, and the on-premises half already as asked: nothing shows
    // that this change granted or removed anything, so the message leads with what was found, as on a cloud-only mailbox.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineSideFoundInPlaceAfterAnError_WithTheOnPremisesSideAlreadyAsAsked_LeadsWithWhatWasFound_NeverGrantedOrRemoved(bool grant)
    {
        _h.SendAsEntries[grant ? OnPremEntry : ExoEntry] = true; // a grant already in place on-premises; a removal with nothing there
        var command = grant ? "Add-RecipientPermission" : "Remove-RecipientPermission";
        _h.FailsAfterApplying[command] = NamesNoRefusal;

        var result = await Change(new Service(_h), grant, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal(SendAsSideState.Unchanged, Side(result, SendAsSide.OnPremises).State);
        Assert.True(Side(result, SendAsSide.ExchangeOnline).FoundAfterError);
        var note = MailboxPermissionService.InPlaceAfterError(grant, NamesNoRefusal.TrimEnd('.'));
        Assert.StartsWith($"SendAs for {Trustee} on {Typed}: {note}.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(grant ? "has been granted" : "rights removed", result.Message, StringComparison.Ordinal);
        Assert.Equal(result.Message, MailboxPermissionService.BulkRowMessage(result, Trustee, Typed, grant));
    }

    // The Exchange Online half found in place after an error, and the on-premises half then refused: the follow-up
    // says the first half as found - not as written, not as already there - and why the people were not told.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExchangeOnlineFoundInPlaceAfterAnError_AndOnPremisesNotDone_TheFollowUpSaysItAsFound_AndThePeopleAreNotTold(bool grant)
    {
        if (!grant)
        {
            _h.SendAsEntries[ExoEntry] = true;
            _h.SendAsEntries[OnPremEntry] = true;
        }
        _h.FailsAfterApplying[grant ? "Add-RecipientPermission" : "Remove-RecipientPermission"] = ExchangeWriteHarness.Refused("The stand-in gave up waiting for its answer.");
        _h.Failures[grant ? "Add-ADPermission" : "Remove-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");

        var (email, result) = await Notified(new Service(_h), grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.True(Side(result, SendAsSide.ExchangeOnline).FoundAfterError);
        Assert.Equal(["SendHalfOwedAdminNotificationAsync"], Sent(email));
        Assert.Equal(MailboxPermissionService.PeopleNotToldFoundAfterError, FollowUpSaidOfThePeople(email));
        var followUp = Assert.Single(email.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendHalfOwedAdminNotificationAsync").GetArguments();
        Assert.Equal(true, followUp[10]); // found after an error: its own sentence in the mail

        var (subject, body) = EmailService.HalfOwedAdminMail(ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, Trustee, grant, "on-premises: FAILED",
            "INC100", MailboxPermissionService.PeopleNotToldFoundAfterError, exchangeOnlineOwed: false, settledSideUnchanged: true, settledSideFoundAfterError: true);
        Assert.Contains($"Send As {(grant ? "in place" : "absent")} in Exchange Online, on-premises half owed", subject, StringComparison.Ordinal);
        Assert.Contains($"is {(grant ? "in place" : "absent")} in Exchange Online, where Exchange returned an error for the write and whether this change made it so is not known,", body, StringComparison.Ordinal);
        Assert.Contains("have NOT been told: " + MailboxPermissionService.PeopleNotToldFoundAfterError, body, StringComparison.Ordinal);
        foreach (var untrue in new[] { "already in place", "already absent", "wrote nothing", "removed nothing", "and confirmed" })
            Assert.DoesNotContain(untrue, body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineWriteWhoseErrorNamesNoRefusal_ThatTheMailboxDoesNotShow_IsUnknown_NeverFailed_ReadAsPatientlyAsAnAcceptedWrite(bool grant)
    {
        if (!grant)
        {
            _h.SendAsEntries[ExoEntry] = true;
            _h.SendAsEntries[OnPremEntry] = true;
        }
        var command = grant ? "Add-RecipientPermission" : "Remove-RecipientPermission";
        _h.Failures[command] = NamesNoRefusal;
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.Equal(["SendAs"], result.UnconfirmedRights);
        Assert.Contains($"Exchange Online returned an error for the {(grant ? "grant" : "removal")} {ReturnedNoRefusal}, and reading it back "
            + $"{(grant ? "does not show Send As in place" : "still shows the entry")}. Nothing was written on-premises.", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo(command));
        Assert.Equal(MailboxPermissionService.ReadBackAttempts, _h.CallsTo("Get-RecipientPermission").Count);
        Assert.Equal([MailboxPermissionService.ReadBackInterval, MailboxPermissionService.ReadBackInterval], service.Pauses);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.Unknown, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
    }

    [Fact]
    public async Task AnExchangeOnlineWriteWhoseErrorNamesNoRefusal_ThatShowsOnlyOnALaterRead_IsInPlace()
    {
        _h.FailsAfterApplying["Add-RecipientPermission"] = NamesNoRefusal;
        _h.StaleReads["Get-RecipientPermission"] = 1;
        _h.StaleReadsShow["Get-RecipientPermission"] = false;
        var service = new Service(_h);

        var result = await Change(service, grant: true, CloudOnly(), onPrem: null);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, _h.CallsTo("Get-RecipientPermission").Count);
        Assert.Equal([MailboxPermissionService.ReadBackInterval], service.Pauses);
    }

    [Fact]
    public async Task AnExchangeOnlineWriteWhoseErrorNamesNoRefusal_AndCannotBeReadBack_IsUnknown_NotFailed()
    {
        _h.Failures["Add-RecipientPermission"] = NamesNoRefusal;
        _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";

        var result = await Change(new Service(_h), grant: true, CloudOnly(), onPrem: null);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.Contains($"Exchange Online returned an error for the grant {ReturnedNoRefusal}, and it could not be read back: The stand-in could not read the permissions.",
            result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("on-premises", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExchangeOnlineGrantWhoseErrorNamesNoRefusal_WithADenyEntryForTheGrantee_IsUnknown_NamingTheDeny_AndIsReadOnce()
    {
        _h.Failures["Add-RecipientPermission"] = NamesNoRefusal;
        _h.SendAsDenies[ExoEntry] = true;
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.True(result.Unconfirmed, result.Message);
        Assert.Contains($"Exchange Online returned an error for the grant {ReturnedNoRefusal}, and reading it back shows a Deny entry for the grantee, which overrides a grant. "
            + "Nothing was written on-premises.", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Get-RecipientPermission")); // a Deny does not go away by waiting
        Assert.Empty(service.Pauses);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
    }

    // ---- Exchange Online has the right and on-premises does not: who is mailed (owner ruling 2026-11-12) -----------

    private static readonly string[] HalfAppliedMails =
        ["SendHalfOwedAdminNotificationAsync", "SendHalfAppliedUserNotificationAsync", "SendHalfAppliedOwnerNotificationAsync"];

    /// <summary>A stand-in mail service; user notifications on unless told otherwise, as the setting the real one reads.</summary>
    private EmailService Mail(bool notifyUsers = true)
    {
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        email.UserNotificationsEnabled.Returns(notifyUsers);
        return email;
    }

    private async Task<(EmailService Email, PermissionResult Result)> Notified(Service service, bool grant, ValidatedMailbox mailbox, SendAsOnPrem? onPrem,
        bool notifyUsers = true)
    {
        var email = Mail(notifyUsers);
        var result = await Change(service, grant, mailbox, onPrem);
        await MailboxPermissionService.NotifyHalfOwedAsync(email, result, ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, Trustee,
            grant, "INC100", NullLogger.Instance);
        return (email, result);
    }

    private static List<string> Sent(EmailService email) =>
        email.ReceivedCalls().Select(call => call.GetMethodInfo().Name).Where(HalfAppliedMails.Contains).ToList();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExchangeOnlineConfirmed_AndOnPremisesNotDone_StaysFailed_AndMailsTheAdminsAFollowUp_TheGranteeAndTheOwner(bool grant)
    {
        if (!grant)
        {
            _h.SendAsEntries[ExoEntry] = true;
            _h.SendAsEntries[OnPremEntry] = true;
        }
        _h.Failures[grant ? "Add-ADPermission" : "Remove-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");

        var (email, result) = await Notified(new Service(_h), grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Empty(result.AppliedRights ?? []); // the record and the Partial wording are as they were
        Assert.Equal(["SendAs"], result.HalfAppliedRights);
        Assert.Equal(HalfAppliedMails, Sent(email));
        await email.Received(1).SendHalfOwedAdminNotificationAsync(ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", Typed, Trustee, grant,
            Arg.Is<string>(reason => reason.StartsWith("on-premises: FAILED (Access is denied for the stand-in", StringComparison.Ordinal)), "INC100",
            Arg.Is<string?>(notTold => notTold == null)); // they are mailed, and the follow-up says so
        await email.Received(1).SendHalfAppliedUserNotificationAsync(Trustee, Typed, ExchangeWriteHarness.OperatorLogonName, grant);
        await email.Received(1).SendHalfAppliedOwnerNotificationAsync(Typed, Trustee, ExchangeWriteHarness.OperatorLogonName, grant);
    }

    [Fact]
    public async Task BothSidesConfirmed_SendNoneOfTheHalfAppliedMails()
    {
        var (email, result) = await Notified(new Service(_h), grant: true, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Empty(Sent(email));
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("not read back")]
    [InlineData("refused and not read back")]
    [InlineData("not shown")]
    public async Task AnExchangeOnlineHalfThatIsNotConfirmed_MailsNobody(string how)
    {
        switch (how)
        {
            case "refused": _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in."); break;
            case "not read back": _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions."; break;
            case "refused and not read back":
                _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The stand-in gave up waiting for its answer.");
                _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";
                break;
            default: _h.LostWrites["Add-RecipientPermission"] = true; break;
        }

        var (email, result) = await Notified(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Empty(Sent(email));
    }

    [Fact]
    public async Task AnOnPremisesHalfWhoseOutcomeIsUnknown_MailsTheAdminsTheFollowUp_AndNotThePeople()
    {
        _h.OnPremTransportFailures["Add-ADPermission"] = "Processing data from the stand-in server failed.";

        var (email, result) = await Notified(new Service(_h), grant: true, Synced(), Bound());

        Assert.True(result.Unconfirmed);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Equal(["SendHalfOwedAdminNotificationAsync"], Sent(email));
        Assert.Equal(MailboxPermissionService.PeopleNotToldOutcomeUnknown, FollowUpSaidOfThePeople(email));
    }

    /// <summary>What the one follow-up sent was told of the grantee and the owner: null when they were mailed, else why not.</summary>
    private static string? FollowUpSaidOfThePeople(EmailService email) =>
        (string?)Assert.Single(email.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendHalfOwedAdminNotificationAsync").GetArguments()[7];

    [Fact]
    public async Task WithUserNotificationsSwitchedOff_TheFollowUpSaysThePeopleWereNotTold_AndTheyAreNotMailed()
    {
        _h.Failures["Add-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");

        var (email, result) = await Notified(new Service(_h), grant: true, Synced(), Bound(), notifyUsers: false);

        Assert.Equal(["SendAs"], result.HalfAppliedRights);
        Assert.Equal(["SendHalfOwedAdminNotificationAsync"], Sent(email));
        Assert.Equal(MailboxPermissionService.PeopleNotToldNotificationsOff, FollowUpSaidOfThePeople(email));
    }

    [Theory]
    [InlineData(null, "The grantee and the mailbox owner have been told that the on-premises part is pending.")]
    [InlineData(MailboxPermissionService.PeopleNotToldOutcomeUnknown, "The grantee and the mailbox owner have NOT been told: the on-premises outcome is not yet known.")]
    [InlineData(MailboxPermissionService.PeopleNotToldAlreadyInPlace, "The grantee and the mailbox owner have NOT been told: the Exchange Online half was already in place, so nothing changed for them.")]
    [InlineData(MailboxPermissionService.PeopleNotToldNotificationsOff, "The grantee and the mailbox owner have NOT been told: user notifications are switched off.")]
    public void TheFollowUp_SaysOfTheGranteeAndTheOwner_OnlyWhatIsTrue(string? notTold, string sentence)
    {
        var (_, body) = EmailService.HalfOwedAdminMail("CONTOSO\\operator", "10.0.0.5", "shared@contoso.test", "jdoe@contoso.test", true,
            "on-premises: FAILED (Access is denied)", "INC100", notTold);

        Assert.Contains(sentence, body, StringComparison.Ordinal);
        Assert.Equal(notTold is null, body.Contains("have been told", StringComparison.Ordinal));
        Assert.Equal(notTold is not null, body.Contains("have NOT been told", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnExchangeOnlineHalfThatWasAlreadyInPlace_MailsTheAdminsTheFollowUp_AndNotThePeopleAgain()
    {
        // Exchange answers a grant already in place with a warning and no error. The module reads a warning that names the
        // access control entry and says it is already present as "nothing changed" (ExchangeNoChangeWarning); this is one.
        const string alreadyThere = "The appropriate access control entry is already present on the object.";
        Assert.True(ExchangeNoChangeWarning.SaysNothingChanged([alreadyThere]));
        _h.SendAsEntries[ExoEntry] = true;
        _h.Warnings["Add-RecipientPermission"] = alreadyThere;
        _h.Failures["Add-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");

        var (email, result) = await Notified(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal(SendAsSideState.Unchanged, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.Failed, Side(result, SendAsSide.OnPremises).State);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Equal(["SendHalfOwedAdminNotificationAsync"], Sent(email));
        Assert.Equal(MailboxPermissionService.PeopleNotToldAlreadyInPlace, FollowUpSaidOfThePeople(email));
    }

    [Fact]
    public async Task AnExchangeOnlineHalfThatWasAlreadyAbsent_SaysAbsentOfARemoval_NeverInPlace()
    {
        _h.SendAsEntries[OnPremEntry] = true;
        _h.Warnings["Remove-RecipientPermission"] = "Can't remove the access control entry on the object because the ACE isn't present.";
        _h.Failures["Remove-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");

        var (email, result) = await Notified(new Service(_h), grant: false, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal(SendAsSideState.Unchanged, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.Failed, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(["SendHalfOwedAdminNotificationAsync"], Sent(email));
        Assert.Equal("the Exchange Online half was already absent, so nothing changed for them", FollowUpSaidOfThePeople(email));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineSideThatHadNothingToChange_IsSaidAsItWasFound_NeverAsGrantedRemovedOrConfirmed_InTheMessageAndTheFollowUp(bool grant)
    {
        if (grant)
        {
            _h.SendAsEntries[ExoEntry] = true;
            _h.Warnings["Add-RecipientPermission"] = "The appropriate access control entry is already present on the object.";
        }
        else
        {
            _h.SendAsEntries[OnPremEntry] = true;
            _h.Warnings["Remove-RecipientPermission"] = "Can't remove the access control entry on the object because the ACE isn't present.";
        }
        _h.Failures[grant ? "Add-ADPermission" : "Remove-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");

        var (email, result) = await Notified(new Service(_h), grant, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal(SendAsSideState.Unchanged, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.Failed, Side(result, SendAsSide.OnPremises).State);
        Assert.EndsWith(grant
            ? "SendAs: Send As was already in place in Exchange Online but was NOT granted on-premises: on-premises Exchange refused the write: Access is denied for the stand-in. "
              + "On-premises senders may be refused until this is fixed. The Exchange Online entry was left as it was"
            : "SendAs: Send As was already absent in Exchange Online but was NOT removed on-premises: on-premises Exchange refused the write: Access is denied for the stand-in. "
              + $"An on-premises entry that is still there lets {Trustee} send as this mailbox from on-premises until it is removed. Nothing was changed in Exchange Online",
            result.Message, StringComparison.Ordinal);
        foreach (var overclaimed in new[] { "was granted in Exchange Online", "was removed in Exchange Online", "left in place" })
            Assert.DoesNotContain(overclaimed, result.Message, StringComparison.Ordinal);

        // The follow-up is told the settled side was as it already was, and the people are not mailed again.
        var followUp = Assert.Single(email.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendHalfOwedAdminNotificationAsync").GetArguments();
        Assert.Equal(false, followUp[8]);
        Assert.Equal(true, followUp[9]);
        Assert.Equal(["SendHalfOwedAdminNotificationAsync"], Sent(email));
    }

    [Fact]
    public async Task AnExchangeOnlineSideThisChangeWrote_IsStillSaidAsGrantedAndConfirmed_InTheFollowUp()
    {
        _h.Failures["Add-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");

        var (email, result) = await Notified(new Service(_h), grant: true, Synced(), Bound());

        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: ", result.Message, StringComparison.Ordinal);
        Assert.EndsWith("The Exchange Online grant was left in place", result.Message, StringComparison.Ordinal);
        Assert.Equal(false, Assert.Single(email.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendHalfOwedAdminNotificationAsync").GetArguments()[9]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void TheFollowUp_ForASettledSideThatHadNothingToChange_SaysItWasAlreadySo_AndNeverThatItWasWrittenOrConfirmed(bool grant, bool exchangeOnlineOwed)
    {
        var (subject, body) = EmailService.HalfOwedAdminMail("CONTOSO\\operator", "10.0.0.5", "shared@contoso.test", "jdoe@contoso.test", grant,
            "the reason", "INC100", MailboxPermissionService.PeopleNotToldAlreadyInPlace, exchangeOnlineOwed, settledSideUnchanged: true);

        var (doneWhere, owed, owedWhere) = exchangeOnlineOwed
            ? ("on-premises", "Exchange Online", "in Exchange Online")
            : ("in Exchange Online", "on-premises", "on-premises");
        Assert.Equal($"[Exchange Admin] FOLLOW-UP - Send As {(grant ? "already in place" : "already absent")} {doneWhere}, {owed} half owed - shared@contoso.test - Ticket #INC100", subject);
        Assert.Contains(grant
            ? $"Send As on shared@contoso.test for jdoe@contoso.test was already in place {doneWhere}, where this change wrote nothing, but it was NOT completed {owedWhere}. "
            : $"Send As on shared@contoso.test for jdoe@contoso.test was already absent {doneWhere}, where this change removed nothing, but the removal was NOT completed {owedWhere}. ",
            body, StringComparison.Ordinal);
        foreach (var overclaimed in new[] { "and confirmed", $"was granted {doneWhere}", $"was removed {doneWhere}" })
            Assert.DoesNotContain(overclaimed, body, StringComparison.Ordinal);
        Assert.All(body, c => Assert.True(c < 128, "the mail is plain ASCII"));
    }

    // ---- a run after a half-applied change tells the people only what it changed ----------------------------------------

    [Fact]
    public async Task ARunAfterAHalfAppliedGrant_TellsThePeopleOfTheSideItCompleted_NotOfAGrantAsIfNew()
    {
        _h.Failures["Add-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");
        var first = await Change(new Service(_h), grant: true, Synced(), Bound());
        Assert.Equal(["SendAs"], first.HalfAppliedRights);
        Assert.Empty(MailboxPermissionService.RightsToTellPeopleOf(first.AppliedRights ?? [], first, grant: true));

        // The cause is fixed and the change is run again: Exchange Online answers that the entry is already there.
        _h.Failures.Clear();
        _h.Warnings["Add-RecipientPermission"] = "The appropriate access control entry is already present on the object.";
        var again = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.True(again.Success, again.Message);
        Assert.Equal(["SendAs"], again.AppliedRights);
        Assert.Equal(SendAsSideState.Unchanged, Side(again, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.Confirmed, Side(again, SendAsSide.OnPremises).State);
        Assert.Equal(["SendAs (completed on-premises; already in place in Exchange Online)"],
            MailboxPermissionService.RightsToTellPeopleOf(again.AppliedRights!, again, grant: true));

        // A third run changes nothing on either side: there is nothing to tell them.
        _h.Calls.Clear();
        var third = await Change(new Service(_h), grant: true, Synced(), Bound());
        Assert.True(third.Success, third.Message);
        Assert.Equal(SendAsSideState.Unchanged, Side(third, SendAsSide.ExchangeOnline).State);
        Assert.Empty(MailboxPermissionService.RightsToTellPeopleOf(third.AppliedRights!, third, grant: true));
    }

    [Fact]
    public async Task ARunAfterAHalfAppliedRemoval_TellsThePeopleOfTheSideItRemoved()
    {
        _h.SendAsEntries[OnPremEntry] = true;
        _h.Warnings["Remove-RecipientPermission"] = "Can't remove the access control entry on the object because the ACE isn't present.";

        var result = await Change(new Service(_h), grant: false, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal(["SendAs (removed on-premises; already absent in Exchange Online)"],
            MailboxPermissionService.RightsToTellPeopleOf(result.AppliedRights!, result, grant: false));
    }

    [Fact]
    public async Task AChangeThatWroteBothSides_OrThatHasNoSides_TellsThePeopleOfItsRightsAsBefore()
    {
        var both = await Change(new Service(_h), grant: true, Synced(), Bound());
        Assert.Equal(["SendAs"], MailboxPermissionService.RightsToTellPeopleOf(both.AppliedRights!, both, grant: true));

        _h.SendAsEntries.Clear();
        var cloudOnlyGrantee = await Change(new Service(_h), grant: true, Synced(), new SendAsOnPrem(CloudOnlyGrantee));
        Assert.Equal(["SendAs"], MailboxPermissionService.RightsToTellPeopleOf(cloudOnlyGrantee.AppliedRights!, cloudOnlyGrantee, grant: true));

        _h.SendAsEntries.Clear();
        var oneSide = await Change(new Service(_h), grant: true, CloudOnly(), onPrem: null);
        Assert.Null(oneSide.SendAsSides);
        Assert.Equal(["FullAccess", "SendAs"], MailboxPermissionService.RightsToTellPeopleOf(["FullAccess", "SendAs"], oneSide, grant: true));
    }

    [Fact]
    public async Task ACsvRowRunAgainAfterAHalfAppliedGrant_MailsItsPeopleTheSideItCompleted_NotAGrantAsIfNew()
    {
        var validator = HybridValidator();
        var email = Mail();
        _h.AddOnPremAccount((await validator.ValidateTargetMailboxAsync(SyncedBox, _h.Operator, "MailboxPermissions")).Mailbox!.DirectoryObjectGuid!);
        _h.Warnings["Add-RecipientPermission"] = "The appropriate access control entry is already present on the object.";
        _h.Calls.Clear();

        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{SyncedBox},{SyncedGrantee},False,True,False\n")),
            isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator,
            permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal(1, bulk.SuccessCount);
        Assert.Single(_h.CallsTo("Add-ADPermission"));
        const string completed = "SendAs (completed on-premises; already in place in Exchange Online)";
        await email.Received(1).SendUserNotificationAsync(SyncedGrantee, SyncedBox, ExchangeWriteHarness.OperatorLogonName, completed, true);
        await email.Received(1).SendOwnerNotificationAsync(SyncedBox, SyncedGrantee, ExchangeWriteHarness.OperatorLogonName, completed, true);
    }

    [Fact]
    public async Task ACloudOnlyMailbox_AndACloudOnlyGrantee_SendNoneOfTheHalfAppliedMails()
    {
        var (cloudOnlyMailbox, _) = await Notified(new Service(_h), grant: true, CloudOnly(), onPrem: null);
        Assert.Empty(Sent(cloudOnlyMailbox));

        _h.SendAsEntries.Clear();
        var (cloudOnlyGrantee, result) = await Notified(new Service(_h), grant: true, Synced(), new SendAsOnPrem(CloudOnlyGrantee));
        Assert.True(result.Success, result.Message);
        Assert.Empty(Sent(cloudOnlyGrantee));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheHalfAppliedMails_SayWhatWorksNow_AndWhatWaitsForIT(bool grant)
    {
        var (adminSubject, adminBody) = EmailService.HalfOwedAdminMail("CONTOSO\\operator", "10.0.0.5", "shared@contoso.test", "jdoe@contoso.test", grant,
            "on-premises: FAILED (Access is denied)", "INC100");
        var (userSubject, userBody) = EmailService.HalfAppliedUserMail("shared@contoso.test", "CONTOSO\\operator", grant);
        var (ownerSubject, ownerBody) = EmailService.HalfAppliedOwnerMail("jdoe@contoso.test", "CONTOSO\\operator", grant);

        Assert.Equal($"[Exchange Admin] FOLLOW-UP - Send As {(grant ? "granted" : "removed")} in Exchange Online, on-premises half owed - shared@contoso.test - Ticket #INC100", adminSubject);
        Assert.Contains(grant
            ? "Send As on shared@contoso.test for jdoe@contoso.test was granted in Exchange Online and confirmed, but it was NOT completed on-premises. An entry naming jdoe@contoso.test "
              + "(a Deny on a group they belong to is not read) is in place in Exchange Online; nothing was written on-premises (the reason below says why), so sending from an "
              + "on-premises mailbox may not work until the on-premises entry is added."
            : "Send As on shared@contoso.test for jdoe@contoso.test was removed in Exchange Online and confirmed, but the removal was NOT completed on-premises. An on-premises entry may still let jdoe@contoso.test send as the mailbox from an on-premises mailbox until it is removed.",
            adminBody, StringComparison.Ordinal);
        Assert.Contains("<td>Reason</td><td>on-premises: FAILED (Access is denied)</td>", adminBody, StringComparison.Ordinal);
        Assert.Contains("The change is recorded as failed.", adminBody, StringComparison.Ordinal);

        Assert.Equal(grant ? "Mailbox Access Granted - in place for cloud mailboxes, on-premises pending" : "Mailbox Access Removed - on-premises removal pending", userSubject);
        Assert.Contains(grant
            ? "The entry for you is in place in Exchange Online, for sending from a cloud (Exchange Online) mailbox. Sending as this mailbox from an on-premises mailbox may not work until IT completes the on-premises part."
            : "An on-premises entry may still allow sending as this mailbox from an on-premises mailbox until IT completes the removal.",
            userBody, StringComparison.Ordinal);

        Assert.Equal(grant ? "Access to Your Mailbox Has Been Granted - on-premises part pending" : "Access to Your Mailbox Has Been Removed - on-premises removal pending", ownerSubject);
        Assert.Contains(grant
            ? "jdoe@contoso.test has been granted Send As on your mailbox. The entry for them is in place in Exchange Online, for sending from a cloud (Exchange Online) mailbox. Sending as your mailbox from an on-premises mailbox may not work until IT completes the on-premises part."
            : "Send As on your mailbox has been removed for jdoe@contoso.test in Exchange Online. An on-premises entry may still let them send as your mailbox from an on-premises mailbox until IT completes the removal.",
            ownerBody, StringComparison.Ordinal);
        Assert.All(new[] { adminBody, userBody, ownerBody }, body => Assert.All(body, c => Assert.True(c < 128, "the new mails are plain ASCII")));

        // What was observed - the entry on the side that has it, what the other side answered - never that sending works
        // or will be refused: a Deny on a group the grantee belongs to is not read, and an entry may already be there.
        Assert.All(new[] { adminSubject, adminBody, userSubject, userBody, ownerSubject, ownerBody }, said =>
            Assert.All(new[] { "It works now", "works now", "can send as the mailbox from", "will not work", "will be refused" },
                wrong => Assert.DoesNotContain(wrong, said, StringComparison.Ordinal)));
    }

    // ---- the half that is not settled is said as what is known of it: not written, not known, written and not confirmed --

    private static readonly string[] SaidOnlyOfAHalfThatWasNotWritten =
        ["NOT completed", "recorded as failed. Complete", "run the change again", "will not work until", "half owed", "is pending"];

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void TheFollowUp_ForAHalfWhoseOutcomeIsNotKnown_SaysSo_SaysToCheckItFirst_AndNeverThatItFailedOrToRunTheChangeAgain(bool grant, bool exchangeOnlineOwed)
    {
        var (subject, body) = EmailService.HalfOwedAdminMail("CONTOSO\\operator", "10.0.0.5", "shared@contoso.test", "jdoe@contoso.test", grant,
            "outcome unknown (the entries could not be read back)", "INC100", MailboxPermissionService.PeopleNotToldOutcomeUnknown, exchangeOnlineOwed,
            owed: SendAsOwed.OutcomeUnknown);

        var (owed, owedWhere) = exchangeOnlineOwed ? ("Exchange Online", "in Exchange Online") : ("on-premises", "on-premises");
        Assert.Contains($", {owed} outcome not known - shared@contoso.test", subject, StringComparison.Ordinal);
        Assert.Contains(grant
            ? $"and whether it was completed {owedWhere} is NOT known: the write was sent there, and what became of it could not be established."
            : $"and whether the removal was completed {owedWhere} is NOT known: the write was sent there, and what became of it could not be established.",
            body, StringComparison.Ordinal);
        Assert.Contains($"The change is recorded as undetermined, not as failed. Check the {owed} entries for the grantee before anything else is done: the write may have taken.",
            body, StringComparison.Ordinal);
        Assert.All(SaidOnlyOfAHalfThatWasNotWritten, wrong =>
        {
            Assert.DoesNotContain(wrong, body, StringComparison.Ordinal);
            Assert.DoesNotContain(wrong, subject, StringComparison.Ordinal);
        });
        Assert.All(body, c => Assert.True(c < 128, "the mail is plain ASCII"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void TheMails_ForAHalfThatWasWrittenAndIsNotConfirmed_SayItWasWritten_AndWhatIsBeingChecked_NeverThatItIsStillToBeDone(bool grant, bool exchangeOnlineOwed)
    {
        var (adminSubject, adminBody) = EmailService.HalfOwedAdminMail("CONTOSO\\operator", "10.0.0.5", "shared@contoso.test", "jdoe@contoso.test", grant,
            "NOT confirmed (accepted, and reading the entries back does not show it)", "INC100", exchangeOnlineOwed: exchangeOnlineOwed, owed: SendAsOwed.WrittenNotConfirmed);
        var (userSubject, userBody) = EmailService.HalfAppliedUserMail("shared@contoso.test", "CONTOSO\\operator", grant, exchangeOnlineOwed, owedWrittenNotConfirmed: true);
        var (ownerSubject, ownerBody) = EmailService.HalfAppliedOwnerMail("jdoe@contoso.test", "CONTOSO\\operator", grant, exchangeOnlineOwed, owedWrittenNotConfirmed: true);

        var (owed, owedWhere) = exchangeOnlineOwed ? ("Exchange Online", "in Exchange Online") : ("on-premises", "on-premises");
        Assert.Contains($", {owed} half written, not confirmed - shared@contoso.test", adminSubject, StringComparison.Ordinal);
        Assert.Contains(grant
            ? $"and the write was accepted {owedWhere} as well, where it is NOT confirmed: the reason below says why."
            : $"and the removal was accepted {owedWhere} as well, where it is NOT confirmed: the reason below says why.", adminBody, StringComparison.Ordinal);
        Assert.Contains($"The change is recorded as failed, with the {owed} side marked not confirmed: the {owed} write was accepted. Check the {owed} entries for the grantee against the reason below",
            adminBody, StringComparison.Ordinal);
        Assert.Contains($"The grantee and the mailbox owner have been told that the {owed} part was accepted and is being checked.", adminBody, StringComparison.Ordinal);

        Assert.EndsWith(grant ? $"{owed} being checked" : $"{owed} removal being checked", userSubject, StringComparison.Ordinal);
        Assert.EndsWith(grant ? $"{owed} part being checked" : $"{owed} removal being checked", ownerSubject, StringComparison.Ordinal);
        Assert.All(new[] { userBody, ownerBody }, body => Assert.Contains(
            grant ? $"The {owed} part has been accepted as well, and IT is checking that it is in effect: until then, sending as " : $"The {owed} removal has been accepted as well, and IT is checking that it is in effect: until then, an {owed} entry may still ",
            body, StringComparison.Ordinal));

        Assert.All(new[] { adminSubject, adminBody, userSubject, userBody, ownerSubject, ownerBody }, said =>
            Assert.All(SaidOnlyOfAHalfThatWasNotWritten.Append("until IT completes").Append("pending"), wrong => Assert.DoesNotContain(wrong, said, StringComparison.Ordinal)));
        Assert.All(new[] { adminBody, userBody, ownerBody }, body => Assert.All(body, c => Assert.True(c < 128, "the mails are plain ASCII")));
    }

    [Theory]
    [InlineData("not read back", SendAsOwed.OutcomeUnknown)]
    [InlineData("not shown", SendAsOwed.WrittenNotConfirmed)]
    [InlineData("refused", SendAsOwed.NotWritten)]
    public async Task TheMailsAndTheMessage_ForAnOnPremisesHalfThatIsNotSettled_SayWhichOfTheThreeItIs(string how, SendAsOwed owed)
    {
        switch (how)
        {
            case "not read back": _h.Failures["Get-ADPermission"] = "The stand-in could not read the entries."; break; // accepted, and the read-back throws
            case "not shown": _h.LostWrites["Add-ADPermission"] = true; break;
            default: _h.Failures["Add-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in."); break;
        }

        var (email, result) = await Notified(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal(owed, Side(result, SendAsSide.OnPremises).Owed);
        Assert.Equal(owed == SendAsOwed.OutcomeUnknown, result.Unconfirmed); // filed Undetermined only when the outcome is not known
        var followUp = Assert.Single(email.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendHalfOwedAdminNotificationAsync").GetArguments();
        Assert.Equal(owed, followUp[11]);

        // The people: not told while the outcome is not known; told it is being checked when it was written; told it
        // is pending when it was not.
        Assert.Equal(owed == SendAsOwed.OutcomeUnknown
            ? ["SendHalfOwedAdminNotificationAsync"]
            : ["SendHalfOwedAdminNotificationAsync", "SendHalfAppliedUserNotificationAsync", "SendHalfAppliedOwnerNotificationAsync"], Sent(email));
        if (owed != SendAsOwed.OutcomeUnknown)
        {
            await email.Received(1).SendHalfAppliedUserNotificationAsync(Trustee, Typed, ExchangeWriteHarness.OperatorLogonName, true, false, owed == SendAsOwed.WrittenNotConfirmed);
            await email.Received(1).SendHalfAppliedOwnerNotificationAsync(Typed, Trustee, ExchangeWriteHarness.OperatorLogonName, true, false, owed == SendAsOwed.WrittenNotConfirmed);
        }

        // And the change's own message: a sender is refused for certain only when nothing was written.
        Assert.Contains(owed == SendAsOwed.NotWritten
            ? "On-premises senders may be refused until this is fixed."
            : "On-premises senders may be refused until this is checked.", result.Message, StringComparison.Ordinal);
    }

    // A reading weighs the grantee's entries in the order Windows weighs an object's: a Deny written on the object, an
    // allow written on it, an inherited Deny, an inherited allow - the weighing the listing of a mailbox's holders reads.
    [Fact]
    public void AReading_GrantsByTheOrderWindowsWeighsEntries()
    {
        static MailboxPermissionService.SendAsReading Of(params (bool Deny, bool? Inherited)[] entries) =>
            new(entries.Aggregate(default(MailboxPermissionService.SendAsWeighing), (weighed, entry) => weighed.With(entry.Deny, entry.Inherited)));

        Assert.True(Of((false, false)).Grants);
        Assert.True(Of((false, true)).Grants);
        Assert.False(Of().Grants);

        // A Deny written on the object beats every allow.
        Assert.False(Of((false, false), (false, true), (true, false)).Grants);

        // An allow written on the object beats an inherited Deny: the grant is in effect, and no Deny is said to stand.
        var exception = Of((false, false), (true, true));
        Assert.True(exception.Grants);
        Assert.False(exception.Denies);
        Assert.Null(exception.Doubt);

        // Every allow inherited beside an inherited Deny: not known either way, said as that doubt, and not a Deny
        // that waiting cannot get past - an allow written on the object would beat it.
        var inherited = Of((false, true), (true, true));
        Assert.False(inherited.Grants);
        Assert.False(inherited.Denies);
        Assert.Equal("an inherited Deny may override it", inherited.Doubt);

        // A Deny whose row does not say whether it is inherited may be written on the object: nothing is known to beat it.
        var unplaced = Of((false, false), (true, null));
        Assert.False(unplaced.Grants);
        Assert.True(unplaced.Denies);
        Assert.Equal("a Deny whose inheritance was not reported may override it", unplaced.Doubt);
    }

    // The exception allowed on the mailbox under a Deny on its container: the grant's own entry stands beside an
    // inherited Deny, and is confirmed on the first read - on either side.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGrantWhoseOwnEntryStandsBesideAnInheritedDeny_IsConfirmed(bool inExchangeOnline)
    {
        _h.SendAsDenies[inExchangeOnline ? ExoEntry : OnPremEntry] = ExchangeWriteHarness.InheritedDeny;
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Equal(SendAsSideState.Confirmed, Side(result, inExchangeOnline ? SendAsSide.ExchangeOnline : SendAsSide.OnPremises).State);
        Assert.Empty(service.Pauses);
    }

    // The grant was accepted and its own entry is not shown; what is shown is an inherited allow beside an inherited
    // Deny. Which of those wins the rows do not say: not confirmed, with that reason - and read again first, since the
    // grant's own entry would settle it.
    [Fact]
    public async Task AGrantShownOnlyByAnInheritedEntryBesideAnInheritedDeny_IsNotConfirmed_SayingTheDoubt()
    {
        _h.LostWrites["Add-RecipientPermission"] = true;
        _h.SendAsInherited[ExoEntry] = true;
        _h.SendAsDenies[ExoEntry] = ExchangeWriteHarness.InheritedDeny;
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains("Exchange Online accepted the grant, but reading it back leaves it in doubt (an inherited Deny may override it), so Send As is NOT confirmed in Exchange Online",
            result.Message, StringComparison.Ordinal);
        Assert.NotEmpty(service.Pauses); // an inherited Deny does not end the read-back: the grant's own entry may yet show
    }

    // ---- one grantee on both sides: Exchange Online is told the bound recipient, never the typed string ------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnASyncedMailbox_ExchangeOnlineIsToldTheBoundRecipient_OnTheWriteAndEveryRead_NeverWhatWasTyped(bool grant)
    {
        if (!grant)
        {
            _h.SendAsEntries[ExoEntry] = true;
            _h.SendAsEntries[OnPremEntry] = true;
        }
        var bound = TrusteeGuid.ToString("D");

        var result = grant
            ? await new Service(_h).AddMailboxPermissionsAsync(Typed, Synced(), TypedTrustee, fullAccess: false, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken, Bound(), WriteAuthorityStandIn.Allowing())
            : await new Service(_h).RemoveMailboxPermissionsAsync(Typed, Synced(), TypedTrustee, fullAccess: false, sendAs: true, TestContext.Current.CancellationToken, Bound(), WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        Assert.Equal(bound, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Recipient")), "Identity")?.ToString());
        Assert.Equal(bound, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo(grant ? "Add-RecipientPermission" : "Remove-RecipientPermission")), "Trustee")?.ToString());
        Assert.Equal(bound, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-RecipientPermission")), "Trustee")?.ToString());
        Assert.DoesNotContain(_h.Calls.Cast<Hashtable>(), call => Equals(ExchangeWriteHarness.Bound(call, "Trustee")?.ToString(), TypedTrustee)
            || Equals(ExchangeWriteHarness.Bound(call, "Identity")?.ToString(), TypedTrustee));
    }

    [Fact]
    public async Task ATypedNameThatNowResolvesToSomeoneElse_CannotMoveTheGrant_BothSidesAreForTheBoundGrantee()
    {
        // Between the binding and the write, the typed alias comes to name another recipient in Exchange Online.
        _h.AddRecipient("other@contoso.test", SomeoneElse, aliases: TypedTrustee);

        var result = await new Service(_h).AddMailboxPermissionsAsync(Typed, Synced(), TypedTrustee, fullAccess: false, sendAs: true,
            autoMapping: false, TestContext.Current.CancellationToken, Bound(), WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        Assert.Equal(TrusteeGuid.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-RecipientPermission")), "Trustee")?.ToString());
        Assert.Equal(GranteeAccount, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-ADPermission")), "User")?.ToString());
        Assert.False(_h.SendAsEntries.ContainsKey($"EXO|{Mailbox:D}|{SomeoneElse:D}"));
        Assert.False(_h.SendAsEntries.ContainsKey($"EXO|{Mailbox:D}|{TypedTrustee}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullAccessAndSendAsTogether_AreBothForTheBoundGrantee_WhenTheTypedNameNowMeansSomeoneElse(bool grant)
    {
        if (!grant)
        {
            _h.SendAsEntries[ExoEntry] = true;
            _h.SendAsEntries[OnPremEntry] = true;
        }
        // Between the binding and the write, the typed alias comes to name another recipient in Exchange Online.
        _h.AddRecipient("other@contoso.test", SomeoneElse, aliases: TypedTrustee);
        var bound = TrusteeGuid.ToString("D");

        var result = grant
            ? await new Service(_h).AddMailboxPermissionsAsync(Typed, Synced(), TypedTrustee, fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken, Bound(), WriteAuthorityStandIn.Allowing())
            : await new Service(_h).RemoveMailboxPermissionsAsync(Typed, Synced(), TypedTrustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken, Bound(), WriteAuthorityStandIn.Allowing());

        Assert.True(result.Success, result.Message);
        Assert.Equal(bound, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo(grant ? "Add-MailboxPermission" : "Remove-MailboxPermission")), "User")?.ToString());
        Assert.Equal(bound, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo(grant ? "Add-RecipientPermission" : "Remove-RecipientPermission")), "Trustee")?.ToString());
        Assert.DoesNotContain(_h.Calls.Cast<Hashtable>(), call => Equals(ExchangeWriteHarness.Bound(call, "User")?.ToString(), TypedTrustee)
            || Equals(ExchangeWriteHarness.Bound(call, "Trustee")?.ToString(), TypedTrustee));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABoundGranteeExchangeOnlineNoLongerHolds_IsRefused_BeforeAnythingIsWritten(bool grant)
    {
        _h.Mailboxes.Remove(TrusteeGuid.ToString("D"));
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), Bound());

        // Exchange answered "couldn't be found" for the grantee's GUID: said of the grantee, in plain words, and never as
        // a refusal of the mailbox's GUID identity.
        Assert.False(result.Success);
        Assert.Equal($"Refused: Exchange Online no longer holds '{Trustee}', the grantee this change was checked for ({TrusteeGuid:D}). Nothing was written.",
            result.Message);
        Assert.DoesNotContain(MailboxGuidIdentityRefusal.Marker, result.Message, StringComparison.Ordinal);
        Assert.Equal(TrusteeGuid.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Recipient")), "Identity")?.ToString());
        Assert.Empty(_h.Writes);
        Assert.Equal(0, service.Connects);
    }

    [Fact]
    public async Task TheStandInExchange_AnswersNotFound_ForAGuidItDoesNotHold_AndStillNamesAnAddressItWasNotTold()
    {
        using var rs = _h.OpenExchangeRunspace();
        using var ps = PowerShell.Create();
        ps.Runspace = rs;

        ps.AddCommand("Get-Recipient").AddParameter("Identity", SomeoneElse.ToString("D")).AddParameter("ErrorAction", "Stop");
        var refused = Assert.ThrowsAny<Exception>(() => ps.Invoke());
        Assert.Contains($"object '{SomeoneElse:D}' couldn't be found", refused.Message, StringComparison.Ordinal);

        ps.Commands.Clear();
        ps.AddCommand("Get-Recipient").AddParameter("Identity", "anyone@contoso.test");
        Assert.Single(await Task.FromResult(ps.Invoke()));
    }

    [Fact]
    public void ANotFoundForGetRecipientsIdentity_IsNotDescribedAsAMailboxGuidRefusal_AndAMailboxReadStillIs()
    {
        var guid = TrusteeGuid.ToString("D");
        var notFound = $"The operation couldn't be performed because object '{guid}' couldn't be found on 'stand-in'.";

        using var grantee = PowerShell.Create();
        grantee.AddCommand("Get-Recipient").AddParameter("Identity", guid).AddParameter("ErrorAction", "Stop");
        Assert.Null(MailboxGuidIdentityRefusal.Describe(grantee, notFound, []));

        using var mailbox = PowerShell.Create();
        mailbox.AddCommand("Get-Mailbox").AddParameter("Identity", guid).AddParameter("ErrorAction", "Stop");
        Assert.StartsWith(MailboxGuidIdentityRefusal.Marker, MailboxGuidIdentityRefusal.Describe(mailbox, notFound, []), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABoundGuidThatNowAnswersAsADifferentRecipient_IsRefused_BeforeAnythingIsWritten()
    {
        _h.Mailboxes[TrusteeGuid.ToString("D")] = new Hashtable { ["PrimarySmtpAddress"] = "other@contoso.test", ["Guid"] = SomeoneElse };

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Equal($"Refused: Exchange Online now answers for '{Trustee}', the grantee this change was checked for ({TrusteeGuid:D}), with a different recipient. Nothing was written.", result.Message);
        Assert.Empty(_h.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGranteeBindingThatCarriesNoExchangeIdentity_IsRefused_BeforeAnythingIsWritten(bool cloudOnlyGrantee)
    {
        var grantee = cloudOnlyGrantee ? OnPremGrantee.NoOnPremAccount : OnPremGrantee.Bound(GranteeAccount);

        var result = await Change(new Service(_h), grant: true, Synced(), new SendAsOnPrem(grantee));

        Assert.False(result.Success);
        Assert.Equal(MailboxPermissionService.SendAsGranteeNotBound(Typed, $"Exchange Online gave no object GUID for '{Trustee}' to write the right for"), result.Message);
        Assert.Empty(_h.Calls);
    }

    [Fact]
    public async Task TheValidator_CarriesExchangesOwnGuidForTheGrantee_AndBindsNoneWithoutIt()
    {
        var validator = HybridValidator();
        var resolver = ExchangeWriteHarness.ExchangeKnows("nameless@contoso.test", "nameless@contoso.test", Guid.NewGuid());
        var nameless = _h.NothingProtectedValidator(resolver);

        var synced = await validator.BindGranteeOnPremAsync(SyncedGrantee);
        var cloud = await validator.BindGranteeOnPremAsync(CloudGrantee);
        var without = await nameless.BindGranteeOnPremAsync("nameless@contoso.test");

        Assert.NotNull(synced.DirectoryObjectGuid);
        Assert.NotNull(synced.ExchangeRecipient);
        Assert.True(cloud.CloudOnly);
        Assert.NotNull(cloud.ExchangeRecipient);
        Assert.NotEqual(synced.ExchangeRecipient, cloud.ExchangeRecipient);
        Assert.False(without.CloudOnly);
        Assert.Null(without.DirectoryObjectGuid);
        Assert.Equal("Exchange Online gave no object GUID for 'nameless@contoso.test' to write the right for", without.Problem);
    }

    [Fact]
    public void TheResolver_ReadsTheRecipientsOwnGuid_AndAllZerosIsNone()
    {
        static System.Collections.ObjectModel.Collection<PSObject> Answer(object? guid)
        {
            var row = new PSObject();
            row.Properties.Add(new PSNoteProperty("PrimarySmtpAddress", "jdoe@contoso.test"));
            row.Properties.Add(new PSNoteProperty("IsDirSynced", true));
            row.Properties.Add(new PSNoteProperty("Guid", guid));
            return [row];
        }

        Assert.Equal(TrusteeGuid, ExchangeIdentityResolver.MapRecipient(Answer(TrusteeGuid), "jdoe")!.RecipientGuid);
        Assert.Equal(TrusteeGuid, ExchangeIdentityResolver.MapRecipient(Answer(TrusteeGuid.ToString()), "jdoe")!.RecipientGuid);
        Assert.Null(ExchangeIdentityResolver.MapRecipient(Answer(Guid.Empty), "jdoe")!.RecipientGuid);
        Assert.Null(ExchangeIdentityResolver.MapRecipient(Answer(null), "jdoe")!.RecipientGuid);
    }

    // ---- authorization, re-checked before each side ---------------------------------------------------------------

    [Fact]
    public async Task AuthorizationLostBeforeTheFirstSide_WritesNothing()
    {
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound(), authority: Asking(_ => false));

        Assert.False(result.Success);
        Assert.Equal(Denied, result.Message);
        Assert.True(result.RecheckRefusal!.AtRecheck);
        Assert.Empty(_h.Writes);
        Assert.Empty(_h.CallsTo("Add-RecipientPermission"));
        Assert.Equal(0, service.Connects);
    }

    [Fact]
    public async Task AuthorizationLostBetweenTheSides_LeavesTheOnPremisesHalfUnwritten_AndFailsTheRight()
    {
        var asked = 0;
        var service = new Service(_h);

        // Held at the ask before the Exchange Online write, refused at the one before the on-premises session is opened.
        var result = await Change(service, grant: true, Synced(), Bound(), authority: Asking(n => (asked = n) == 1));

        Assert.Equal(2, asked);
        Assert.False(result.Success);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: authorization was refused before the on-premises write", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Add-RecipientPermission"));
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
        Assert.Null(result.RecheckRefusal); // the Exchange Online side stands: no refusal "with nothing written"
    }

    // The on-premises side's last ask is on the session's thread, immediately before its write command: withdrawn once
    // its entries have been read, after the ask before the session was opened, the write is not sent.
    [Fact]
    public async Task AuthorizationLostAfterTheOnPremisesSideIsRead_IsRefusedImmediatelyBeforeItsWrite()
    {
        var asked = 0;
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound(), authority: Asking(n => (asked = n) <= 2));

        Assert.Equal(3, asked);
        Assert.False(result.Success);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: authorization was refused before the on-premises write", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Add-RecipientPermission"));
        Assert.Equal(1, service.Connects); // the session was opened and read
        Assert.Empty(_h.CallsTo("Add-ADPermission"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
    }

    [Fact]
    public async Task AnAuthorizationReCheckThatThrows_Refuses_AndIsNeverReadAsStillAuthorized()
    {
        var result = await Change(new Service(_h), grant: true, Synced(), Bound(),
            authority: WriteAuthorityStandIn.Throwing("the stand-in provider is gone"));

        Assert.False(result.Success);
        Assert.Equal("Authorization could not be re-checked. Nothing was written.", result.Message);
        Assert.True(result.RecheckRefusal!.CouldNotBeMade);
        Assert.Empty(_h.Writes);
    }

    // Between the sides a check that could not be made is said as that, and never as "Nothing was written": the
    // Exchange Online side stands.
    [Fact]
    public async Task AnAuthorizationReCheckThatCannotBeMadeBetweenTheSides_IsSaidAsUnreadable_AndTheFirstSideStands()
    {
        var asked = 0;
        var result = await Change(new Service(_h), grant: true, Synced(), Bound(),
            authority: Asking(n => (asked = n) == 1 ? true : throw new InvalidOperationException("the stand-in store is unreadable")));

        Assert.False(result.Success);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: authorization could not be re-checked before the on-premises write.",
            result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(AuthorizationRecheck.UnreadableNothingWritten, result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Add-RecipientPermission"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
    }

    // ---- the grantee ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGranteeWithNoOnPremisesAccount_NeedsNoOnPremisesEntry_AndTheRightIsNotFailedForIt(bool grant)
    {
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;
        var service = new Service(_h);

        var result = await Change(service, grant, Synced(), new SendAsOnPrem(CloudOnlyGrantee));

        Assert.True(result.Success, result.Message);
        Assert.Equal(["SendAs"], result.AppliedRights);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.NotNeeded, Side(result, SendAsSide.OnPremises).State);
        Assert.Contains($"on-premises: not needed ({Trustee} has no on-premises account, so no on-premises entry can name them)", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGranteeThatCouldNotBeBound_IsRefused_WithTheBindersReason_BeforeAnythingIsWrittenOnEitherSide(bool grant)
    {
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;
        var service = new Service(_h);
        const string problem = "the on-premises group of 'jdoe@contoso.test' could not be identified: Microsoft Graph reports no on-premises SID for it";

        var result = await Change(service, grant, Synced(), new SendAsOnPrem(OnPremGrantee.Unbound(problem)));

        Assert.False(result.Success);
        Assert.Equal(MailboxPermissionService.SendAsGranteeNotBound(Typed, problem), result.Message);
        Assert.Equal($"Refused: '{Typed}' is directory-synced, so Send As has to be written on-premises as well, and {problem}. Nothing was written.", result.Message);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Null(result.SendAsSides);
    }

    // ---- a mailbox whose target check bound no account ------------------------------------------------------------

    [Fact]
    public async Task AMailboxWhoseCheckBoundNoAccount_IsWrittenOnTheAccountBoundForTheChange_AndTheRecordNamesIt()
    {
        var unbound = ExchangeWriteHarness.Validated(Mailbox, directoryObjectGuid: null, synced: true);

        var result = await Change(new Service(_h), grant: true, unbound,
            new SendAsOnPrem(BoundGrantee, OnPremGrantee.Bound(MailboxAccount)));

        Assert.True(result.Success, result.Message);
        Assert.All(_h.CallsTo("Invoke-Command"), call => Assert.Equal(MailboxAccount, ExchangeWriteHarness.Argument(call, 0)));
        Assert.Equal(_mailboxOnPrem, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-ADPermission")), "Identity")?.ToString());
        var onPrem = Assert.Single(Record(result, unbound), r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");
        Assert.Equal(MailboxAccount, onPrem.GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMailboxWhoseAccountCouldNotBeBoundForTheChange_IsRefused_WithTheReason_BeforeAnythingIsWritten(bool grant)
    {
        var service = new Service(_h);
        const string problem = "the on-premises account of 'shared' could not be identified: no on-premises object holds the SID Microsoft Graph reports for it";

        var result = await Change(service, grant, ExchangeWriteHarness.Validated(Mailbox, directoryObjectGuid: null, synced: true),
            new SendAsOnPrem(BoundGrantee, OnPremGrantee.Unbound(problem)));

        Assert.False(result.Success);
        Assert.Equal(MailboxPermissionService.SendAsNoDirectoryObject(Typed, problem), result.Message);
        Assert.Contains(problem, result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, service.CredentialRequests);
    }

    // ---- the on-premises read before a grant: only an entry of the grantee's own, with no Deny, is "already in place" ---

    [Theory]
    [InlineData("an explicit Deny beside an entry of their own")]
    [InlineData("an explicit Deny alone")]
    public async Task AnOnPremisesGrant_WhoseReadFirstFindsADeny_IsStillWritten_AndNeverReportedAsInPlace(string found)
    {
        _h.SendAsDenies[OnPremEntry] = true;
        if (found == "an explicit Deny beside an entry of their own")
            _h.SendAsEntries[OnPremEntry] = true;

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Single(_h.CallsTo("Add-ADPermission"));
        var onPrem = Side(result, SendAsSide.OnPremises);
        Assert.Equal(SendAsSideState.NotConfirmed, onPrem.State);
        Assert.Contains("a Deny entry for the grantee is on the account and overrides it", onPrem.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("on-premises: already in place", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOnPremisesGrant_WhoseReadFirstFindsOnlyAnInheritedAllow_IsStillWritten_AndConfirmedByItsReadBack()
    {
        _h.SendAsInherited[OnPremEntry] = true;

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.True(result.Success, result.Message);
        Assert.Single(_h.CallsTo("Add-ADPermission"));
        Assert.True(_h.SendAsEntries.ContainsKey(OnPremEntry));
        Assert.Equal(SendAsSideState.Confirmed, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal(2, _h.CallsTo("Get-ADPermission").Count); // the read before the write, and the read-back that confirms it
    }

    // ---- a grantee with no on-premises account, when Exchange Online is not settled: on-premises is not needed --------

    [Theory]
    [InlineData(true, "failed")]
    [InlineData(false, "failed")]
    [InlineData(true, "unknown")]
    [InlineData(false, "unknown")]
    public async Task ForAGranteeWithNoOnPremisesAccount_WhenExchangeOnlineIsNotSettled_OnPremisesIsNotNeeded_InTheSideTheMessageTheRecordAndTheMail(bool grant, string how)
    {
        var write = grant ? "Add-RecipientPermission" : "Remove-RecipientPermission";
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;
        if (how == "failed")
            _h.Failures[write] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");
        else
        {
            // Refused, and the mailbox cannot be read to bear it out: unknown.
            _h.Failures[write] = ExchangeWriteHarness.Refused("The stand-in gave up waiting for its answer.");
            _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";
        }
        var service = new Service(_h);

        var (email, result) = await Notified(service, grant, Synced(), new SendAsOnPrem(CloudOnlyGrantee));

        Assert.False(result.Success);
        Assert.Equal(how == "unknown", result.Unconfirmed);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));

        // The side: not needed - never "not attempted", which says it was owed.
        const string noAccount = $"{Trustee} has no on-premises account, so no on-premises entry can name them";
        var onPrem = Side(result, SendAsSide.OnPremises);
        Assert.Equal(SendAsSideState.NotNeeded, onPrem.State);
        Assert.Equal(noAccount, onPrem.Reason);
        Assert.Equal(how == "unknown" ? SendAsSideState.Unknown : SendAsSideState.Failed, Side(result, SendAsSide.ExchangeOnline).State);

        // The message, which is the detail of the administrators' mail.
        var done = grant ? "granted" : "removed";
        Assert.Contains(how == "failed"
            ? $"Send As was NOT {done} in Exchange Online: The trustee is not valid for the stand-in. Nothing was written on-premises: {noAccount}. "
            : $"Whether Send As was {done} in Exchange Online is unknown: Exchange Online reported an error for the {(grant ? "grant" : "removal")} (The stand-in gave up waiting for its answer)",
            result.Message, StringComparison.Ordinal);
        Assert.Contains($"Nothing was written on-premises: {noAccount}.", result.Message, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(result.Message, "Nothing was written on-premises"));
        foreach (var untrue in new[] { "was not attempted", "NOT attempted", "left in place", "On-premises senders" })
            Assert.DoesNotContain(untrue, result.Message, StringComparison.Ordinal);

        // The mail's rights line, and no follow-up: nothing is half-applied.
        Assert.Contains($"; on-premises: not needed ({noAccount}).)", MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant), StringComparison.Ordinal);
        Assert.Empty(result.HalfAppliedRights);
        Assert.Empty(Sent(email));

        // The on-premises side's row: settled as not needed, nothing sent.
        var row = Assert.Single(Record(result, Synced()), r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal("NotNeeded", row.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.Equal(noAccount, row.GetProperty(MailboxPermissionService.SendAsSideNoteAuditKey).GetString());
        Assert.False(row.GetProperty("mutationAttempted").GetBoolean());
    }

    [Fact]
    public async Task ForAGranteeWithAnOnPremisesAccount_AnExchangeOnlineFailure_StillLeavesTheOnPremisesSideNotAttempted()
    {
        _h.Failures["Add-RecipientPermission"] = ExchangeWriteHarness.Refused("The trustee is not valid for the stand-in.");

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
        Assert.Equal("the Exchange Online half did not succeed, so the on-premises half was not attempted", Side(result, SendAsSide.OnPremises).Reason);
    }

    // ---- the records ------------------------------------------------------------------------------------------------

    private List<System.Text.Json.JsonElement> Record(PermissionResult result, ValidatedMailbox mailbox)
    {
        _h.Audit.LogMailboxPermission(ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", "AddSendAs", Typed, Trustee, "SendAs", result.Success, "INC100",
            errorDetail: result.Success ? null : result.Message,
            extra: MailboxPermissionService.WithExchangeOnlineSendAsSide(ValidatedMailbox.WithWrittenIdentity(null, mailbox), result));
        MailboxPermissionService.LogOnPremSendAsSide(_h.Audit, ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", "OnPrem_AddSendAs", Typed, Trustee,
            "INC100", result, mailbox, extra: null);
        return _h.AuditRows();
    }

    [Fact]
    public async Task BothSidesConfirmed_AreRecordedAsOneRowPerSide_EachWithItsOwnResult()
    {
        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        var rows = Record(result, Synced());

        Assert.Equal(2, rows.Count);
        var cloud = Assert.Single(rows, r => r.GetProperty("action").GetString() == "AddSendAs");
        Assert.Equal("Success", cloud.GetProperty("result").GetString());
        Assert.Equal(SendAsSide.ExchangeOnline, cloud.GetProperty(MailboxPermissionService.SendAsSideAuditKey).GetString());
        Assert.Equal("Confirmed", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());

        var onPrem = Assert.Single(rows, r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");
        Assert.Equal("Success", onPrem.GetProperty("result").GetString());
        Assert.Equal("SendAs", onPrem.GetProperty("permissionType").GetString());
        Assert.Equal(SendAsSide.OnPremises, onPrem.GetProperty(MailboxPermissionService.SendAsSideAuditKey).GetString());
        Assert.Equal("Confirmed", onPrem.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.Equal(Mailbox.ToString("D"), onPrem.GetProperty(ValidatedMailbox.AuditKey).GetString());
        Assert.Equal(MailboxAccount, onPrem.GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
        Assert.False(onPrem.TryGetProperty("mutationAttempted", out _));

        // Who was written, beside what was written: Exchange's GUID for the grantee on the change's row, the grantee's
        // on-premises account on the on-premises row; the typed name stays the row's affectedUser.
        Assert.Equal(TrusteeGuid.ToString("D"), cloud.GetProperty(MailboxPermissionService.GranteeAuditKey).GetString());
        Assert.Equal(Trustee, cloud.GetProperty("affectedUser").GetString());
        Assert.Equal(GranteeAccount, onPrem.GetProperty(MailboxPermissionService.GranteeDirectoryAuditKey).GetString());
        Assert.False(onPrem.TryGetProperty(MailboxPermissionService.GranteeAuditKey, out _));
        Assert.Equal($"Success: SendAs (Send As - Exchange Online: granted and confirmed; on-premises: granted and confirmed. {SendAsSide.WhatAConfirmedGrantRead})",
            "Success: " + MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant: true));
    }

    [Fact]
    public async Task AnOnPremisesHalfNeverAttempted_IsRecordedFailed_SayingNothingWasAttempted_AndNamingNoObjectWritten()
    {
        var result = await Change(new Service(_h) { ConnectFails = "The stand-in server refused the session." }, grant: true, Synced(), Bound());

        var rows = Record(result, Synced());

        var cloud = Assert.Single(rows, r => r.GetProperty("action").GetString() == "AddSendAs");
        Assert.Equal("Failed", cloud.GetProperty("result").GetString());
        Assert.Equal("Confirmed", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.Contains("NOT on-premises", cloud.GetProperty("error").GetString(), StringComparison.Ordinal);

        var onPrem = Assert.Single(rows, r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");
        Assert.Equal("Failed", onPrem.GetProperty("result").GetString());
        Assert.Equal("NotAttempted", onPrem.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.False(onPrem.GetProperty("mutationAttempted").GetBoolean());
        Assert.Contains("on-premises Exchange could not be reached", onPrem.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(onPrem.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _));
        Assert.False(onPrem.TryGetProperty(MailboxPermissionService.GranteeDirectoryAuditKey, out _));
        Assert.Equal(TrusteeGuid.ToString("D"), cloud.GetProperty(MailboxPermissionService.GranteeAuditKey).GetString());
        Assert.Contains("on-premises: NOT attempted", MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant: true), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOnPremisesWriteThatWasRefused_IsRecordedFailed_AsAttempted()
    {
        _h.Failures["Add-ADPermission"] = ExchangeWriteHarness.RefusedOnPrem("Access is denied for the stand-in.");
        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        var onPrem = Assert.Single(Record(result, Synced()), r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");

        Assert.Equal("Failed", onPrem.GetProperty("result").GetString());
        Assert.Equal("Failed", onPrem.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.False(onPrem.TryGetProperty("mutationAttempted", out _));
        Assert.Equal(MailboxAccount, onPrem.GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
    }

    // Full Access and Send As on a synced mailbox, the permission withdrawn once Full Access is sent: the Send As the app
    // withheld is not attempted on either side - never a side Exchange refused - in the side, its record and the CSV
    // administrator notice.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASendAsWithheldAfterFullAccess_IsNotAttempted_InItsSideItsRecordAndTheCsvNotice(bool grant)
    {
        if (!grant)
            _h.SendAsEntries[ExoEntry] = true;

        var result = await Change(new Service(_h), grant, Synced(), Bound(), fullAccess: true, authority: Asking(n => n == 1));

        Assert.Equal(["FullAccess"], result.AppliedRights);
        Assert.Empty(_h.CallsTo(grant ? "Add-RecipientPermission" : "Remove-RecipientPermission"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
        var cloud = Assert.Single(Record(result, Synced()), r => r.GetProperty("action").GetString() == "AddSendAs");
        Assert.Equal("NotAttempted", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        var notice = string.Join("; ", result.SendAsSides!.Select(side => (side with { Reason = null, Note = null }).Describe(grant))); // as the CSV notice says the sides
        Assert.Contains($"{SendAsSide.ExchangeOnline}: NOT attempted", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("FAILED", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACloudOnlyMailbox_HasNoOnPremisesRow_AndItsOwnRowNamesNoSide()
    {
        var result = await Change(new Service(_h), grant: true, CloudOnly(), onPrem: null);

        var row = Assert.Single(Record(result, CloudOnly()));

        Assert.Equal("AddSendAs", row.GetProperty("action").GetString());
        Assert.False(row.TryGetProperty(MailboxPermissionService.SendAsSideAuditKey, out _));
        Assert.Equal("SendAs", MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant: true));
    }

    // ---- the CSV loop, and the grantee's account bound for real ---------------------------------------------------

    private const string CloudBox = "cloudbox@contoso.test";
    private const string SyncedBox = "syncedbox@contoso.test";
    private const string BrokenBox = "brokenbox@contoso.test";
    private const string SyncedGrantee = "grantee@contoso.test";
    private const string OtherGrantee = "second@contoso.test";
    private const string CloudGrantee = "cloudgrantee@contoso.test";
    private static readonly Guid CloudBoxGuid = Guid.Parse("1d1d1d1d-1111-4222-8333-444444444444");
    private static readonly Guid SyncedBoxGuid = Guid.Parse("2e2e2e2e-1111-4222-8333-444444444444");
    private static readonly Guid BrokenBoxGuid = Guid.Parse("3f3f3f3f-1111-4222-8333-444444444444");

    /// <summary>
    /// A real validator over the stand-in forest and Graph: two synced mailboxes and two synced grantees, each bound to
    /// its account by the SID Graph reports, and one cloud-only mailbox and one cloud-only grantee.
    /// </summary>
    private PermissionValidator HybridValidator()
    {
        var resolver = ExchangeWriteHarness.ExchangeKnows(CloudBox, CloudBox, CloudBoxGuid);
        void Synced(string address, string sam, Guid? mailbox)
        {
            var account = _h.Forest.AddUser(sam, upn: address, mail: address, proxies: [$"SMTP:{address}"]);
            _h.GraphSids["ext-" + address] = account.Sid;
            resolver.ResolveRecipientAsync(address).Returns(
                Named(new ResolvedRecipient(address, "ext-" + address, "UserMailbox", ExistsOnPrem: true, ExchangeGuid: mailbox), grantee: mailbox is null));
        }

        _h.AddMailbox(CloudBox, CloudBoxGuid);
        _h.AddMailbox(SyncedBox, SyncedBoxGuid);
        _h.AddMailbox(BrokenBox, BrokenBoxGuid);
        Synced(SyncedBox, "syncedbox", SyncedBoxGuid);
        Synced(BrokenBox, "brokenbox", BrokenBoxGuid);
        Synced(SyncedGrantee, "grantee", null);
        Synced(OtherGrantee, "second", null);
        resolver.ResolveRecipientAsync(CloudGrantee).Returns(
            Named(new ResolvedRecipient(CloudGrantee, "ext-" + CloudGrantee, "UserMailbox", ExistsOnPrem: false)));

        var vip = _h.Forest.AddUser("vip", upn: "vip@contoso.test", mail: "vip@contoso.test", proxies: ["SMTP:vip@contoso.test"]);
        return _h.ProtectedValidator(resolver, new ProtectedPrincipalConfig { Groups = [_h.Forest.AddGroup("VIP Staff", members: [vip]).Sid!] });
    }

    [Fact]
    public async Task TheValidator_CarriesTheSyncState_AndBindsASyncedGranteeToItsAccount_NeverACloudOnlyOne()
    {
        var validator = HybridValidator();

        var synced = await validator.ValidateTargetMailboxAsync(SyncedBox, _h.Operator, "MailboxPermissions");
        var cloud = await validator.ValidateTargetMailboxAsync(CloudBox, _h.Operator, "MailboxPermissions");
        var grantee = await validator.BindGranteeOnPremAsync(SyncedGrantee);
        var cloudGrantee = await validator.BindGranteeOnPremAsync(CloudGrantee);
        var nobody = await validator.BindGranteeOnPremAsync("nobody@contoso.test");

        Assert.Null(synced.Error);
        Assert.True(synced.Mailbox!.Synced);
        Assert.False(string.IsNullOrWhiteSpace(synced.Mailbox.DirectoryObjectGuid));
        Assert.Null(cloud.Error);
        Assert.False(cloud.Mailbox!.Synced);
        Assert.Null(cloud.Mailbox.DirectoryObjectGuid);

        Assert.False(grantee.CloudOnly);
        Assert.True(Guid.TryParse(grantee.DirectoryObjectGuid, out _), grantee.Problem);
        Assert.NotEqual(synced.Mailbox.DirectoryObjectGuid, grantee.DirectoryObjectGuid);
        Assert.True(cloudGrantee.CloudOnly);
        Assert.Null(cloudGrantee.DirectoryObjectGuid);
        Assert.False(nobody.CloudOnly);
        Assert.Null(nobody.DirectoryObjectGuid);
        Assert.Contains("Exchange Online holds no recipient", nobody.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASyncedGranteeGraphCannotBeAskedAbout_IsUnbound_NeverReadAsCloudOnly()
    {
        var validator = HybridValidator();
        _h.GraphSids.Remove("ext-" + SyncedGrantee);

        var grantee = await validator.BindGranteeOnPremAsync(SyncedGrantee);

        Assert.False(grantee.CloudOnly);
        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal($"the on-premises account of '{SyncedGrantee}' could not be identified: its on-premises SID could not be read from Microsoft Graph: not scripted",
            grantee.Problem);
    }

    // ---- a synced group as grantee, and a mailbox bound for the change --------------------------------------------

    private const string SyncedGroup = "sendas-team@contoso.test";

    /// <summary>Exchange Online names a synced mail-enabled security group; the forest holds it; Graph reports its SID as a group's.</summary>
    private (PermissionValidator Validator, SelfGrantDirectoryStandIn.Entry Group) HybridValidatorWithAGroup()
    {
        var resolver = ExchangeWriteHarness.ExchangeKnows(CloudBox, CloudBox, CloudBoxGuid);
        resolver.ResolveRecipientAsync(SyncedGroup).Returns(Named(new ResolvedRecipient(SyncedGroup, "ext-" + SyncedGroup,
            "MailUniversalSecurityGroup", ExistsOnPrem: true, RecipientTypeDetails: "MailUniversalSecurityGroup")));
        var member = _h.Forest.AddUser("member", upn: "member@contoso.test", mail: "member@contoso.test", proxies: ["SMTP:member@contoso.test"]);
        var group = _h.Forest.AddGroup("SendAs Team", mail: SyncedGroup, members: [member]);
        _h.GraphGroupSids["ext-" + SyncedGroup] = group.Sid;
        var mailboxAccount = _h.Forest.AddUser("syncedbox", upn: SyncedBox, mail: SyncedBox, proxies: [$"SMTP:{SyncedBox}"]);
        _h.GraphSids["ext-" + SyncedBox] = mailboxAccount.Sid;
        _h.AddMailbox(SyncedBox, SyncedBoxGuid);
        resolver.ResolveRecipientAsync(SyncedBox).Returns(
            new ResolvedRecipient(SyncedBox, "ext-" + SyncedBox, "UserMailbox", ExistsOnPrem: true, ExchangeGuid: SyncedBoxGuid));
        var vip = _h.Forest.AddUser("vip", upn: "vip@contoso.test", mail: "vip@contoso.test", proxies: ["SMTP:vip@contoso.test"]);
        return (_h.ProtectedValidator(resolver, new ProtectedPrincipalConfig { Groups = [_h.Forest.AddGroup("VIP Staff", members: [vip]).Sid!] }), group);
    }

    [Fact]
    public async Task ASyncedGroupAsGrantee_IsBoundToTheOneGroupHoldingTheSidGraphReports()
    {
        var (validator, group) = HybridValidatorWithAGroup();

        var grantee = await validator.BindGranteeOnPremAsync(SyncedGroup);

        Assert.Null(grantee.Problem);
        Assert.False(grantee.CloudOnly);
        Assert.Equal(group.Guid, Guid.Parse(grantee.DirectoryObjectGuid!));
    }

    [Fact]
    public async Task ASyncedGroupGraphWillNotAnswerFor_IsUnbound_SayingWhy_NeverCloudOnly()
    {
        var (validator, _) = HybridValidatorWithAGroup();
        _h.GraphGroupSids.Remove("ext-" + SyncedGroup);

        var grantee = await validator.BindGranteeOnPremAsync(SyncedGroup);

        Assert.False(grantee.CloudOnly);
        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Equal($"the on-premises group of '{SyncedGroup}' could not be identified: its on-premises SID could not be read from Microsoft Graph: not scripted",
            grantee.Problem);
    }

    [Fact]
    public async Task ASyncedGroupWhoseSidAUserAccountHolds_IsUnbound_TheObjectIsNotOfTheKindExchangeNamed()
    {
        var (validator, _) = HybridValidatorWithAGroup();
        _h.GraphGroupSids["ext-" + SyncedGroup] = _h.Forest.AddUser("impostor").Sid;

        var grantee = await validator.BindGranteeOnPremAsync(SyncedGroup);

        Assert.Null(grantee.DirectoryObjectGuid);
        Assert.Contains("the on-premises object holding its SID is not a group", grantee.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMailboxWhoseCheckBoundNoAccount_IsBoundBySid_ToTheAccountTheFullCheckBinds_AndOnlyWhileItIsStillThatMailbox()
    {
        var validator = HybridValidator();
        var full = (await validator.ValidateTargetMailboxAsync(SyncedBox, _h.Operator, "MailboxPermissions")).Mailbox!;

        var bound = await validator.BindMailboxOnPremAsync(SyncedBox, ExchangeWriteHarness.Validated(SyncedBoxGuid, directoryObjectGuid: null, synced: true));
        var carried = await validator.BindMailboxOnPremAsync(SyncedBox, full);
        var cloudOnly = await validator.BindMailboxOnPremAsync(CloudBox, ExchangeWriteHarness.Validated(CloudBoxGuid, synced: false));
        var another = await validator.BindMailboxOnPremAsync(SyncedBox, ExchangeWriteHarness.Validated(BrokenBoxGuid, directoryObjectGuid: null, synced: true));

        Assert.Equal(full.DirectoryObjectGuid, bound.DirectoryObjectGuid);
        Assert.Equal(full.DirectoryObjectGuid, carried.DirectoryObjectGuid);
        Assert.True(cloudOnly.CloudOnly);
        Assert.Null(another.DirectoryObjectGuid);
        Assert.Equal($"Exchange Online no longer resolves '{SyncedBox}' to the mailbox that was checked", another.Problem);
    }

    [Fact]
    public async Task WithNoProtectedPrincipalConfiguration_ASyncedSendAsRowWhoseAccountCannotBeBound_IsRefused_BeforeAnythingIsWritten()
    {
        // The legacy path: the target check binds no account, and this validator's service has no SID source to bind one with.
        var resolver = ExchangeWriteHarness.ExchangeKnows(SyncedBox, SyncedBox, SyncedBoxGuid);
        resolver.ResolveRecipientAsync(SyncedBox).Returns(
            new ResolvedRecipient(SyncedBox, "ext-" + SyncedBox, "UserMailbox", ExistsOnPrem: true, ExchangeGuid: SyncedBoxGuid));
        resolver.ResolveRecipientAsync(CloudGrantee).Returns(Named(new ResolvedRecipient(CloudGrantee, "ext-" + CloudGrantee, "UserMailbox", ExistsOnPrem: false)));
        _h.AddMailbox(SyncedBox, SyncedBoxGuid);
        var email = Mail();

        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{SyncedBox},{CloudGrantee},False,True,False\n")),
            isAdd: true, _h.NothingProtectedValidator(resolver), ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100",
            actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.StartsWith($"Refused: '{SyncedBox}' is directory-synced, so Send As has to be written on its on-premises account as well, and that account could not be identified (", entry.Message, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was written.", entry.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Writes);
    }

    [Fact]
    public async Task TheBulkLoop_GrantsToASyncedGroup_OnBothSides_NamingTheGroupsOwnAccount()
    {
        var (validator, group) = HybridValidatorWithAGroup();
        var email = Mail();
        var mailboxAccount = (await validator.ValidateTargetMailboxAsync(SyncedBox, _h.Operator, "MailboxPermissions")).Mailbox!.DirectoryObjectGuid!;
        var onPremIdentity = _h.AddOnPremAccount(mailboxAccount);
        var groupAccount = (await validator.BindGranteeOnPremAsync(SyncedGroup)).DirectoryObjectGuid!;

        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{SyncedBox},{SyncedGroup},False,True,False\n")),
            isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator,
            permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal(1, bulk.SuccessCount);
        Assert.Equal(group.Guid, Guid.Parse(groupAccount));
        var write = Assert.Single(_h.CallsTo("Add-ADPermission"));
        Assert.Equal(onPremIdentity, ExchangeWriteHarness.Bound(write, "Identity")?.ToString());
        Assert.Equal(groupAccount, ExchangeWriteHarness.Bound(write, "User")?.ToString());
    }

    [Fact]
    public async Task TheBulkLoop_RefusesARowWhoseSyncedGroupCannotBeBound_BeforeAnythingIsWritten()
    {
        var (validator, _) = HybridValidatorWithAGroup();
        var email = Mail();
        _h.GraphGroupSids.Remove("ext-" + SyncedGroup);

        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{SyncedBox},{SyncedGroup},False,True,False\n")),
            isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator,
            permission: WriteAuthorityStandIn.Permission(_ => true));

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Equal($"Refused: '{SyncedBox}' is directory-synced, so Send As has to be written on-premises as well, and the on-premises group of "
            + $"'{SyncedGroup}' could not be identified: its on-premises SID could not be read from Microsoft Graph: not scripted. Nothing was written.", entry.Message);
        Assert.Empty(_h.Writes);
        Assert.DoesNotContain(email.ReceivedCalls(), call => call.GetMethodInfo().Name is "SendUserNotificationAsync" or "SendOwnerNotificationAsync");
    }

    // A Send As removal typed as a SID on a synced mailbox is made on the side the mailbox lives on alone: the row and the
    // run's administrators' mail say so, and how an entry on the other side is removed.
    [Fact]
    public async Task TheBulkLoop_ASendAsRemovalTypedAsASidOnASyncedMailbox_SaysItWasMadeOnOneSideAlone_InTheRowAndTheRunsMail()
    {
        const string sid = "S-1-5-21-1111111111-2222222222-3333333333-4321";
        var validator = HybridValidator();
        _h.SendAsEntries[$"EXO|{SyncedBoxGuid:D}|{sid}"] = true;

        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{SyncedBox},{sid},False,True,False\n")),
            isAdd: false, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, Mail(), "10.0.0.5", "INC100", actingUser: _h.Operator,
            permission: WriteAuthorityStandIn.Permission(_ => true));

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("SUCCESS", entry.Status);
        var note = $"A Send As removal typed as a SID is made in Exchange Online alone: an entry for {sid} on-premises is not touched - remove one there with Remove-ADPermission on the mailbox's account, or here by the holder's name if a directory still finds it.";
        Assert.EndsWith(note, entry.Message, StringComparison.Ordinal);
        Assert.Equal(note, entry.WrittenOnOneSide);
        Assert.Contains($"ONE SIDE ONLY - data row 1: {SyncedBox} / {sid} (SendAs): {note}", bulk.AdminMailDetail(), StringComparison.Ordinal);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
    }

    [Theory]
    [InlineData(false, true, true, "S-1-5-21-1-2-3-500", true)]   // the one case: a Send As removal by SID on a synced mailbox
    [InlineData(true, true, true, "S-1-5-21-1-2-3-500", false)]   // a grant reads no SID
    [InlineData(false, false, true, "S-1-5-21-1-2-3-500", false)] // Full Access alone has one side
    [InlineData(false, true, false, "S-1-5-21-1-2-3-500", false)] // a mailbox that is not synced has one side
    [InlineData(false, true, true, "jdoe@contoso.test", false)]    // a name is bound on both sides
    [InlineData(false, true, true, "S-1-5-11", false)]             // a well-known principal has no Exchange Online entry
    public void WrittenOnOneSideBySid_IsSaidOnlyForASendAsRemovalTypedAsASidOnASyncedMailbox(bool grant, bool sendAs, bool synced, string user, bool said)
    {
        var mailbox = ExchangeWriteHarness.Validated(SyncedBoxGuid, "6b6b6b6b-eeee-4fff-8aaa-bbbbbbbbbbbb", synced: synced);

        var note = MailboxPermissionService.WrittenOnOneSideBySid(user, removal: !grant, sendAs, mailbox, livesOnPrem: true);

        Assert.Equal(said, note is not null);
        if (said)
        {
            Assert.StartsWith($"A Send As removal typed as a SID is made on-premises alone: an entry for {user} in Exchange Online is not touched", note, StringComparison.Ordinal);
            var result = PermissionResult.Ok("SendAs rights removed.");
            Assert.Equal($"SendAs rights removed. {note}", MailboxPermissionService.SayingAlso(result, note).Message);
            Assert.Equal($"SendAs ({note})", MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant: false, note));
        }
    }

    [Fact]
    public async Task TheBulkLoop_HoldsEachRowToBothSides_CountsARowMissingASideAsFailed_AndSendsItsOwnMails()
    {
        var validator = HybridValidator();
        var email = Mail();
        // The synced mailbox's account is known to on-premises Exchange; the broken one's is not, so its on-premises write fails.
        var syncedAccount = (await validator.ValidateTargetMailboxAsync(SyncedBox, _h.Operator, "MailboxPermissions")).Mailbox!.DirectoryObjectGuid!;
        var granteeAccount = (await validator.BindGranteeOnPremAsync(SyncedGrantee)).DirectoryObjectGuid!;
        var onPremIdentity = _h.AddOnPremAccount(syncedAccount);

        var csv = "Target,User,FullAccess,SendAs,AutoMapping\n"
            + $"{CloudBox},{SyncedGrantee},False,True,False\n"
            + $"{SyncedBox},{SyncedGrantee},False,True,False\n"
            + $"{BrokenBox},{OtherGrantee},False,True,False\n"
            + $"{SyncedBox},{CloudGrantee},False,True,False\n";
        var service = new Service(_h);
        var bulk = await service.ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(csv)), isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName,
            _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal(4, bulk.TotalRows);
        Assert.Equal(3, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        Assert.Equal(["SUCCESS", "SUCCESS", "FAILED", "SUCCESS"], bulk.Entries.Select(entry => entry.Status));
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises", bulk.Entries[2].Message, StringComparison.Ordinal);
        Assert.Contains(BrokenBox, Assert.Single(bulk.Errors), StringComparison.Ordinal);

        // Exchange Online took all four; on-premises one entry, on the synced mailbox's account, for the synced grantee's.
        Assert.Equal(4, _h.CallsTo("Add-RecipientPermission").Count);
        var write = Assert.Single(_h.CallsTo("Add-ADPermission"));
        Assert.Equal(onPremIdentity, ExchangeWriteHarness.Bound(write, "Identity")?.ToString());
        Assert.Equal(granteeAccount, ExchangeWriteHarness.Bound(write, "User")?.ToString());
        Assert.Equal(2, service.Connects); // the two rows with an on-premises half; the cloud-only mailbox and grantee open none

        var rows = _h.AuditRows();
        var changes = rows.Where(r => r.GetProperty("action").GetString() == "BulkAdd_SendAs").ToList();
        Assert.Equal(["Success", "Success", "Failed", "Success"], changes.Select(r => r.GetProperty("result").GetString()));
        Assert.False(changes[0].TryGetProperty(MailboxPermissionService.SendAsSideAuditKey, out _));
        Assert.Equal(SendAsSide.ExchangeOnline, changes[1].GetProperty(MailboxPermissionService.SendAsSideAuditKey).GetString());

        var sides = rows.Where(r => r.GetProperty("action").GetString() == "BulkAdd_OnPrem_SendAs").ToList();
        Assert.Equal(3, sides.Count);
        Assert.Equal(["Success", "Failed", "Success"], sides.Select(r => r.GetProperty("result").GetString()));
        Assert.Equal(["Confirmed", "Failed", "NotNeeded"], sides.Select(r => r.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString()));
        Assert.Equal(syncedAccount, sides[0].GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
        Assert.Equal(granteeAccount, sides[0].GetProperty(MailboxPermissionService.GranteeDirectoryAuditKey).GetString());
        Assert.True(Guid.TryParse(changes[1].GetProperty(MailboxPermissionService.GranteeAuditKey).GetString(), out _));
        // A mailbox with one side names the recipient its write was sent for as well: no command names a grantee as typed.
        Assert.True(Guid.TryParse(changes[0].GetProperty(MailboxPermissionService.GranteeAuditKey).GetString(), out _));
        Assert.False(sides[2].GetProperty("mutationAttempted").GetBoolean());
        Assert.Contains("has no on-premises account", sides[2].GetProperty(MailboxPermissionService.SendAsSideNoteAuditKey).GetString(), StringComparison.Ordinal);

        // The row missing its on-premises half has mails of its own: the admins' follow-up, and its grantee and owner told
        // it works from cloud mailboxes only. None goes for a row that is whole.
        await email.Received(1).SendHalfOwedAdminNotificationAsync(ExchangeWriteHarness.OperatorLogonName, "10.0.0.5", BrokenBox, OtherGrantee, true,
            Arg.Any<string>(), "INC100", Arg.Is<string?>(notTold => notTold == null));
        await email.Received(1).SendHalfAppliedUserNotificationAsync(OtherGrantee, BrokenBox, ExchangeWriteHarness.OperatorLogonName, true);
        await email.Received(1).SendHalfAppliedOwnerNotificationAsync(BrokenBox, OtherGrantee, ExchangeWriteHarness.OperatorLogonName, true);
        Assert.Equal(3, email.ReceivedCalls().Count(call => HalfAppliedMails.Contains(call.GetMethodInfo().Name)));

        // The people of the three applied rows are told by the ordinary mails; the half-applied row gets none of those.
        var told = email.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name is "SendUserNotificationAsync" or "SendOwnerNotificationAsync"
                or "SendUserDigestNotificationAsync" or "SendOwnerDigestNotificationAsync")
            .SelectMany(call => call.GetArguments()).OfType<string>().ToList();
        Assert.Contains(SyncedGrantee, told);
        Assert.Contains(CloudGrantee, told);
        Assert.Contains(SyncedBox, told);
        Assert.DoesNotContain(OtherGrantee, told);
        Assert.DoesNotContain(BrokenBox, told);
    }

    [Fact]
    public async Task ARowMissingItsOnPremisesHalf_SendsNoneOfTheOrdinaryGrantMails()
    {
        var validator = HybridValidator();
        var email = Mail();

        // The broken mailbox's account is not one on-premises Exchange holds: Exchange Online is written, on-premises is not.
        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{BrokenBox},{OtherGrantee},False,True,False\n")),
            isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator,
            permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Single(_h.CallsTo("Add-RecipientPermission"));
        Assert.DoesNotContain(email.ReceivedCalls(), call => call.GetMethodInfo().Name is "SendUserNotificationAsync"
            or "SendOwnerNotificationAsync" or "SendUserDigestNotificationAsync" or "SendOwnerDigestNotificationAsync");
        Assert.Equal(1, bulk.FailedCount);

        // The run's administrator mail names the row and says which side is in place and which is not.
        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("Exchange Online: granted and confirmed; on-premises: FAILED", entry.SendAsSides);
        Assert.False(entry.Unconfirmed);
        var lines = bulk.AdminMailDetail()!.Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.Equal("1 of 1 row(s) failed.", lines[0]);
        Assert.StartsWith($"FAILED - data row 1: {BrokenBox} / {OtherGrantee} (SendAs): Failed on {BrokenBox}: SendAs: Send As was granted in Exchange Online but NOT on-premises: ",
            lines[1], StringComparison.Ordinal);
        Assert.EndsWith(" [Send As sides - Exchange Online: granted and confirmed; on-premises: FAILED]", lines[1], StringComparison.Ordinal);
        Assert.Equal("Every row's outcome is in the run's report (Download Full Report, on the page) and in the audit log.", lines[3]);
    }

    // A CSV removal on a cloud-only mailbox with no entry of the grantee's own to remove, and an inherited entry that
    // still grants Send As: the row and the run's administrators' mail say both - never that the grantee did not have it.
    [Fact]
    public async Task ACsvRemovalOnACloudOnlyMailbox_WithNothingToRemove_AndAnInheritedEntry_SaysBothFacts_InTheRowAndTheRunMail()
    {
        var validator = HybridValidator();
        var grantee = (Guid)((Hashtable)_h.Mailboxes[CloudGrantee]!)["Guid"]!;
        _h.SendAsInherited[$"EXO|{CloudBoxGuid:D}|{grantee:D}"] = true;
        _h.Warnings["Remove-RecipientPermission"] = "Can't remove the access control entry on the object because the ACE isn't present.";

        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{CloudBox},{CloudGrantee},False,True,False\n")),
            isAdd: false, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, Mail(), "10.0.0.5", "INC100", actingUser: _h.Operator,
            permission: WriteAuthorityStandIn.Permission(_ => true));

        var entry = Assert.Single(bulk.Entries);
        Assert.Equal("SUCCESS", entry.Status);
        var still = $"Note: {MailboxPermissionService.InheritedEntryStillGrants} in Exchange Online, so {CloudGrantee} can still send as this mailbox.";
        Assert.Equal($"No change: {CloudGrantee} had no SendAs entry of their own on {CloudBox} to remove (Exchange reported nothing to remove). {still}", entry.Message);
        var mail = bulk.AdminMailDetail();
        Assert.NotNull(mail);
        Assert.Contains($"STILL ALLOWED - data row 1: {CloudBox} / {CloudGrantee} ({entry.Permission}): {still}", mail.Split('\n'));
    }

    [Fact]
    public async Task ACsvRowWhoseAuditRowsWereNotWritten_SaysSoInItsEntry_AndItsResultStands()
    {
        var validator = HybridValidator();
        var email = Mail();
        _h.AddOnPremAccount((await validator.ValidateTargetMailboxAsync(SyncedBox, _h.Operator, "MailboxPermissions")).Mailbox!.DirectoryObjectGuid!);
        var csv = "Target,User,FullAccess,SendAs,AutoMapping\n"
            + $"{SyncedBox},{SyncedGrantee},False,True,False\n"
            + $"{BrokenBox},{OtherGrantee},False,True,False\n";

        // The audit file of this minute and the next held with no sharing: the writer drops each row and says so.
        var now = DateTime.Now;
        var held = new[] { now, now.AddMinutes(1) }.Select(date => _h.Jsonl.GetAuditLogPaths(date).Last()).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)).ToList();
        BulkOperationResult bulk;
        try
        {
            bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(csv)), isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName,
                _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));
        }
        finally
        {
            held.ForEach(stream => stream.Dispose());
        }

        Assert.Equal(["SUCCESS", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.Equal(1, bulk.SuccessCount);
        Assert.All(bulk.Entries, entry => Assert.EndsWith(" " + SelfGrantRefusalRecord.AuditRowNotWritten, entry.Message, StringComparison.Ordinal));
        Assert.EndsWith(" " + SelfGrantRefusalRecord.AuditRowNotWritten, Assert.Single(bulk.Errors), StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Add-ADPermission")); // the writes were made; only their record was not
    }

    [Fact]
    public async Task TheBulkLoop_GivenNoAuthorizationReCheck_RefusesASyncedSendAsRow_BeforeAnythingIsWritten()
    {
        var validator = HybridValidator();
        var email = Mail();

        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{SyncedBox},{SyncedGrantee},False,True,False\n")),
            isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator);

        Assert.Equal(0, bulk.SuccessCount);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, Assert.Single(bulk.Entries).Message);
        Assert.Empty(_h.Writes);
    }

    [Fact]
    public async Task ThePage_HandsItsCsvRunItsOwnReAuthorization_WhichASyncedSendAsRowAsksBeforeEachSide()
    {
        var validator = HybridValidator();
        _h.AddOnPremAccount((await validator.ValidateTargetMailboxAsync(SyncedBox, _h.Operator, "MailboxPermissions")).Mailbox!.DirectoryObjectGuid!);
        _h.Calls.Clear();

        // The operator may use the module as the run starts, as the row is routed and as its Exchange Online side is
        // written (and immediately before its first command), and no longer when its on-premises side is about to be: the
        // page's own re-check, run through its code.
        var run = await PermissionPagesCsvRunner.ProcessBulkAsync(_h, new Service(_h), validator, Mail(), grant: true,
            (policy, before) => policy != "MailboxPermissions" || before < 4,
            $"Target,User,FullAccess,SendAs,AutoMapping\n{SyncedBox},{SyncedGrantee},False,True,False\n");

        var entry = Assert.Single(run.Bulk!.Entries);
        Assert.Equal("FAILED", entry.Status);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: authorization was refused before the on-premises write "
            + "(Authorization denied). Nothing was written on-premises.", entry.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Add-RecipientPermission"));
        Assert.Empty(_h.CallsTo("Add-ADPermission"));
        Assert.Equal(Enumerable.Repeat("MailboxPermissions", 5), run.PoliciesAsked);
    }

    // The cloud branch of a CSV row's Send As: the module's permission, refused immediately before the on-premises side
    // of a synced cloud mailbox, is the run's refusal - a later row is refused in its words, with nothing sent and the
    // permission not asked again, though the store would now answer that it is held.
    [Fact]
    public async Task ACsvRunsPermissionRefusedAtACloudRowsOnPremisesSide_IsTheRunsRefusal_AndALaterRowIsRefusedInItsWords()
    {
        var validator = HybridValidator();
        _h.AddOnPremAccount((await validator.ValidateTargetMailboxAsync(SyncedBox, _h.Operator, "MailboxPermissions")).Mailbox!.DirectoryObjectGuid!);
        _h.Calls.Clear();
        var asked = 0;
        var askedAtTheRefusal = 0;
        var refusedOnce = false;

        // Held until the row's Exchange Online side is written, refused once immediately after it, held again from then on.
        bool Holds()
        {
            Interlocked.Increment(ref asked);
            if (refusedOnce || _h.CallsTo("Add-RecipientPermission").Count == 0)
                return true;
            refusedOnce = true;
            askedAtTheRefusal = asked;
            return false;
        }

        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{SyncedBox},{SyncedGrantee},False,True,False\n{SyncedBox},{SyncedGrantee},True,False,False\n")),
            isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, Mail(), "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => Holds(), Denied));

        Assert.True(refusedOnce);
        Assert.Equal(["FAILED", "FAILED"], bulk.Entries.Select(entry => entry.Status));
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: authorization was refused before the on-premises write",
            bulk.Entries[0].Message, StringComparison.Ordinal); // the first side's own outcome is kept
        Assert.Single(_h.CallsTo("Add-RecipientPermission"));
        Assert.Empty(_h.CallsTo("Add-ADPermission"));
        Assert.Equal(Denied, bulk.Entries[1].Message);
        Assert.Empty(_h.CallsTo("Add-MailboxPermission")); // the later row sent nothing
        Assert.Equal(askedAtTheRefusal, asked); // nothing more was asked after the refusal
    }

    // ---- the page hands the service what the on-premises half needs ------------------------------------------------

    [Fact]
    public void ThePage_BindsTheGranteeBeforeTheWrite_HandsBothWritesTheOnPremisesHalf_AndRecordsItsSide()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Components", "Pages", "MailboxPermissions.razor"));

        var bind = page.IndexOf("new SendAsOnPrem(await Validator.BindGranteeOnPremAsync(user), await Validator.BindMailboxOnPremAsync(target, validation.Mailbox))", StringComparison.Ordinal);
        var write = page.IndexOf("await MailboxService.AddMailboxPermissionsAsync(target, validation.Mailbox, user, fullAccess, sendAs, autoMap, activity.CancellationToken, sendAsOnPrem, authority)", StringComparison.Ordinal);
        Assert.True(bind > 0 && write > bind, "the grantee is bound to its on-premises account before the grant is written");
        Assert.Contains("sendAs && validation.Mailbox?.Synced == true", page, StringComparison.Ordinal);
        Assert.Contains("await MailboxService.RemoveMailboxPermissionsAsync(target, validation.Mailbox, user, fullAccess, sendAs, activity.CancellationToken, sendAsOnPrem, authority)", page, StringComparison.Ordinal);
        Assert.Contains("MailboxPermissionService.LogOnPremSendAsSide(Audit, actor, ipAddress,", page, StringComparison.Ordinal);
        Assert.Contains("MailboxPermissionService.RightsWithSendAsSides(permType, opResult, isAdd, oneSide)", page, StringComparison.Ordinal);
        Assert.Contains("await MailboxPermissionService.NotifyHalfOwedAsync(Email, opResult, actor, ipAddress, target, user, isAdd, ticket, Logger);", page, StringComparison.Ordinal);
        Assert.Contains("Audit, Email, ipAddress, ticket, recheck.Operator!, permission, firstAsk.AccountRead)", page, StringComparison.Ordinal);
        // The person mails still go only for the rights the result names as applied.
        Assert.Contains("var applied = opResult.AppliedRights ?? [];", page, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ExchangeAdminWeb.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
