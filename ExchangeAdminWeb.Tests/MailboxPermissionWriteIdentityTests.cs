using System.Management.Automation;
using System.Text;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// aud-a2d, Mailbox Permissions: every write is bound to the mailbox the protected-principal check
/// validated, never to the string the operator typed.
/// </summary>
/// <remarks>
/// The typed string here is an alias Exchange would resolve to a DIFFERENT mailbox - a protected
/// one - so a write that passed the string again would land somewhere the check never looked. The
/// stand-ins record what each cmdlet was bound with (<see cref="ExchangeWriteHarness"/>).
/// </remarks>
public sealed class MailboxPermissionWriteIdentityTests : IDisposable
{
    private const string Typed = "sales";
    private const string Trustee = "jdoe@contoso.test";
    private static readonly Guid Checked = Guid.Parse("0a0a0a0a-1111-4222-8333-444444444444");
    private static readonly Guid Vip = Guid.Parse("0b0b0b0b-5555-4666-8777-888888888888");

    private readonly ExchangeWriteHarness _h = new();

    public MailboxPermissionWriteIdentityTests()
    {
        // The mailbox the check validated, and the protected one the typed alias names in Exchange.
        _h.AddMailbox("shared@contoso.test", Checked);
        _h.AddMailbox("vip@contoso.test", Vip, aliases: Typed);
    }

    public void Dispose() => _h.Dispose();

    private MailboxPermissionService Service() =>
        new(_h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, _h.Config, null!, _h.Trace);

    private static string Identity(Guid guid) => guid.ToString("D");

