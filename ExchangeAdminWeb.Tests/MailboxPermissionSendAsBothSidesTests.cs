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

        public Service(ExchangeWriteHarness h, string? serverUri = "http://onprem.invalid/PowerShell")
            : base(h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["OnPremExchange:ServerUri"] = serverUri }).Build(), null!, h.Trace) => _h = h;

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

    private static SendAsOnPrem Bound(Func<Task<string?>>? reauthorize = null) =>
        new(OnPremGrantee.Bound(GranteeAccount), reauthorize ?? (() => Task.FromResult<string?>(null)));

    private static Task<PermissionResult> Change(Service service, bool grant, ValidatedMailbox? mailbox, SendAsOnPrem? onPrem, bool fullAccess = false) => grant
        ? service.AddMailboxPermissionsAsync(Typed, mailbox, Trustee, fullAccess, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken, onPrem)
        : service.RemoveMailboxPermissionsAsync(Typed, mailbox, Trustee, fullAccess, sendAs: true, TestContext.Current.CancellationToken, onPrem);

    private static SendAsSide Side(PermissionResult result, string side) => Assert.Single(result.SendAsSides!, s => s.Side == side);

    private string ExoEntry => $"EXO|{Mailbox:D}|{Trustee}";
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
            fullAccess: true, sendAs: false, autoMapping: false, TestContext.Current.CancellationToken);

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
        Assert.Equal(2, remote.Count);
        Assert.Equal(MailboxPermissionService.OnPremSendAsGrantScript, remote[0]["Script"]);
        Assert.Equal(MailboxPermissionService.OnPremSendAsReadScript, remote[1]["Script"]);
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
            + "Send As - Exchange Online: granted and confirmed; on-premises: granted and confirmed.", result.Message);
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
        _h.Failures["Add-ADPermission"] = "Access is denied for the stand-in.";

        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Empty(result.AppliedRights ?? []);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: on-premises Exchange refused the write: ", result.Message, StringComparison.Ordinal);
        Assert.Contains("Access is denied for the stand-in", result.Message, StringComparison.Ordinal);
        Assert.Contains("On-premises senders will be refused until this is fixed. The Exchange Online grant was left in place", result.Message, StringComparison.Ordinal);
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
        _h.Failures["Add-RecipientPermission"] = "The trustee is not valid for the stand-in.";
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains("The trustee is not valid for the stand-in", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.Failed, Side(result, SendAsSide.ExchangeOnline).State);
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
        Assert.False(Side(result, SendAsSide.OnPremises).Attempted);
    }

    [Fact]
    public async Task TheOnPremisesSecretUnset_FailsTheRight_WithThatReason_AndNothingIsAttemptedOnPremises()
    {
        var service = new Service(_h) { SecretUnset = true };

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: ", result.Message, StringComparison.Ordinal);
        Assert.Contains(ExchangeServiceBase.OnPremCredentialsUnavailable, result.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was written on-premises.", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task TheOnPremisesServerUnset_FailsTheRight_WithThatReason_AndAsksForNoCredential(string? serverUri)
    {
        var service = new Service(_h, serverUri);

        var result = await Change(service, grant: true, Synced(), Bound());

        Assert.False(result.Success);
        Assert.Contains(ExchangeServiceBase.OnPremNotConfigured, result.Message, StringComparison.Ordinal);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.Connects);
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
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
        _h.Failures["Add-ADPermission"] = "Access is denied for the stand-in.";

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
        Assert.Equal(0, service.CredentialRequests);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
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
    public async Task AnExchangeOnlineReadBackThatFails_FailsTheRight_SayingTheGrantWasAccepted()
    {
        _h.Failures["Get-RecipientPermission"] = "The stand-in could not read the permissions.";

        var result = await Change(new Service(_h), grant: true, CloudOnly(), onPrem: null);

        Assert.False(result.Success);
        Assert.Contains("Exchange Online accepted the grant, but it could not be read back", result.Message, StringComparison.Ordinal);
        Assert.Contains("The stand-in could not read the permissions", result.Message, StringComparison.Ordinal);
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

        Assert.Equal(expected, MailboxPermissionService.ShowsSendAs(row, ownEntriesOnly));
    }

    // ---- authorization, re-checked before each side ---------------------------------------------------------------

    [Fact]
    public async Task AuthorizationLostBeforeTheFirstSide_WritesNothing()
    {
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound(() => Task.FromResult<string?>(Denied)));

        Assert.False(result.Success);
        Assert.Equal(Denied, result.Message);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
        Assert.Equal(0, service.CredentialRequests);
    }

    [Fact]
    public async Task AuthorizationLostBetweenTheSides_LeavesTheOnPremisesHalfUnwritten_AndFailsTheRight()
    {
        var asked = 0;
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(), Bound(() => Task.FromResult(++asked == 1 ? null : Denied)));

        Assert.Equal(2, asked);
        Assert.False(result.Success);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: authorization was refused before the on-premises write", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Add-RecipientPermission"));
        Assert.Equal(0, service.CredentialRequests);
        Assert.Equal(0, service.Connects);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.NotAttempted, Side(result, SendAsSide.OnPremises).State);
    }

    [Fact]
    public async Task AnAuthorizationReCheckThatThrows_Refuses_AndIsNeverReadAsStillAuthorized()
    {
        var result = await Change(new Service(_h), grant: true, Synced(),
            Bound(() => Task.FromException<string?>(new InvalidOperationException("the stand-in provider is gone"))));

        Assert.False(result.Success);
        Assert.Equal("Authorization could not be re-checked. Nothing was written.", result.Message);
        Assert.Empty(_h.Calls);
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

        var result = await Change(service, grant, Synced(), new SendAsOnPrem(OnPremGrantee.NoOnPremAccount, () => Task.FromResult<string?>(null)));

        Assert.True(result.Success, result.Message);
        Assert.Equal(["SendAs"], result.AppliedRights);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        Assert.Equal(SendAsSideState.NotNeeded, Side(result, SendAsSide.OnPremises).State);
        Assert.Contains($"on-premises: not needed ({Trustee} has no on-premises account, so no on-premises entry can name them)", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASyncedGranteeWhoseAccountCouldNotBeBound_FailsTheRight_WithTheBindersReason_AndWritesNothingOnPremises()
    {
        var service = new Service(_h);

        var result = await Change(service, grant: true, Synced(),
            new SendAsOnPrem(OnPremGrantee.Unbound("'jdoe@contoso.test' is directory-synced, but its on-premises account could not be identified"),
                () => Task.FromResult<string?>(null)));

        Assert.False(result.Success);
        Assert.Contains("Send As was granted in Exchange Online but NOT on-premises: 'jdoe@contoso.test' is directory-synced, but its on-premises account could not be identified. Nothing was written on-premises.", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Empty(_h.CallsTo("Invoke-Command"));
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
        Assert.Equal("Success: SendAs (Send As - Exchange Online: granted and confirmed; on-premises: granted and confirmed.)",
            "Success: " + MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant: true));
    }

    [Fact]
    public async Task AnOnPremisesHalfNeverAttempted_IsRecordedFailed_SayingNothingWasAttempted_AndNamingNoObjectWritten()
    {
        var result = await Change(new Service(_h) { SecretUnset = true }, grant: true, Synced(), Bound());

        var rows = Record(result, Synced());

        var cloud = Assert.Single(rows, r => r.GetProperty("action").GetString() == "AddSendAs");
        Assert.Equal("Failed", cloud.GetProperty("result").GetString());
        Assert.Equal("Confirmed", cloud.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.Contains("NOT on-premises", cloud.GetProperty("error").GetString(), StringComparison.Ordinal);

        var onPrem = Assert.Single(rows, r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");
        Assert.Equal("Failed", onPrem.GetProperty("result").GetString());
        Assert.Equal("NotAttempted", onPrem.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.False(onPrem.GetProperty("mutationAttempted").GetBoolean());
        Assert.Contains(ExchangeServiceBase.OnPremCredentialsUnavailable, onPrem.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(onPrem.TryGetProperty(ValidatedMailbox.DirectoryAuditKey, out _));
        Assert.Contains("on-premises: NOT attempted", MailboxPermissionService.RightsWithSendAsSides("SendAs", result, grant: true), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOnPremisesWriteThatWasRefused_IsRecordedFailed_AsAttempted()
    {
        _h.Failures["Add-ADPermission"] = "Access is denied for the stand-in.";
        var result = await Change(new Service(_h), grant: true, Synced(), Bound());

        var onPrem = Assert.Single(Record(result, Synced()), r => r.GetProperty("action").GetString() == "OnPrem_AddSendAs");

        Assert.Equal("Failed", onPrem.GetProperty("result").GetString());
        Assert.Equal("Failed", onPrem.GetProperty(MailboxPermissionService.SendAsSideStateAuditKey).GetString());
        Assert.False(onPrem.TryGetProperty("mutationAttempted", out _));
        Assert.Equal(MailboxAccount, onPrem.GetProperty(ValidatedMailbox.DirectoryAuditKey).GetString());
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
                new ResolvedRecipient(address, "ext-" + address, "UserMailbox", ExistsOnPrem: true, ExchangeGuid: mailbox));
        }

        _h.AddMailbox(CloudBox, CloudBoxGuid);
        _h.AddMailbox(SyncedBox, SyncedBoxGuid);
        _h.AddMailbox(BrokenBox, BrokenBoxGuid);
        Synced(SyncedBox, "syncedbox", SyncedBoxGuid);
        Synced(BrokenBox, "brokenbox", BrokenBoxGuid);
        Synced(SyncedGrantee, "grantee", null);
        Synced(OtherGrantee, "second", null);
        resolver.ResolveRecipientAsync(CloudGrantee).Returns(
            new ResolvedRecipient(CloudGrantee, "ext-" + CloudGrantee, "UserMailbox", ExistsOnPrem: false));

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
        Assert.Contains("is directory-synced, but its on-premises account could not be identified", grantee.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBulkLoop_HoldsEachRowToBothSides_CountsARowMissingASideAsFailed_AndTellsNobodyOfIt()
    {
        var validator = HybridValidator();
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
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
            _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, reauthorize: () => Task.FromResult<string?>(null));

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
        Assert.False(sides[2].GetProperty("mutationAttempted").GetBoolean());
        Assert.Contains("has no on-premises account", sides[2].GetProperty(MailboxPermissionService.SendAsSideNoteAuditKey).GetString(), StringComparison.Ordinal);

        // The people of the three applied rows are told; nobody is told of the row that is missing its on-premises half.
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
    public async Task ARowMissingItsOnPremisesHalf_SendsNoMailToTheGranteeOrTheOwner()
    {
        var validator = HybridValidator();
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());

        // The broken mailbox's account is not one on-premises Exchange holds: Exchange Online is written, on-premises is not.
        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{BrokenBox},{OtherGrantee},False,True,False\n")),
            isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator,
            reauthorize: () => Task.FromResult<string?>(null));

        Assert.Single(_h.CallsTo("Add-RecipientPermission"));
        Assert.DoesNotContain(email.ReceivedCalls(), call => call.GetMethodInfo().Name is "SendUserNotificationAsync"
            or "SendOwnerNotificationAsync" or "SendUserDigestNotificationAsync" or "SendOwnerDigestNotificationAsync");
        Assert.Equal(1, bulk.FailedCount);
    }

    [Fact]
    public async Task TheBulkLoop_GivenNoAuthorizationReCheck_RefusesASyncedSendAsRow_BeforeAnythingIsWritten()
    {
        var validator = HybridValidator();
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());

        var bulk = await new Service(_h).ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes($"Target,User,FullAccess,SendAs,AutoMapping\n{SyncedBox},{SyncedGrantee},False,True,False\n")),
            isAdd: true, validator, ExchangeWriteHarness.OperatorLogonName, _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator);

        Assert.Equal(0, bulk.SuccessCount);
        Assert.Equal(MailboxPermissionService.SendAsOnPremHalfNotPrepared(SyncedBox), Assert.Single(bulk.Entries).Message);
        Assert.Empty(_h.Writes);
    }

    // ---- the page hands the service what the on-premises half needs ------------------------------------------------

    [Fact]
    public void ThePage_BindsTheGranteeBeforeTheWrite_HandsBothWritesTheOnPremisesHalf_AndRecordsItsSide()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Components", "Pages", "MailboxPermissions.razor"));

        var bind = page.IndexOf("new SendAsOnPrem(await Validator.BindGranteeOnPremAsync(user), ReauthorizeAsync)", StringComparison.Ordinal);
        var write = page.IndexOf("await MailboxService.AddMailboxPermissionsAsync(target, validation.Mailbox, user, fullAccess, sendAs, autoMap, activity.CancellationToken, sendAsOnPrem)", StringComparison.Ordinal);
        Assert.True(bind > 0 && write > bind, "the grantee is bound to its on-premises account before the grant is written");
        Assert.Contains("sendAs && validation.Mailbox?.Synced == true", page, StringComparison.Ordinal);
        Assert.Contains("await MailboxService.RemoveMailboxPermissionsAsync(target, validation.Mailbox, user, fullAccess, sendAs, activity.CancellationToken, sendAsOnPrem)", page, StringComparison.Ordinal);
        Assert.Contains("MailboxPermissionService.LogOnPremSendAsSide(Audit, currentUser, ipAddress,", page, StringComparison.Ordinal);
        Assert.Contains("MailboxPermissionService.RightsWithSendAsSides(permType, opResult, isAdd)", page, StringComparison.Ordinal);
        Assert.Contains("Audit, Email, ipAddress, ticket, bulkAuthState.User, ReauthorizeAsync)", page, StringComparison.Ordinal);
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
