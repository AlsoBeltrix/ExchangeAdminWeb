using System.Management.Automation;
using System.Text;
using ExchangeAdminWeb.Models;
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
            Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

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
            Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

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
            ? await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), "jdoe", fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing())
            : await Service().RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), "jdoe", fullAccess: true, sendAs: true, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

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
            ? await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing())
            : await Service().RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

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
            fullAccess, sendAs, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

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
            TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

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

        var result = await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), "jdoe", fullAccess: true, sendAs: false, autoMapping: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.Equal(!refusedByExchange, result.Success);
        Assert.Single(_h.CallsTo("Add-MailboxPermission")); // sent, so the record can say for whom
        Assert.Equal(TrusteeRecipient.ToString("D"), result.WrittenGrantee);
    }

    [Fact]
    public async Task AnExchangeOnlineChangeAskingForNeitherRight_SendsNothing_AndNamesNobody()
    {
        _h.AddRecipient(Trustee, TrusteeRecipient, aliases: "jdoe");

        var result = await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), "jdoe", fullAccess: false, sendAs: false, autoMapping: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

        Assert.Empty(_h.Writes);
        Assert.Null(result.WrittenGrantee);
    }

    [Fact]
    public async Task AnExchangeOnlineRemovalTypedAsASid_NamesThatSid_AndAChangeRefusedBeforeItWasSentNamesNobody()
    {
        var bySid = await Service().RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), EntrySid, fullAccess: true, sendAs: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());
        var unknown = await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), "5e5e5e5e-1111-4222-8333-444444444444",
            fullAccess: true, sendAs: false, autoMapping: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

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
            ? await Service().AddMailboxPermissionsAsync(Typed, null, Trustee, fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing())
            : await Service().RemoveMailboxPermissionsAsync(Typed, null, Trustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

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
            Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true, autoMapping: false, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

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
            onPremGrantee: OnPremGrantee.Bound(TrusteeAccount), authority: WriteAuthorityStandIn.Allowing());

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
            onPremGrantee: OnPremGrantee.Bound(TrusteeAccount), authority: WriteAuthorityStandIn.Allowing());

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
            ? await service.AddMailboxPermissionsOnPremAsync(Typed, null, Trustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing())
            : await service.RemoveMailboxPermissionsOnPremAsync(Typed, null, Trustee, fullAccess: true, sendAs: true, TestContext.Current.CancellationToken, authority: WriteAuthorityStandIn.Allowing());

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
            ? await service.AddMailboxPermissionsOnPremAsync(Typed, mailbox, Trustee, fullAccess: true, sendAs: true, ct, onPremGrantee: OnPremGrantee.Bound(TrusteeAccount), authority: WriteAuthorityStandIn.Allowing())
            : await service.RemoveMailboxPermissionsOnPremAsync(Typed, mailbox, Trustee, fullAccess: true, sendAs: true, ct, onPremGrantee: OnPremGrantee.Bound(TrusteeAccount), authority: WriteAuthorityStandIn.Allowing());
        var unbound = grant
            ? await service.AddMailboxPermissionsOnPremAsync(Typed, mailbox, Trustee, fullAccess: true, sendAs: true, ct, onPremGrantee: OnPremGrantee.Unbound("no account or group of this forest is named 'x'"), authority: WriteAuthorityStandIn.Allowing())
            : await service.RemoveMailboxPermissionsOnPremAsync(Typed, mailbox, Trustee, fullAccess: true, sendAs: true, ct, onPremGrantee: OnPremGrantee.Unbound("no account or group of this forest is named 'x'"), authority: WriteAuthorityStandIn.Allowing());
        var bySid = await service.RemoveMailboxPermissionsOnPremAsync(Typed, mailbox, EntrySid, fullAccess: true, sendAs: false, ct, authority: WriteAuthorityStandIn.Allowing());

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
            _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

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

    // ---- the shared re-check, asked immediately before each write command --------------------------------------------

    private bool _permitted = true;
    private bool _storeUnreadable;
    private readonly ExchangeAdminWeb.Authorization.CircuitRevocation _revocation = new();

    /// <summary>
    /// What the change is allowed on, asked afresh at every ask: the stand-in policy while <see cref="_permitted"/>, not
    /// readable once <see cref="_storeUnreadable"/>, and refused once the circuit is marked revoked.
    /// </summary>
    private WriteAuthority Switchable(TargetProtection? target = null, Func<System.Security.Claims.ClaimsPrincipal>? operatorNow = null) =>
        SwitchablePermission(operatorNow).ForTarget(target ?? TargetProtection.NotProtected);

    private WritePermission SwitchablePermission(Func<System.Security.Claims.ClaimsPrincipal>? operatorNow = null) =>
        WriteAuthorityStandIn.Permission(
            _ => _storeUnreadable ? throw new InvalidOperationException("the stand-in policy store is unreadable") : _permitted,
            SelfGrantRefusalRecord.ReauthorizationDenied, operatorNow, _revocation);

    /// <summary>The operator stops being allowed, one of three ways: the permission withdrawn, its store unreadable, the circuit marked revoked.</summary>
    private void Withdraw(string how)
    {
        switch (how)
        {
            case "permission": _permitted = false; break;
            case "unreadable": _storeUnreadable = true; break;
            case "circuit": _revocation.TryRevoke(ExchangeAdminWeb.Authorization.CircuitRevocationReason.MembershipChanged); break;
            case "holds": break;
            default: throw new ArgumentOutOfRangeException(nameof(how), how, "not a way these tests withdraw it");
        }
    }

    private static string RefusalOf(string how) =>
        how == "unreadable" ? AuthorizationRecheck.UnreadableNothingWritten : SelfGrantRefusalRecord.ReauthorizationDenied;

    /// <summary>The on-premises service of these tests, running <paramref name="connected"/> once its session is open - its last step before the change's first command.</summary>
    private sealed class OnPremServiceAtConnect(ExchangeWriteHarness h, Action connected)
        : MailboxPermissionService(h.Pool, null!, NullLogger<MailboxPermissionService>.Instance, h.Config, null!, h.Trace)
    {
        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken) =>
            Task.FromResult<(string username, string password, string domain)?>(("svc", "secret", "CONTOSO"));

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
        {
            h.DefineOnPremSession(ps);
            connected();
        }
    }

    public static TheoryData<bool, bool, string> WithdrawnBeforeTheFirstCommand => new()
    {
        { false, true, "permission" }, { false, true, "unreadable" }, { false, true, "circuit" }, { false, true, "holds" },
        { false, false, "permission" }, { false, false, "unreadable" }, { false, false, "circuit" }, { false, false, "holds" },
        { true, true, "permission" }, { true, true, "unreadable" }, { true, true, "circuit" }, { true, true, "holds" },
        { true, false, "permission" }, { true, false, "unreadable" }, { true, false, "circuit" }, { true, false, "holds" },
    };

    // The permission goes after the protected-principal check and every earlier ask, while the change makes its last read
    // (Exchange Online) or opens its session (on-premises) - the last step before its first command. The service's own
    // ask, immediately before the command, refuses: nothing is sent, and the refusal is the change's, recorded by what
    // refused and as found at the re-check. One that still holds is written.
    [Theory]
    [MemberData(nameof(WithdrawnBeforeTheFirstCommand))]
    public async Task AChange_WithdrawnAfterItsLastRead_IsRefusedByTheAskAtTheCommand_AndNothingIsSent(bool onPrem, bool grant, string how)
    {
        var authority = Switchable();
        var write = grant ? "Add-MailboxPermission" : "Remove-MailboxPermission";
        PermissionResult result;
        if (onPrem)
        {
            var service = new OnPremServiceAtConnect(_h, () => Withdraw(how));
            result = grant
                ? await service.AddMailboxPermissionsOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: false,
                    TestContext.Current.CancellationToken, onPremGrantee: OnPremGrantee.Bound(TrusteeAccount), authority: authority)
                : await service.RemoveMailboxPermissionsOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: false,
                    TestContext.Current.CancellationToken, onPremGrantee: OnPremGrantee.Bound(TrusteeAccount), authority: authority);
        }
        else
        {
            _h.AtCall = command => { if (command == "Get-Mailbox") Withdraw(how); };
            result = grant
                ? await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: false,
                    autoMapping: false, TestContext.Current.CancellationToken, authority: authority)
                : await Service().RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: false,
                    TestContext.Current.CancellationToken, authority: authority);
        }

        if (how == "holds")
        {
            Assert.Null(result.RecheckRefusal);
            Assert.Single(_h.CallsTo(write));
            return;
        }

        Assert.False(result.Success);
        Assert.Equal(RefusalOf(how), result.Message);
        var refusal = Assert.IsType<WriteRefusal>(result.RecheckRefusal);
        Assert.Equal(WriteRefusal.AuthorizationStep, refusal.RefusedAt);
        Assert.True(refusal.AtRecheck);
        Assert.Equal(how == "unreadable", refusal.CouldNotBeMade);
        Assert.Null(result.WrittenGrantee);
        Assert.Empty(_h.CallsTo(write));
        Assert.Empty(_h.Writes);
        var extra = ExchangeServiceBase.WithRefusal(null, result)!;
        Assert.Equal(true, extra[WriteRefusal.AtRecheckKey]);
        Assert.Equal(false, extra["mutationAttempted"]);
    }

    // Full Access and Send As are two writes of one change: the permission withdrawn once Full Access is sent - or its
    // store unreadable then - refuses the Send As write, which is not sent. Full Access stands and is said as applied, the
    // change is a partial one and not a refusal with nothing written, and its words never say "Nothing was written".
    [Theory]
    [InlineData(false, true, "permission")]
    [InlineData(false, false, "permission")]
    [InlineData(false, true, "unreadable")]
    [InlineData(true, true, "permission")]
    [InlineData(true, false, "permission")]
    [InlineData(true, true, "unreadable")]
    public async Task SendAs_WithdrawnOnceFullAccessIsSent_IsNotSent_AndFullAccessStands(bool onPrem, bool grant, string how)
    {
        var authority = Switchable();
        var fullAccess = grant ? "Add-MailboxPermission" : "Remove-MailboxPermission";
        _h.AtCall = command => { if (command == fullAccess) Withdraw(how); };
        PermissionResult result;
        if (onPrem)
        {
            var service = new OnPremServiceAtConnect(_h, () => { });
            result = grant
                ? await service.AddMailboxPermissionsOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true,
                    TestContext.Current.CancellationToken, onPremGrantee: OnPremGrantee.Bound(TrusteeAccount), authority: authority)
                : await service.RemoveMailboxPermissionsOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true,
                    TestContext.Current.CancellationToken, onPremGrantee: OnPremGrantee.Bound(TrusteeAccount), authority: authority);
        }
        else
        {
            result = grant
                ? await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true,
                    autoMapping: false, TestContext.Current.CancellationToken, authority: authority)
                : await Service().RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true,
                    TestContext.Current.CancellationToken, authority: authority);
        }

        Assert.False(result.Success);
        Assert.Null(result.RecheckRefusal);
        Assert.Null(result.RefusedBeforeWrite);
        Assert.Equal(["FullAccess"], result.AppliedRights);
        Assert.Single(_h.CallsTo(fullAccess));
        Assert.Empty(_h.CallsTo(onPrem ? (grant ? "Add-ADPermission" : "Remove-ADPermission") : (grant ? "Add-RecipientPermission" : "Remove-RecipientPermission")));
        Assert.Contains(how == "unreadable"
            ? "SendAs: not sent: authorization could not be re-checked before its write"
            : "SendAs: not sent: authorization was refused before its write (Authorization denied)", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was written", result.Message, StringComparison.Ordinal);
    }

    // Full Access answered by Exchange as already so, then the Send As refused: the part-way result never says Full Access
    // was granted or removed - it says it was already in place, or already absent, and that nothing was granted or removed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFullAccessExchangeAnsweredAsUnchanged_ThenSendAsWithheld_IsNeverSaidAsGrantedOrRemoved(bool grant)
    {
        var authority = Switchable();
        var fullAccess = grant ? "Add-MailboxPermission" : "Remove-MailboxPermission";
        _h.Warnings[fullAccess] = grant
            ? "The appropriate access control entry is already present on the object \"CN=shared\" for account \"jdoe\"."
            : "Can't remove the access control entry on the object \"CN=shared\" for account \"jdoe\" because the ACE isn't present.";
        _h.AtCall = command => { if (command == fullAccess) Withdraw("permission"); };

        var result = grant
            ? await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true,
                autoMapping: false, TestContext.Current.CancellationToken, authority: authority)
            : await Service().RemoveMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true,
                TestContext.Current.CancellationToken, authority: authority);

        Assert.False(result.Success);
        Assert.Equal(["FullAccess"], result.UnchangedRights);
        Assert.Empty(result.ChangedRights);
        Assert.DoesNotContain(grant ? "granted FullAccess" : "removed FullAccess", result.Message, StringComparison.Ordinal);
        Assert.StartsWith($"Partial: nothing was {(grant ? "granted" : "removed")} on {Typed}. FullAccess was {(grant ? "already in place" : "already absent")} "
            + "(Exchange reported nothing to change). Failed: ", result.Message, StringComparison.Ordinal);
    }

    // A protected mailbox is written only while the operator may service it, decided at the command from the servicer entry
    // as it stands then: the entry removed while the change makes its last read refuses as the protected mailbox's refusal.
    [Fact]
    public async Task TheServicerEntryRemovedAsTheChangeReads_IsRefusedAsTheProtectedMailbox_AndNothingIsSent()
    {
        const string servicerGroup = "S-1-5-21-1000-2000-3000-2222";
        var sections = new ExchangeAdminWeb.Services.Storage.SectionAccessRepository(TestConfigStore.Create(_h.Dir));
        void SetServicers(params string[] groups) => sections.SaveAll(new Dictionary<string, string[]>
        {
            ["MailboxPermissions"] = ["S-1-5-21-1000-2000-3000-1111"],
            [ProtectedPrincipalServicerService.SectionKeyFor("MailboxPermissions")] = groups,
        });
        SetServicers(servicerGroup);
        var servicers = new ProtectedPrincipalServicerService(
            new SectionAccessService(_h.Config, NullLogger<SectionAccessService>.Instance, Substitute.For<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>(),
                new ExchangeAdminWeb.Modules.ModuleCatalog(), sections),
            NullLogger<ProtectedPrincipalServicerService>.Instance);
        var signedIn = WriteAuthorityStandIn.Operator().Identities.Single();
        var servicer = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            signedIn.Claims.Append(new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, servicerGroup)), signedIn.AuthenticationType));
        const string protectedRefusal = "Access denied: sales is protected and cannot be modified through this interface.";
        var authority = Switchable(TargetProtection.Protected(servicers, "MailboxPermissions", ["User: protected for the test"], null,
            new WriteRefusal(protectedRefusal, WriteRefusal.ProtectedPrincipalStep)), () => servicer);
        _h.AtCall = command => { if (command == "Get-Mailbox") SetServicers(); };

        var result = await Service().AddMailboxPermissionsAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, fullAccess: true, sendAs: true,
            autoMapping: false, TestContext.Current.CancellationToken, authority: authority);

        Assert.False(result.Success);
        Assert.Equal(protectedRefusal, result.Message);
        Assert.Equal(WriteRefusal.ProtectedPrincipalStep, result.RecheckRefusal!.RefusedAt);
        Assert.Null(authority.ServicedNote);
        Assert.Empty(_h.Writes);
    }

    // A CSV run: the permission withdrawn once the first row's write is sent. That row stands and is reported written; the
    // second row's ask refuses, nothing is sent for it, and its row records the refusal - and nothing is asked again.
    [Fact]
    public async Task TheBulkLoop_APermissionWithdrawnBetweenTwoRows_LeavesTheFirstWritten_AndSendsNothingForTheSecond()
    {
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);
        _h.AtCall = command => { if (command == "Add-MailboxPermission") Withdraw("permission"); };

        var csv = "Target,User,FullAccess,SendAs,AutoMapping\n" + $"{Typed},{Trustee},True,False,False\n" + $"{Typed},{Trustee},True,False,True\n";
        var bulk = await Service().ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(csv)), isAdd: true, _h.NothingProtectedValidator(resolver), ExchangeWriteHarness.OperatorLogonName,
            _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: SwitchablePermission());

        Assert.Equal((1, 1), (bulk.SuccessCount, bulk.FailedCount));
        Assert.Equal(new[] { "SUCCESS", "FAILED" }, bulk.Entries.Select(entry => entry.Status));
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, bulk.Entries.Last().Message);
        Assert.Single(_h.CallsTo("Add-MailboxPermission"));
        var rows = _h.AuditRows().Where(r => r.GetProperty("action").GetString() == "BulkAdd_FullAccess").ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal("Success", rows[0].GetProperty("result").GetString());
        Assert.Equal("Failed", rows[1].GetProperty("result").GetString());
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, rows[1].GetProperty("error").GetString());
        RecheckBeforeWriteHarness.AssertRefusalRow(rows[1], WriteRefusal.AuthorizationStep, foundAtRecheck: true);
    }

    // A CSV row of two writes: the permission withdrawn once its Full Access is sent refuses its Send As, and - a refusal of
    // the operator - every later row at its entry, before anything is looked up for it.
    [Fact]
    public async Task TheBulkLoop_APermissionWithdrawnInsideARow_StopsTheRestOfTheRow_AndEveryLaterRow()
    {
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);
        _h.AtCall = command => { if (command == "Add-MailboxPermission") Withdraw("permission"); };

        var csv = "Target,User,FullAccess,SendAs,AutoMapping\n" + $"{Typed},{Trustee},True,True,False\n" + $"ghost@contoso.test,{Trustee},True,False,False\n";
        var bulk = await Service().ProcessMailboxPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(csv)), isAdd: true, _h.NothingProtectedValidator(resolver), ExchangeWriteHarness.OperatorLogonName,
            _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: SwitchablePermission());

        Assert.Equal(new[] { "FAILED", "FAILED" }, bulk.Entries.Select(entry => entry.Status));
        Assert.Contains("SendAs: not sent: authorization was refused before its write (Authorization denied)", bulk.Entries[0].Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Add-MailboxPermission"));
        Assert.Empty(_h.CallsTo("Add-RecipientPermission"));
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, bulk.Entries[1].Message);
        Assert.DoesNotContain(resolver.ReceivedCalls(), call => call.GetArguments().Any(argument => argument?.ToString() == "ghost@contoso.test"));
    }
}