    [Fact]
    public async Task AGrant_WritesTheValidatedMailbox_NotTheStringTyped()
    {
        var result = await Service().AddMailboxPermissionsAsync(
            Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        Assert.Equal(Identity(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Mailbox")), "Identity"));
        Assert.Equal(Identity(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-MailboxPermission")), "Identity"));
        Assert.Equal(Identity(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-RecipientPermission")), "Identity"));
        Assert.DoesNotContain(_h.Calls.Cast<System.Collections.Hashtable>(),
            call => Equals(ExchangeWriteHarness.Bound(call, "Identity"), Typed));
    }

    [Fact]
    public async Task ARevoke_WritesTheValidatedMailbox_NotTheStringTyped()
    {
        var result = await Service().RemoveMailboxPermissionsAsync(
            Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        Assert.Equal(Identity(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Mailbox")), "Identity"));
        Assert.Equal(Identity(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Remove-MailboxPermission")), "Identity"));
        Assert.Equal(Identity(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Remove-RecipientPermission")), "Identity"));
    }

    // ---- no Exchange Online command names the grantee as typed ---------------------------------------------------------

    private const string TrusteeAccount = "6b6b6b6b-eeee-4fff-8aaa-bbbbbbbbbbbb";
    private const string EntrySid = "S-1-5-21-1111111111-2222222222-3333333333-4321";
    private static readonly Guid TrusteeRecipient = Guid.Parse("7c7c7c7c-1111-4222-8333-444444444444");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineChange_NamesTheOneRecipientTheGranteeAnswersAs_ByItsGuid_InEveryCommand_NeverTheNameTyped(bool grant)
    {
        // Each command would resolve the typed string again by rules of its own; the checks asked Get-Recipient about it.
        _h.AddRecipient(Trustee, TrusteeRecipient, aliases: "jdoe");
        if (!grant)
            _h.SendAsEntries[$"EXO|{Identity(Checked)}|{TrusteeRecipient:D}"] = true;

        var result = grant
            ? await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), "jdoe", fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken)
            : await Service().RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), "jdoe", fullAccess: true, sendAs: true, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        var bound = TrusteeRecipient.ToString("D");
        Assert.Equal("jdoe", ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Recipient")), "Identity")?.ToString());
        Assert.Equal(bound, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo(grant ? "Add-MailboxPermission" : "Remove-MailboxPermission")), "User")?.ToString());
        Assert.Equal(bound, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo(grant ? "Add-RecipientPermission" : "Remove-RecipientPermission")), "Trustee")?.ToString());
        Assert.All(_h.CallsTo("Get-RecipientPermission"), read => Assert.Equal(bound, ExchangeWriteHarness.Bound(read, "Trustee")?.ToString()));
        Assert.DoesNotContain(_h.Calls.Cast<System.Collections.Hashtable>(), call => new[] { "User", "Trustee" }
            .Any(parameter => ExchangeWriteHarness.Bound(call, parameter)?.ToString() is "jdoe" or Trustee));
        Assert.Contains("jdoe", result.Message, StringComparison.Ordinal); // the message names the grantee as typed
    }

    [Theory]
    [InlineData(true, "none")]
    [InlineData(false, "none")]
    [InlineData(true, "not read")]
    [InlineData(false, "not read")]
    [InlineData(true, "several")]
    [InlineData(false, "several")]
    public async Task AnExchangeOnlineChange_ForAGranteeExchangeOnlineDoesNotAnswerAsOneRecipient_IsRefused_BeforeAnythingIsWritten(bool grant, string how)
    {
        // A GUID names one recipient or none, and the stand-in holds none under this one; a read that fails is not "none".
        // A name two recipients share is refused saying what names one of them - not, for a removal, the SID of an entry
        // whose holder cannot be found.
        var typed = how == "none" ? "5e5e5e5e-1111-4222-8333-444444444444" : how == "several" ? "shared-name" : "jdoe";
        if (how == "not read")
            _h.Failures["Get-Recipient"] = "The stand-in could not read the recipient.";
        if (how == "several")
        {
            _h.RecipientsShare(typed, ("shared.one@contoso.test", Guid.Parse("6e6e6e6e-1111-4222-8333-444444444444")),
                ("shared.two@contoso.test", Guid.Parse("7e7e7e7e-1111-4222-8333-444444444444")));
        }

        var result = grant
            ? await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken)
            : await Service().RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(how == "none"
            ? $"Refused: Exchange Online holds no recipient for '{typed}'. Nothing was written." + (grant ? "" : " " + ExchangeServiceBase.RemovalBySidHint)
            : how == "several"
            ? $"Refused: '{typed}' matches 2 recipients in Exchange Online, so none was taken. Nothing was written. {ExchangeServiceBase.SeveralRecipientsHint}"
            : $"Refused: Exchange Online could not be asked who '{typed}' is: The stand-in could not read the recipient. Nothing was written.", result.Message);
        Assert.Empty(_h.Writes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnExchangeOnlineRemovalTypedAsASid_NamesThatEntryExactly_WithNothingResolvedOrBound_EvenOnASyncedMailbox(bool fullAccess, bool sendAs)
    {
        // The entry of a holder Exchange Online no longer finds: its SID is exact, so no recipient is looked up for it
        // and - on a synced mailbox - no on-premises half is prepared or written.
        _h.SendAsEntries[$"EXO|{Identity(Checked)}|{EntrySid}"] = true;

        var result = await Service().RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked, TrusteeAccount, synced: true), EntrySid,
            fullAccess, sendAs, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        Assert.Null(result.SendAsSides);
        Assert.Empty(_h.CallsTo("Get-Recipient"));
        Assert.Empty(_h.CallsTo("Invoke-Command"));
        var writes = _h.CallsTo("Remove-MailboxPermission").Select(call => ExchangeWriteHarness.Bound(call, "User")?.ToString())
            .Concat(_h.CallsTo("Remove-RecipientPermission").Select(call => ExchangeWriteHarness.Bound(call, "Trustee")?.ToString())).ToList();
        Assert.Equal((fullAccess ? 1 : 0) + (sendAs ? 1 : 0), writes.Count);
        Assert.All(writes, named => Assert.Equal(EntrySid, named));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExchangeOnlineSendAsRemovalTypedAsASid_IsReadBackFromTheMailboxsEntries_LookingForThatSid(bool entryStays)
    {
        // The SID of a holder that is gone may not be taken as -Trustee: the read-back lists the mailbox's entries and
        // looks for the SID among them. Another holder's entry says nothing of this one.
        _h.SendAsEntries[$"EXO|{Identity(Checked)}|{EntrySid}"] = true;
        _h.SendAsEntries[$"EXO|{Identity(Checked)}|{Identity(TrusteeRecipient)}"] = true;
        if (entryStays)
            _h.LostWrites["Remove-RecipientPermission"] = true; // accepted, and the entry is still there
        var service = new MailboxPermissionService(_h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, _h.Config, null!, _h.Trace)
        {
            ReadBackPause = _ => { }, // no test sleeps
        };

        var result = await service.RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), EntrySid, fullAccess: false, sendAs: true,
            TestContext.Current.CancellationToken);

        Assert.Equal(!entryStays, result.Success);
        var reads = _h.CallsTo("Get-RecipientPermission");
        Assert.NotEmpty(reads);
        Assert.All(reads, read => Assert.Null(ExchangeWriteHarness.Bound(read, "Trustee")));
        if (entryStays)
            Assert.Contains("reading it back still shows the entry", result.Message, StringComparison.Ordinal);
    }

    // ---- the result names who the commands were sent for, for the record ------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeOnlineChangeThatWasSent_NamesTheRecipientItWasSentFor_WhateverExchangeAnswered(bool refusedByExchange)
    {
        _h.AddRecipient(Trustee, TrusteeRecipient, aliases: "jdoe");
        if (refusedByExchange)
            _h.Failures["Add-MailboxPermission"] = ExchangeWriteHarness.Refused("Access is denied by the stand-in.");

        var result = await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), "jdoe", fullAccess: true, sendAs: false, autoMapping: false, TestContext.Current.CancellationToken);

        Assert.Equal(!refusedByExchange, result.Success);
        Assert.Single(_h.CallsTo("Add-MailboxPermission")); // sent, so the record can say for whom
        Assert.Equal(TrusteeRecipient.ToString("D"), result.WrittenGrantee);
    }

    [Fact]
    public async Task AnExchangeOnlineChangeAskingForNeitherRight_SendsNothing_AndNamesNobody()
    {
        _h.AddRecipient(Trustee, TrusteeRecipient, aliases: "jdoe");

        var result = await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), "jdoe", fullAccess: false, sendAs: false, autoMapping: false, TestContext.Current.CancellationToken);

        Assert.Empty(_h.Writes);
        Assert.Null(result.WrittenGrantee);
    }

    [Fact]
    public async Task AnExchangeOnlineRemovalTypedAsASid_NamesThatSid_AndAChangeRefusedBeforeItWasSentNamesNobody()
    {
        var bySid = await Service().RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), EntrySid, fullAccess: true, sendAs: false, TestContext.Current.CancellationToken);
        var unknown = await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), "5e5e5e5e-1111-4222-8333-444444444444",
            fullAccess: true, sendAs: false, autoMapping: false, TestContext.Current.CancellationToken);

        Assert.True(bySid.Success, bySid.Message);
        Assert.Equal(EntrySid, bySid.WrittenGrantee);
        Assert.False(unknown.Success);
        Assert.Null(unknown.WrittenGrantee);
        Assert.Empty(_h.CallsTo("Add-MailboxPermission"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAValidatedMailbox_NothingIsWritten_AndNoConnectionIsBorrowed(bool grant)
    {
        var result = grant
            ? await Service().AddMailboxPermissionsAsync(Typed, null, Trustee, fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken)
            : await Service().RemoveMailboxPermissionsAsync(Typed, null, Trustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ValidatedMailbox.Refusal(Typed), result.Message);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
    }

    [Fact]
    public async Task AReadBackOfADifferentMailbox_RefusesBeforeAnyWrite()
    {
        // Exchange answers the GUID with some other mailbox - however that could happen, the write
        // must not follow it.
        _h.Mailboxes[Identity(Checked)] = _h.Mailboxes["vip@contoso.test"];

        var result = await Service().AddMailboxPermissionsAsync(
            Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("different mailbox", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Writes);
    }

    // ---- on-premises ---------------------------------------------------------------------------

    /// <summary>The on-prem service with its connection and credential replaced by the harness.</summary>
    private sealed class OnPremService : MailboxPermissionService
    {
        private readonly ExchangeWriteHarness _h;
        public int CredentialRequests;

        public OnPremService(ExchangeWriteHarness h)
            : base(h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, h.Config, null!, h.Trace) => _h = h;

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken)
        {
            CredentialRequests++;
            return Task.FromResult<(string username, string password, string domain)?>(("svc", "secret", "CONTOSO"));
        }

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
            => _h.DefineOnPremSession(ps);
    }

    [Fact]
    public async Task AnOnPremGrant_SendsTheValidatedMailbox_AndBindsSendAsToTheMailboxItNames()
    {
        var result = await new OnPremService(_h).AddMailboxPermissionsOnPremAsync(
            Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken,
            onPremGrantee: OnPremGrantee.Bound(TrusteeAccount));

        Assert.True(result.Success, result.Message);
        var remote = _h.CallsTo("Invoke-Command");
        Assert.Equal(2, remote.Count);
        Assert.All(remote, call => Assert.Equal(Identity(Checked), ExchangeWriteHarness.Argument(call, 0)));
        Assert.All(remote, call => Assert.Equal(TrusteeAccount, ExchangeWriteHarness.Argument(call, 1))); // the bound account, never the name typed
        Assert.Equal(Identity(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-MailboxPermission")), "Identity"));
        // Send As is bound to the object Get-Mailbox returned for the GUID - the validated mailbox.
        Assert.Equal(Identity(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Mailbox")), "Identity"));
        Assert.Equal("OBJ:shared@contoso.test", ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-ADPermission")), "Identity"));
    }

    [Fact]
    public async Task AnOnPremRevoke_SendsTheValidatedMailbox_AndBindsSendAsToTheMailboxItNames()
    {
        var result = await new OnPremService(_h).RemoveMailboxPermissionsOnPremAsync(
            Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken,
            onPremGrantee: OnPremGrantee.Bound(TrusteeAccount));

        Assert.True(result.Success, result.Message);
        var remote = _h.CallsTo("Invoke-Command");
        Assert.Equal(2, remote.Count);
        Assert.All(remote, call => Assert.Equal(Identity(Checked), ExchangeWriteHarness.Argument(call, 0)));
        Assert.All(remote, call => Assert.Equal(TrusteeAccount, ExchangeWriteHarness.Argument(call, 1))); // the bound account, never the name typed
        Assert.Equal(Identity(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Remove-MailboxPermission")), "Identity"));
        Assert.Equal("OBJ:shared@contoso.test", ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Remove-ADPermission")), "Identity"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAValidatedMailbox_TheOnPremPathAsksForNoCredential_AndRunsNothing(bool grant)
    {
        var service = new OnPremService(_h);

        var result = grant
            ? await service.AddMailboxPermissionsOnPremAsync(Typed, null, Trustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken)
            : await service.RemoveMailboxPermissionsOnPremAsync(Typed, null, Trustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ValidatedMailbox.Refusal(Typed), result.Message);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Empty(_h.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremChangeThatWasSent_NamesTheAccountItWasSentFor_AndOneRefusedBeforeItWasSentNamesNobody(bool grant)
    {
        var service = new OnPremService(_h);
        var mailbox = ExchangeWriteHarness.Validated(Checked);
        var ct = TestContext.Current.CancellationToken;

        var sent = grant
            ? await service.AddMailboxPermissionsOnPremAsync(Typed, mailbox, Trustee, fullAccess: true, sendAs: true, ct, onPremGrantee: OnPremGrantee.Bound(TrusteeAccount))
            : await service.RemoveMailboxPermissionsOnPremAsync(Typed, mailbox, Trustee, fullAccess: true, sendAs: true, ct, onPremGrantee: OnPremGrantee.Bound(TrusteeAccount));
        var unbound = grant
            ? await service.AddMailboxPermissionsOnPremAsync(Typed, mailbox, Trustee, fullAccess: true, sendAs: true, ct, onPremGrantee: OnPremGrantee.Unbound("no account or group of this forest is named 'x'"))
            : await service.RemoveMailboxPermissionsOnPremAsync(Typed, mailbox, Trustee, fullAccess: true, sendAs: true, ct, onPremGrantee: OnPremGrantee.Unbound("no account or group of this forest is named 'x'"));
        var bySid = await service.RemoveMailboxPermissionsOnPremAsync(Typed, mailbox, EntrySid, fullAccess: true, sendAs: false, ct);

        Assert.True(sent.Success, sent.Message);
        Assert.Equal(TrusteeAccount, sent.WrittenGrantee);
        Assert.False(unbound.Success);
        Assert.Null(unbound.WrittenGrantee);
        Assert.Equal(EntrySid, bySid.WrittenGrantee);
    }

    // ---- the CSV bulk loop ---------------------------------------------------------------------

    [Fact]
    public async Task TheBulkLoop_WritesEachRowsOwnValidatedMailbox_AndRefusesARowWithNone()
    {
        // Nothing protected, so the validator binds each row through Exchange: "sales" is the
        // checked mailbox here (the resolver says so), "ghost" is no mailbox at all.
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        // aud-a69: the trustee is someone - the directory holds their account. One neither Exchange nor the directory holds is
        // refused by the self-grant check as a check that could not be completed.
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);

        var csv = "Target,User,FullAccess,SendAs,AutoMapping\n"
            + $"{Typed},{Trustee},True,False,False\n"
            + $"ghost@contoso.test,{Trustee},True,False,False\n";
        // aud-a43: run as the harness's signed-in operator - the self-grant check refuses a row it cannot say who granted.
        var bulk = await Service().ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(csv)), isAdd: true, _h.NothingProtectedValidator(resolver), ExchangeWriteHarness.OperatorLogonName,
            _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, reauthorize: () => Task.FromResult<string?>(null));

        Assert.Equal(1, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        Assert.Equal(Identity(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-MailboxPermission")), "Identity"));

        var rows = _h.AuditRows();
        var written = Assert.Single(rows, r => r.GetProperty("action").GetString() == "BulkAdd_FullAccess");
        Assert.Equal(Typed, written.GetProperty("target").GetString());
        Assert.Equal(Identity(Checked), written.GetProperty(ValidatedMailbox.AuditKey).GetString());

        // The row keeps the grantee as typed and names the recipient the grant was sent for beside it.
        Assert.Equal(Trustee, written.GetProperty("affectedUser").GetString());
        Assert.Equal(ExchangeWriteHarness.UndescribedRecipient(Trustee), written.GetProperty(MailboxPermissionService.GranteeAuditKey).GetString());

        var refused = Assert.Single(rows, r => r.GetProperty("action").GetString() == "BulkAdd_ExcludedTarget");
        Assert.False(refused.TryGetProperty(MailboxPermissionService.GranteeAuditKey, out _));
        Assert.Equal("ghost@contoso.test", refused.GetProperty("target").GetString());
        Assert.Equal(PermissionValidator.NoMailboxMessage("ghost@contoso.test"), refused.GetProperty("error").GetString());
    }
}
