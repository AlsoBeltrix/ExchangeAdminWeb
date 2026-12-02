using System.Management.Automation;
using System.Text;
using ExchangeAdminWeb.Models;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// aud-a2d, Calendar Permissions: the folder identity every calendar write takes is built from the
/// mailbox the protected-principal check validated, never from the string the operator typed.
/// </summary>
/// <remarks>
/// The typed alias names a DIFFERENT mailbox in Exchange, with its own calendar folder name, so a
/// folder identity built from the typed string - which is what these writes did before - would
/// point at another mailbox's calendar and say so in the recorded identity.
/// </remarks>
public sealed class CalendarPermissionWriteIdentityTests : IDisposable
{
    private const string Typed = "sales";
    private const string Trustee = "jdoe@contoso.test";
    private static readonly Guid Checked = Guid.Parse("0d0d0d0d-1111-4222-8333-444444444444");
    private static readonly Guid Vip = Guid.Parse("0e0e0e0e-5555-4666-8777-888888888888");

    private readonly ExchangeWriteHarness _h = new();

    public CalendarPermissionWriteIdentityTests()
    {
        _h.AddMailbox("shared@contoso.test", Checked, calendarFolder: "Calendar");
        _h.AddMailbox("vip@contoso.test", Vip, calendarFolder: "Kalender", aliases: Typed);
    }

    public void Dispose() => _h.Dispose();

    private static string Folder(Guid guid) => guid.ToString("D") + @":\Calendar";

    private CalendarPermissionService Service() =>
        new(_h.Pool, null!, NullLogger<CalendarPermissionService>.Instance, _h.Config, null!, _h.Trace);

    /// <summary>The operator still holds everything and the mailbox is not protected: the authority of a test not about the re-check.</summary>
    private static WriteAuthority Allowed => WriteAuthorityStandIn.Allowing();

    /// <summary>
    /// The trustee holds an entry on each calendar, as Exchange requires of a permission that is set by itself or removed -
    /// under what each side's commands name them by: the account bound for them on-premises, the recipient their name
    /// answers as in Exchange Online, and any other identity a test gives (a described recipient's GUID).
    /// </summary>
    private void TheTrusteeHoldsAnEntry(params string[] alsoNamedBy) => _h.HoldsACalendarEntry(Trustee, [TrusteeAccount, .. alsoNamedBy]);

    [Fact]
    public async Task ASet_WritesTheValidatedMailboxsCalendar_NotTheStringTyped()
    {
        TheTrusteeHoldsAnEntry();

        var result = await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.True(result.Success, result.Message);
        Assert.Equal(Checked.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Mailbox")), "Identity"));
        Assert.Equal(Checked.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-MailboxFolderStatistics")), "Identity"));
        Assert.Equal(Folder(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-MailboxFolderPermission")), "Identity"));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACloudSet_ForARecipientWhoseSidIsAListedWindowsPrincipal_IsRefusedBeforeTheWrite_AndAnOrdinaryRecipientIsSet(bool builtIn)
    {
        var users = Guid.Parse("3f3f3f3f-1111-4222-8333-444444444444");
        _h.AddRecipient("users@contoso.test", users, aliases: "Users");
        ((System.Collections.Hashtable)_h.Mailboxes["Users"]!)["Sid"] = builtIn ? "S-1-5-32-545" : "S-1-5-21-1111111111-2222222222-3333333333-4545";
        _h.HoldsACalendarEntry("Users", users.ToString("D"));

        var result = await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), "Users", CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.Equal(!builtIn, result.Success);
        if (builtIn)
        {
            Assert.Equal(@"Refused: 'Users' resolved to the Windows principal BUILTIN\Users (S-1-5-32-545), not to an account, and a name that does not "
                + @"spell such a principal never selects one: to name it deliberately, type its SID (S-1-5-32-545) or its full name (BUILTIN\Users). Nothing was written.", result.Message);
            Assert.Equal(ExchangeServiceBase.IdentityBindingRefusalStep, result.RefusedBeforeWrite);
            Assert.Empty(_h.CallsTo("Set-MailboxFolderPermission"));
        }
        else
        {
            Assert.Equal(users.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-MailboxFolderPermission")), "User")?.ToString());
        }
    }

    [Fact]
    public void ABindingRefusal_KeepsTheResultsDetail_TheErrorsBesideTheFirst()
    {
        var refused = ExchangeServiceBase.RefusedAtBindingIf(true, PermissionResult.Fail("The mailbox could not be read.", "A second error. A third error."));

        Assert.Equal(ExchangeServiceBase.IdentityBindingRefusalStep, refused.RefusedBeforeWrite);
        Assert.Equal("The mailbox could not be read.", refused.Message);
        Assert.Equal("A second error. A third error.", refused.Detail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACloudChange_TypedAsAListedWindowsPrincipal_IsRefusedBeforeAnythingIsAsked_EvenWhereARecipientAnswersTheText(bool set)
    {
        const string typed = @"NT AUTHORITY\NETWORK";
        var lookalike = Guid.Parse("3f3f3f3f-1111-4222-8333-555555555555");
        _h.AddRecipient("lookalike@contoso.test", lookalike, aliases: typed);
        _h.HoldsACalendarEntry(typed, lookalike.ToString("D"));

        var result = set
            ? await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed)
            : await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.False(result.Success);
        Assert.Equal(@"Refused: 'NT AUTHORITY\NETWORK' names the Windows principal NT AUTHORITY\NETWORK (S-1-5-2), and Exchange Online holds no "
            + "recipient for one: one can be named only on a mailbox that lives on-premises. Nothing was written.", result.Message);
        Assert.Equal(ExchangeServiceBase.IdentityBindingRefusalStep, result.RefusedBeforeWrite);
        Assert.Null(result.WrittenGrantee);
        Assert.Empty(_h.CallsTo("Get-Recipient"));
        Assert.Empty(_h.CallsTo(set ? "Set-MailboxFolderPermission" : "Remove-MailboxFolderPermission"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACloudChange_WhosePermissionIsWithdrawnBeforeItsCommand_SendsNothing_AndIsRefusedAtAuthorization(bool set)
    {
        TheTrusteeHoldsAnEntry();
        static WriteAuthority Withdrawn() => WriteAuthorityStandIn.Refusing(SelfGrantRefusalRecord.ReauthorizationDenied);

        var result = set
            ? await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, Withdrawn())
            : await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, Withdrawn());

        Assert.False(result.Success);
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, result.Message);
        Assert.Equal(SelfGrantRefusalRecord.AuthorizationRefusalStep, result.RefusedBeforeWrite);
        Assert.Null(result.WrittenGrantee);
        Assert.Empty(_h.CallsTo(set ? "Set-MailboxFolderPermission" : "Remove-MailboxFolderPermission"));
        Assert.Single(_h.CallsTo("Get-MailboxFolderStatistics")); // asked once the reads were done
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremisesChange_WhosePermissionIsWithdrawnBeforeItsCommand_SendsNothing_AndIsRefusedAtAuthorization(bool set)
    {
        TheTrusteeHoldsAnEntry();
        static WriteAuthority Withdrawn() => WriteAuthorityStandIn.Refusing(SelfGrantRefusalRecord.ReauthorizationDenied);
        var service = new OnPremService(_h);

        var result = set
            ? await service.SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, Withdrawn())
            : await service.RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, BoundTrustee, Withdrawn());

        Assert.False(result.Success);
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, result.Message);
        Assert.Equal(SelfGrantRefusalRecord.AuthorizationRefusalStep, result.RefusedBeforeWrite);
        Assert.Null(result.WrittenGrantee);
        Assert.Empty(_h.CallsTo(set ? "Set-MailboxFolderPermission" : "Remove-MailboxFolderPermission"));
        Assert.Single(_h.CallsTo("Invoke-Command")); // the folder read alone was sent on the session
        Assert.Single(_h.CallsTo("Get-MailboxFolderStatistics")); // asked once the read was done
    }

    [Fact]
    public async Task ASetThatFallsBackToAdd_AddsOnTheValidatedMailboxsCalendar()
    {
        // No existing entry for the trustee: Set fails and the write falls back to Add, which
        // must take the same folder identity.
        _h.Failures["Set-MailboxFolderPermission"] = "There is no existing permission entry found for user: jdoe.";

        var result = await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.True(result.Success, result.Message);
        Assert.Equal(Folder(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-MailboxFolderPermission")), "Identity"));
    }

    [Fact]
    public async Task ARemove_WritesTheValidatedMailboxsCalendar_NotTheStringTyped()
    {
        TheTrusteeHoldsAnEntry();

        var result = await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.True(result.Success, result.Message);
        Assert.Equal(Checked.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Mailbox")), "Identity"));
        Assert.Equal(Folder(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission")), "Identity"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAValidatedMailbox_NothingIsWritten_AndNoConnectionIsBorrowed(bool set)
    {
        var result = set
            ? await Service().SetCalendarPermissionAsync(Typed, null, Trustee, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed)
            : await Service().RemoveCalendarPermissionAsync(Typed, null, Trustee, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.False(result.Success);
        Assert.Equal(ValidatedMailbox.Refusal(Typed), result.Message);
        Assert.Empty(_h.Calls);
        Assert.Equal(0, _h.Connects);
    }

    [Fact]
    public async Task AReadBackOfADifferentMailbox_RefusesBeforeAnyWrite()
    {
        _h.Mailboxes[Checked.ToString("D")] = _h.Mailboxes["vip@contoso.test"];

        var result = await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.False(result.Success);
        Assert.Contains("different mailbox", result.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Writes);
    }

    // ---- on-premises ---------------------------------------------------------------------------

    private sealed class OnPremService : CalendarPermissionService
    {
        private readonly ExchangeWriteHarness _h;
        public int CredentialRequests;

        public OnPremService(ExchangeWriteHarness h)
            : base(h.Pool, null!, NullLogger<CalendarPermissionService>.Instance, h.Config, null!, h.Trace) => _h = h;

        protected override Task<(string username, string password, string domain)?> GetModuleCredentialsAsync(string purpose, CancellationToken cancellationToken)
        {
            CredentialRequests++;
            return Task.FromResult<(string username, string password, string domain)?>(("svc", "secret", "CONTOSO"));
        }

        protected override void ConnectOnPrem(PowerShell ps, string username, string password, string domain, int maxRetries = 3, CancellationToken cancellationToken = default)
            => _h.DefineOnPremSession(ps);
    }

    [Fact]
    public async Task AnOnPremSet_SendsTheValidatedMailbox_AndWritesItsCalendar()
    {
        TheTrusteeHoldsAnEntry();

        var result = await new OnPremService(_h).SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, Allowed);

        Assert.True(result.Success, result.Message);
        // Sweep item 23: the folder read from the validated mailbox, then the Set on that folder, then the entry read back
        // there - three commands, each one.
        var sent = _h.CallsTo("Invoke-Command");
        Assert.Equal(3, sent.Count);
        Assert.Equal(Folder(Checked), ExchangeWriteHarness.Argument(sent[2], 0));
        Assert.Equal(Checked.ToString("D"), ExchangeWriteHarness.Argument(sent[0], 0));
        Assert.Equal(Checked.ToString("D"), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-MailboxFolderStatistics")), "Identity"));
        Assert.Equal(Folder(Checked), ExchangeWriteHarness.Argument(sent[1], 0));
        Assert.Equal(Folder(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-MailboxFolderPermission")), "Identity"));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    private Task<PermissionResult> SetReviewer(bool onPrem) => onPrem
        ? new OnPremService(_h).SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, Allowed)
        : Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed);

    // A Set that returns normally and leaves the entry as it was is not called done: the entry is read back, on either side,
    // and what the read-back showed is said beside the command's acceptance.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACalendarSetThatReturnsNormally_AndLeavesTheEntryAsItWas_IsNotConfirmed_AndSaysWhatTheReadBackShowed(bool onPrem)
    {
        TheTrusteeHoldsAnEntry();
        _h.LostWrites["Set-MailboxFolderPermission"] = true;

        var result = await SetReviewer(onPrem);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed);
        Assert.StartsWith($"Exchange accepted the change of {Trustee} to Reviewer on ", result.Message);
        Assert.EndsWith(", but the entry read back holds None. The change is not confirmed. Check the permissions before trying again.", result.Message);
    }

    // Re-applying the level an entry already holds is a no change, on either side: Exchange's warning that nothing changed,
    // and the entry read back at that level.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACalendarSetToTheLevelTheEntryAlreadyHolds_IsANoChange_OnEitherSide(bool onPrem)
    {
        TheTrusteeHoldsAnEntry();
        _h.Warnings["Set-MailboxFolderPermission"] = $"The command completed successfully but no settings of '{Folder(Checked)}' have been modified.";

        var result = await SetReviewer(onPrem);

        Assert.True(result.Success, result.Message);
        Assert.True(CalendarPermissionService.ChangedNothing(result));
        Assert.StartsWith($"No change: {Trustee} already had Reviewer on ", result.Message);
        Assert.EndsWith(" (Exchange reported nothing to set).", result.Message);
    }

    // A Set answered that the user holds no entry, and the Add after it answered that one exists - both in the recorded
    // shape, which names no refusal: the entry is read back. At the level asked it is a no change; at another, the change
    // is not confirmed. Nothing is said to have been granted.
    [Theory]
    [InlineData(false, "Reviewer")]
    [InlineData(true, "Reviewer")]
    [InlineData(false, "Editor")]
    [InlineData(true, "Editor")]
    public async Task ACalendarSetAnsweredNoEntry_WhoseAddIsAnsweredThatAnEntryExists_IsReadBack_AndIsANoChangeAtTheLevelAsked(bool onPrem, string held)
    {
        TheTrusteeHoldsAnEntry();
        foreach (var identity in new[] { Trustee, TrusteeAccount, $"{ExchangeWriteHarness.UndescribedRecipient(Trustee)}" })
            _h.FolderPermissionRights[identity] = held;
        _h.Failures["Set-MailboxFolderPermission"] = ExchangeWriteHarness.RecordedRefusal($"There is no existing permission entry found for user: {Trustee}.");

        var result = await SetReviewer(onPrem);

        Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
        if (held == "Reviewer")
        {
            Assert.True(result.Success, result.Message);
            Assert.True(CalendarPermissionService.ChangedNothing(result));
            Assert.StartsWith($"No change: {Trustee} already had Reviewer on ", result.Message);
            Assert.EndsWith(" (Exchange answered the Add that an entry exists, and it reads back at Reviewer).", result.Message);
        }
        else
        {
            Assert.False(result.Success);
            Assert.True(result.Unconfirmed, result.Message);
            Assert.EndsWith(", then answered the Add that one exists, and the entry read back holds Editor. The change is not confirmed. Check the permissions before trying again.", result.Message);
        }
    }

    // The entry a Set left is read by each right's own text, however the row comes back: deserialized, as an on-premises
    // read through remoting hands it back, or live, with its rights as strings, wrapped strings or one text.
    [Theory]
    [InlineData(false, "deserialized")]
    [InlineData(true, "deserialized")]
    [InlineData(false, "strings")]
    [InlineData(true, "strings")]
    [InlineData(false, "wrapped")]
    [InlineData(true, "wrapped")]
    [InlineData(false, "text")]
    [InlineData(true, "text")]
    public async Task ACalendarSetReadBackAtTheLevelAsked_IsConfirmed_WhateverShapeTheRowComesBackIn(bool onPrem, string shape)
    {
        TheTrusteeHoldsAnEntry();
        _h.FolderPermissionReadBackRow.Add(CalendarAccessRightsReadingTests.Row(shape, "Reviewer"));

        var result = await SetReviewer(onPrem);

        Assert.True(result.Success, result.Message);
        Assert.False(result.Unconfirmed);
    }

    // A row whose rights are an empty collection shows none: the Set is not confirmed, on either side.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACalendarSetReadBackWithNoRights_IsNotConfirmed(bool onPrem)
    {
        TheTrusteeHoldsAnEntry();
        _h.FolderPermissionReadBackRow.Add(CalendarAccessRightsReadingTests.Row("deserialized"));

        var result = await SetReviewer(onPrem);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed);
        Assert.EndsWith(", but the read-back showed no access rights on their entry. The change is not confirmed. Check the permissions before trying again.", result.Message);
    }

    // ---- no write names the grantee as typed -----------------------------------------------------------------------

    private const string TrusteeAccount = "6b6b6b6b-eeee-4fff-8aaa-bbbbbbbbbbbb";
    private const string EntrySid = "S-1-5-21-1111111111-2222222222-3333333333-4321";
    private static readonly OnPremGrantee BoundTrustee = OnPremGrantee.Bound(TrusteeAccount);

    /// <summary>A folder permission write a stand-in recorded: a Set, an Add or a Remove - not the read-back after a Set.</summary>
    private static bool Writes(System.Collections.Hashtable call) =>
        ((string)call["__Command"]!) is var command && command.EndsWith("-MailboxFolderPermission", StringComparison.Ordinal) && !command.StartsWith("Get-", StringComparison.Ordinal);

    private const string OnPremOnlyForAnAccount =
        $"Refused: '{Typed}' lives on-premises, where a calendar permission can be written only for a grantee's on-premises account, and ";

    [Theory]
    [InlineData("set")]
    [InlineData("add")]
    [InlineData("remove")]
    public async Task AnOnPremisesCalendarWrite_NamesTheAccountBoundForTheGrantee_NeverTheNameTyped(string write)
    {
        // A Set alone and a removal are for a user who holds an entry; a Set for one who holds none is answered so, and an Add follows.
        if (write != "add")
            TheTrusteeHoldsAnEntry();
        var service = new OnPremService(_h);

        var result = write == "remove"
            ? await service.RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, BoundTrustee, Allowed)
            : await service.SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, Allowed);

        Assert.True(result.Success, result.Message);
        var writes = _h.Calls.Cast<System.Collections.Hashtable>().Where(Writes).ToList();
        Assert.Equal(write == "add" ? 2 : 1, writes.Count);
        Assert.All(writes, call => Assert.Equal(TrusteeAccount, ExchangeWriteHarness.Bound(call, "User")?.ToString()));
        Assert.Contains(Trustee, result.Message, StringComparison.Ordinal); // the message still names the grantee as typed
        Assert.Equal(TrusteeAccount, result.WrittenGrantee); // and the result says who it was sent for, for the record
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACalendarWriteThatWasSent_AndThatExchangeDidNotApply_StillNamesWhoItWasSentFor(bool onPrem)
    {
        var recipient = Guid.Parse("7c7c7c7c-1111-4222-8333-444444444444");
        _h.AddRecipient(Trustee, recipient);
        _h.Failures["Remove-MailboxFolderPermission"] = onPrem
            ? ExchangeWriteHarness.RefusedOnPrem("Access is denied by the stand-in.")
            : ExchangeWriteHarness.Refused("Access is denied by the stand-in.");

        var result = onPrem
            ? await new OnPremService(_h).RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, BoundTrustee, Allowed)
            : await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.False(result.Success);
        Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission"));
        Assert.Equal(onPrem ? TrusteeAccount : recipient.ToString("D"), result.WrittenGrantee);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremisesCalendarWrite_WhoseGranteeBindsToNoOneAccount_IsRefused_BeforeACredentialIsAskedFor(bool set)
    {
        var service = new OnPremService(_h);
        var hint = set ? "" : " " + ExchangeServiceBase.RemovalBySidHint;
        Task<PermissionResult> Write(OnPremGrantee? grantee) => set
            ? service.SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, grantee, Allowed)
            : service.RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, grantee, Allowed);

        var nothingHanded = await Write(null);
        var noAccount = await Write(OnPremGrantee.Unbound($"no account or group of this forest is named '{Trustee}'"));
        var several = await Write(OnPremGrantee.Unbound($"'{Trustee}' names more than one object in the on-premises directory"));
        var notRead = await Write(OnPremGrantee.Unbound($"the on-premises account of '{Trustee}' could not be read"));

        Assert.Equal(OnPremOnlyForAnAccount + "none was bound for this change. Nothing was written." + hint, nothingHanded.Message);
        Assert.Equal(OnPremOnlyForAnAccount + $"no account or group of this forest is named '{Trustee}'. Nothing was written." + hint, noAccount.Message);
        Assert.Equal(OnPremOnlyForAnAccount + $"'{Trustee}' names more than one object in the on-premises directory. Nothing was written." + hint, several.Message);
        Assert.Equal(OnPremOnlyForAnAccount + $"the on-premises account of '{Trustee}' could not be read. Nothing was written." + hint, notRead.Message);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Empty(_h.Calls);
        Assert.All(new[] { nothingHanded, noAccount, several, notRead }, refused => Assert.Null(refused.WrittenGrantee)); // nothing was sent for anybody
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACalendarRemovalTypedAsASid_NamesThatEntryExactly_WithNothingBoundOrResolved(bool onPrem)
    {
        _h.FolderPermissionUsers.Add(EntrySid); // the calendar holds the entry the SID names

        var result = onPrem
            ? await new OnPremService(_h).RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), EntrySid, TestContext.Current.CancellationToken, authority: Allowed)
            : await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), EntrySid, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.True(result.Success, result.Message);
        Assert.Equal(EntrySid, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission")), "User")?.ToString());
        Assert.Empty(_h.CallsTo("Get-Recipient"));
        Assert.Equal(EntrySid, result.WrittenGrantee);
    }

    [Theory]
    [InlineData(true, "NT User:" + EntrySid)]
    [InlineData(true, "nt:" + EntrySid)]
    [InlineData(true, "NT User: " + EntrySid)]
    [InlineData(false, "NT User:" + EntrySid)]
    [InlineData(false, "NT:" + EntrySid)]
    public async Task ACalendarRemovalTypedAsTheFolderShowsAnOrphanedEntry_SendsItAsTyped_AndRecordsTheSid(bool onPrem, string shown)
    {
        // The form a folder may show an entry whose holder is gone: sent exactly as typed, the folder's own name for it,
        // with nothing bound or resolved; the record keeps the SID.
        _h.FolderPermissionUsers.Add(shown);

        var result = onPrem
            ? await new OnPremService(_h).RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), " " + shown + " ", TestContext.Current.CancellationToken, authority: Allowed)
            : await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), " " + shown + " ", TestContext.Current.CancellationToken, authority: Allowed);

        Assert.True(result.Success, result.Message);
        Assert.Equal(shown, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission")), "User")?.ToString());
        Assert.Empty(_h.CallsTo("Get-Recipient"));
        Assert.Equal(EntrySid, result.WrittenGrantee);
    }

    // An entry typed by its SID, as the folder showed it, that Exchange Online answers it holds no entry for may have been
    // removed by the module's own earlier send of this removal, whose answer was lost: the removal is not confirmed, not
    // failed - whatever shape the answer comes in. A user typed by name answered so stays the plain failure.
    [Theory]
    [InlineData("NT User:" + EntrySid, true)]
    [InlineData(EntrySid, true)]
    [InlineData("NT User:" + EntrySid, false)]
    public async Task ACloudRemovalByAnEntrysSid_AnsweredNoEntry_IsNotConfirmed_NotFailed(string shown, bool recordedShape)
    {
        if (!recordedShape)
            _h.FolderPermissionRefusals[$"Remove-MailboxFolderPermission|{shown}"] = ExchangeWriteHarness.Refused(
                $"There is no existing permission entry found for user: {shown}.", System.Management.Automation.ErrorCategory.ObjectNotFound);

        var result = await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), shown, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed, result.Message);
        Assert.StartsWith($"Whether the calendar permission of {shown} on the calendar of shared@contoso.test was removed could not be confirmed: ", result.Message);
        Assert.Contains($"Exchange reports no permission entry for {shown} on this calendar now.", result.Message, StringComparison.Ordinal);
        Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission"));

        _h.FolderPermissionRefusals.Clear();
        var named = await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, authority: Allowed);
        Assert.False(named.Success);
        Assert.False(named.Unconfirmed, named.Message);
    }

    [Theory]
    [InlineData("NT User:S-1-5-32-544")] // a system principal's SID, not an account's
    [InlineData("NT User:")]
    [InlineData("NT User:jdoe")]
    [InlineData("User:" + EntrySid)]
    public async Task AnOnPremCalendarRemovalTypedInAnotherForm_IsRefusedUnbound_AndTheRefusalNamesTheFolderForm(string typed)
    {
        var result = await new OnPremService(_h).RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.False(result.Success);
        Assert.EndsWith(ExchangeServiceBase.RemovalBySidHint, result.Message, StringComparison.Ordinal);
        Assert.Contains("NT User:S-1-5-21-...", ExchangeServiceBase.RemovalBySidHint, StringComparison.Ordinal);
        Assert.Empty(_h.Calls);
    }

    [Theory]
    [InlineData("NT User:" + EntrySid, false, true)]
    [InlineData(EntrySid, false, true)]
    [InlineData("NT User:" + EntrySid, true, false)] // a grant is never typed as a SID
    [InlineData("Default", true, true)]
    [InlineData("jdoe@contoso.test", false, false)]
    [InlineData("S-1-1-0", true, true)]
    [InlineData("Everyone", true, false)] // a bare word names an account to be bound, whatever it spells
    [InlineData(@"NT AUTHORITY\SELF", false, true)]
    public void ACalendarChangeNamesNoAccount_ForABuiltInEntryOrARemovalTypedAsASid(string typed, bool grant, bool namesNoAccount) =>
        Assert.Equal(namesNoAccount, CalendarPermissionService.NamesNoAccount(typed, removal: !grant));

    [Theory]
    [InlineData("Everyone", null)] // a group may carry the name: Everyone is selected by its SID alone
    [InlineData(" everyone ", null)]
    [InlineData("CREATOR OWNER", null)]
    [InlineData("S-1-1-0", "Everyone")]
    [InlineData(" s-1-3-0 ", "CREATOR OWNER")]
    [InlineData(@"NT AUTHORITY\SELF", @"NT AUTHORITY\SELF")]
    [InlineData(@" nt authority\network ", @"NT AUTHORITY\NETWORK")]
    [InlineData("self", null)] // a bare word is bound as any grantee is, never taken for the principal
    [InlineData("network", null)]
    [InlineData("system", null)]
    [InlineData("Users", null)]
    [InlineData("administrators", null)]
    [InlineData("interactive", null)]
    [InlineData("authenticated users", null)]
    [InlineData("S-1-5-10", @"NT AUTHORITY\SELF")]
    [InlineData(@"nt authority\authenticated users", @"NT AUTHORITY\Authenticated Users")]
    [InlineData("S-1-5-11", @"NT AUTHORITY\Authenticated Users")]
    [InlineData(@"BUILTIN\Administrators", @"BUILTIN\Administrators")]
    [InlineData("S-1-5-32-544", @"BUILTIN\Administrators")]
    [InlineData(@"CONTOSO\SELF", null)] // a domain account that happens to share a bare name is not the principal
    [InlineData(@"NT AUTHORITY\Everyone2", null)]
    [InlineData("S-1-5-21-1-2-3-500", null)]
    [InlineData("Default", null)]
    [InlineData("jdoe@contoso.test", null)]
    [InlineData("", null)]
    public void AWellKnownPrincipal_IsRecognisedFromTheFixedListOnly_AndNamedByItsFullName(string typed, string? named) =>
        Assert.Equal(named, ExchangeServiceBase.WellKnown(typed)?.Name);

    [Theory]
    [InlineData("set")]
    [InlineData("add")]
    [InlineData("remove")]
    public async Task AnExchangeOnlineCalendarWrite_NamesTheOneRecipientTheNameAnswersAs_ByItsGuid_NeverTheNameTyped(string write)
    {
        var recipient = Guid.Parse("7c7c7c7c-1111-4222-8333-444444444444");
        _h.AddRecipient(Trustee, recipient, aliases: "jdoe");
        // A Set alone and a removal are for a user who holds an entry; a Set for one who holds none is answered so, and an Add follows.
        if (write != "add")
            TheTrusteeHoldsAnEntry(recipient.ToString("D"));

        var result = write == "remove"
            ? await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), "jdoe", TestContext.Current.CancellationToken, authority: Allowed)
            : await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), "jdoe", CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.True(result.Success, result.Message);
        var writes = _h.Calls.Cast<System.Collections.Hashtable>().Where(Writes).ToList();
        Assert.Equal(write == "add" ? 2 : 1, writes.Count);
        Assert.All(writes, call => Assert.Equal(recipient.ToString("D"), ExchangeWriteHarness.Bound(call, "User")?.ToString()));
        Assert.Equal("jdoe", ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Get-Recipient")), "Identity")?.ToString());
        Assert.Equal(recipient.ToString("D"), result.WrittenGrantee);
    }

    [Theory]
    [InlineData(true, "none")]
    [InlineData(false, "none")]
    [InlineData(true, "not read")]
    [InlineData(false, "not read")]
    public async Task AnExchangeOnlineCalendarWrite_ForAGranteeExchangeOnlineDoesNotAnswerAsOneRecipient_IsRefused_WithNothingWritten(bool set, string how)
    {
        // A GUID names one recipient or none, and the stand-in holds none under this one; a read that fails is not "none".
        var typed = how == "none" ? "5e5e5e5e-1111-4222-8333-444444444444" : "jdoe";
        if (how == "not read")
            _h.Failures["Get-Recipient"] = "The stand-in could not read the recipient.";

        var result = set
            ? await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed)
            : await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.False(result.Success);
        Assert.Equal(how == "none"
            ? $"Refused: Exchange Online holds no recipient for '{typed}'. Nothing was written." + (set ? "" : " " + ExchangeServiceBase.RemovalBySidHint)
            : $"Refused: Exchange Online could not be asked who '{typed}' is: The stand-in could not read the recipient. Nothing was written.", result.Message);
        Assert.Empty(_h.Writes);
        Assert.Null(result.WrittenGrantee);
    }

    [Fact]
    public async Task AnOnPremRemove_SendsTheValidatedMailbox_AndWritesItsCalendar()
    {
        TheTrusteeHoldsAnEntry();

        var result = await new OnPremService(_h).RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, BoundTrustee, Allowed);

        Assert.True(result.Success, result.Message);
        var sent = _h.CallsTo("Invoke-Command");
        Assert.Equal(2, sent.Count);
        Assert.Equal(Checked.ToString("D"), ExchangeWriteHarness.Argument(sent[0], 0));
        Assert.Equal(Folder(Checked), ExchangeWriteHarness.Argument(sent[1], 0));
        Assert.Equal(Folder(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission")), "Identity"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAValidatedMailbox_TheOnPremPathAsksForNoCredential_AndRunsNothing(bool set)
    {
        var service = new OnPremService(_h);

        var result = set
            ? await service.SetCalendarPermissionOnPremAsync(Typed, null, Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, Allowed)
            : await service.RemoveCalendarPermissionOnPremAsync(Typed, null, Trustee, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.False(result.Success);
        Assert.Equal(ValidatedMailbox.Refusal(Typed), result.Message);
        Assert.Equal(0, service.CredentialRequests);
        Assert.Empty(_h.Calls);
    }

    // ---- sweep item 23: one command per Invoke-Command, the folder read on-premises -----------------

    [Fact]
    public async Task AnOnPremSetWithNoEntryToSet_AddsInACommandOfItsOwn_OnTheSameFolder()
    {
        _h.Failures["Set-MailboxFolderPermission"] = "There is no existing permission entry found for user: jdoe.";

        var result = await new OnPremService(_h).SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, Allowed);

        Assert.True(result.Success, result.Message);
        var sent = _h.CallsTo("Invoke-Command");
        Assert.Equal(4, sent.Count); // and the entry read back, in a command of its own
        Assert.Contains("Get-MailboxFolderPermission", (string)sent[3]["Script"]!, StringComparison.Ordinal);
        Assert.Contains("Set-MailboxFolderPermission", (string)sent[1]["Script"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("Add-MailboxFolderPermission", (string)sent[1]["Script"]!, StringComparison.Ordinal);
        Assert.Contains("Add-MailboxFolderPermission", (string)sent[2]["Script"]!, StringComparison.Ordinal);
        var added = Assert.Single(_h.CallsTo("Add-MailboxFolderPermission"));
        Assert.Equal(Folder(Checked), ExchangeWriteHarness.Bound(added, "Identity"));
        Assert.Equal("Reviewer", ExchangeWriteHarness.Bound(added, "AccessRights")?.ToString());
    }

    [Theory]
    [InlineData("The user isn't valid for this operation.", false)]
    [InlineData("The user 'John Doe' isn't valid for this operation.", true)]
    [InlineData("The user '" + Trustee + "' isn't valid for this operation.", true)]
    public async Task AnOnPremSetRefusedForAnotherReason_SendsNoAdd_AndIsThatFailure_UnlessItNamesAnObjectTheCommandDidNotSend(string refusal, bool unconfirmed)
    {
        // The Set names the grantee by the account bound for them, so that account's GUID is what it sent. A refusal
        // that names nothing is the Set's own answer, a plain failure. One that names the grantee as Exchange knows
        // them - or as the operator typed them - names something the command never sent, which decides nothing: the
        // change says it could not be confirmed. Either way no Add follows.
        _h.Failures["Set-MailboxFolderPermission"] = ExchangeWriteHarness.RefusedOnPrem(refusal);

        var result = await new OnPremService(_h).SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, Allowed);

        Assert.False(result.Success);
        Assert.Contains("isn't valid for this operation", result.Message, StringComparison.Ordinal);
        Assert.Equal(unconfirmed, result.Unconfirmed);
        Assert.Equal(unconfirmed, result.Message.Contains("could not be confirmed", StringComparison.Ordinal));
        Assert.Equal(TrusteeAccount, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-MailboxFolderPermission")), "User")?.ToString());
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
    }

    [Theory]
    [InlineData(true, "John Doe")]
    [InlineData(false, "John Doe")]
    [InlineData(true, "Session Host")]
    [InlineData(false, "Connection Team")]
    public async Task ACalendarSet_AnsweredNoEntryForTheNameExchangeKnowsTheGranteeBy_AddsOne_ThoughTheCommandSentAGuid(bool onPrem, string named)
    {
        // The refusal in the one shape recorded from production, naming the user as Exchange does - not the GUID the
        // Set sent, and a name that may hold a dead session's word. The sentence decides it: the Add follows, for the
        // same bound identity.
        _h.AddRecipient(Trustee, Guid.Parse("7c7c7c7c-1111-4222-8333-444444444444"));
        _h.Failures["Set-MailboxFolderPermission"] = ExchangeWriteHarness.RecordedRefusal($"There is no existing permission entry found for user: {named}.");

        var result = onPrem
            ? await new OnPremService(_h).SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, Allowed)
            : await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.True(result.Success, result.Message);
        var sent = onPrem ? TrusteeAccount : "7c7c7c7c-1111-4222-8333-444444444444";
        Assert.Equal(sent, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-MailboxFolderPermission")), "User")?.ToString());
        Assert.Equal(sent, ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-MailboxFolderPermission")), "User")?.ToString());
    }

    // ---- a calendar's built-in entries: Default and Anonymous name no account ---------------------------------------------

    [Theory]
    [InlineData("Default", "Default")]
    [InlineData("default", "Default")]
    [InlineData(" ANONYMOUS ", "Anonymous")]
    [InlineData("Default User", null)]
    [InlineData("default@contoso.test", null)]
    [InlineData(@"CONTOSO\Default", null)]
    [InlineData("Defaults", null)]
    [InlineData("Anon", null)]
    [InlineData("", null)]
    public void OnlyTheNamesDefaultAndAnonymous_InAnyLetterCase_AreACalendarsBuiltInEntry(string typed, string? entry) =>
        Assert.Equal(entry, CalendarPermissionService.BuiltInEntry(typed));

    [Theory]
    [InlineData("set", "default", "Default")]
    [InlineData("set", "Anonymous", "Anonymous")]
    [InlineData("remove", "ANONYMOUS", "Anonymous")]
    public async Task AnOnPremisesWriteForABuiltInEntry_NamesTheEntryAsItIs_WithNoAccountBoundForIt(string write, string typed, string entry)
    {
        // As these entries were written on-premises before every write named a bound account: by their own name, on a
        // folder that holds them as every calendar does. No binding is handed, because there is no account to bind.
        var service = new OnPremService(_h);

        var result = write == "remove"
            ? await service.RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, TestContext.Current.CancellationToken, authority: Allowed)
            : await service.SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, "Reviewer", TestContext.Current.CancellationToken, authority: Allowed);

        Assert.True(result.Success, result.Message);
        var sent = Assert.Single(_h.Calls.Cast<System.Collections.Hashtable>(), Writes);
        Assert.Equal(write == "remove" ? "Remove-MailboxFolderPermission" : "Set-MailboxFolderPermission", (string)sent["__Command"]!);
        Assert.Equal(entry, ExchangeWriteHarness.Bound(sent, "User")?.ToString());
        Assert.Null(result.WrittenGrantee); // an entry of the folder, not an identity bound for the change
    }

    [Theory]
    [InlineData(true, "Default", "Default")]
    [InlineData(true, " anonymous ", "Anonymous")]
    [InlineData(false, "anonymous", "Anonymous")]
    [InlineData(false, "DEFAULT", "Default")]
    public async Task AnExchangeOnlineChangeToABuiltInEntry_NamesTheEntryAsItIs_WithNothingLookedUpOrRecordedForIt(bool set, string typed, string entry)
    {
        // Owner ruling 2026-12-01: changed in Exchange Online as on-premises - by Exchange's own spelling of the entry,
        // on a folder that holds it as every calendar does; no recipient is looked up and none is recorded as written.
        var result = set
            ? await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority: Allowed)
            : await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), typed, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.True(result.Success, result.Message);
        var sent = Assert.Single(_h.CallsTo(set ? "Set-MailboxFolderPermission" : "Remove-MailboxFolderPermission"));
        Assert.Equal(entry, ExchangeWriteHarness.Bound(sent, "User")?.ToString());
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission")); // the entry exists: the Set is the ordinary path
        Assert.Empty(_h.CallsTo("Get-Recipient"));
        Assert.Null(result.WrittenGrantee);
        var held = _h.FolderPermissionEntries().Where(holder => holder.User == entry).ToList();
        if (set)
            Assert.Equal([(entry, "Reviewer")], held);
        else
            Assert.Empty(held);
    }

    [Fact]
    public async Task AnExchangeOnlineSetForABuiltInEntryTheFolderDoesNotHold_IsFollowedByTheAdd_AsForAnyUser()
    {
        // The Set-then-Add flow passes through for a built-in entry too: Exchange's answer in the recorded shape.
        _h.FolderPermissionsWithNoEntry.Add("Anonymous");

        var result = await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), "Anonymous", CalendarAccessRight.LimitedDetails, TestContext.Current.CancellationToken, authority: Allowed);

        Assert.True(result.Success, result.Message);
        Assert.Equal("Anonymous", ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Add-MailboxFolderPermission")), "User")?.ToString());
        Assert.Contains(("Anonymous", "LimitedDetails"), _h.FolderPermissionEntries());
        Assert.Empty(_h.CallsTo("Get-Recipient"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARemovalOfABuiltInEntryThatExchangeRefuses_IsExchangesRefusal_InItsWords(bool onPrem)
    {
        _h.FolderPermissionRefusals["Remove-MailboxFolderPermission|Default"] = "The stand-in cannot remove the Default entry.";

        var result = onPrem
            ? await new OnPremService(_h).RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), "Default", TestContext.Current.CancellationToken, authority: Allowed)
            : await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), "Default", TestContext.Current.CancellationToken, authority: Allowed);

        Assert.False(result.Success);
        Assert.False(result.Unconfirmed);
        Assert.Contains("The stand-in cannot remove the Default entry", result.Message, StringComparison.Ordinal);
        Assert.Equal("Default", ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Remove-MailboxFolderPermission")), "User")?.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremWriteOnALocalizedCalendar_WritesThatFolder_NotBackslashCalendar(bool set)
    {
        TheTrusteeHoldsAnEntry();
        var service = new OnPremService(_h);
        var result = set
            ? await service.SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Vip), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, Allowed)
            : await service.RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Vip), Trustee, TestContext.Current.CancellationToken, BoundTrustee, Allowed);

        Assert.True(result.Success, result.Message);
        var written = Assert.Single(_h.CallsTo(set ? "Set-MailboxFolderPermission" : "Remove-MailboxFolderPermission"));
        Assert.Equal(Vip.ToString("D") + @":\Kalender", ExchangeWriteHarness.Bound(written, "Identity"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnPremFolderReadThatFails_WritesNothing_AndSaysSo(bool set)
    {
        _h.Failures["Get-MailboxFolderStatistics"] = "The operation couldn't be performed because the mailbox is unavailable.";
        var service = new OnPremService(_h);

        var result = set
            ? await service.SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, Allowed)
            : await service.RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, BoundTrustee, Allowed);

        Assert.False(result.Success);
        Assert.Contains("calendar folder could not be read", result.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was written", result.Message, StringComparison.Ordinal);
        Assert.False(result.Unconfirmed);
        Assert.Empty(_h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Remove-MailboxFolderPermission"));
    }

    [Theory]
    [InlineData(CalendarPermissionService.OnPremSetScript)]
    [InlineData(CalendarPermissionService.OnPremAddScript)]
    [InlineData(CalendarPermissionService.OnPremRemoveScript)]
    public void EachOnPremWriteScript_ConvertsToOneCommand_AsTheNoLanguageEndpointRequires(string script)
    {
        // What Invoke-Command does before it sends: a block that converts goes as a command; one that does not goes as
        // script text, which a no-language endpoint refuses.
        // The conversion needs a runspace's context, so it is asked inside one.
        using var ps = PowerShell.Create();
        ps.AddScript("param($s) [scriptblock]::Create($s).GetPowerShell('folder', 'user', 'Reviewer').Commands.Commands.Count").AddArgument(script);
        var converted = ps.Invoke();
        Assert.False(ps.HadErrors, string.Join(" | ", ps.Streams.Error.Select(e => e.ToString())));
        Assert.Equal(1, (int)Assert.Single(converted).BaseObject);
    }

    [Fact]
    public void ANoLanguageRefusal_IsNotADeadSession_SoTheWriteIsNotFiledUnconfirmed()
    {
        // As the endpoint's refusal comes back: the remote error, under the id PowerShell gives it. The id is what says
        // nothing ran; the words alone are read only to keep the session.
        const string words = "The syntax is not supported by this runspace. This can occur if the runspace is in no-language mode.";
        var refusal = new RuntimeException(words, null, new ErrorRecord(new RemoteException(words), ExchangeServiceBase.LanguageModeRefusalId, ErrorCategory.ParserError, null));

        Assert.False(ExoConnectionPool.IsConnectionError(new RemoteException(words)));
        Assert.False(ExoConnectionPool.IsConnectionError(refusal));
        Assert.False(ExchangeServiceBase.OutcomeUnknown(refusal, new ExchangeServiceBase.ConnectionErrorTracker()));
        // Still a dead session: a runspace that has closed, in words with no language-mode phrase.
        Assert.True(ExoConnectionPool.IsConnectionError(new InvalidOperationException("The runspace is not open.")));
    }

    // ---- the CSV bulk loop ---------------------------------------------------------------------

    [Fact]
    public async Task TheBulkLoop_WritesEachRowsOwnValidatedCalendar_AndRefusesARowWithNone()
    {
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        // aud-a69: the trustee is someone - the directory holds their account. One neither Exchange nor the directory holds is
        // refused by the self-grant check as a check that could not be completed.
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);

        var csv = "Target,User,AccessRight\n"
            + $"{Typed},{Trustee},Reviewer\n"
            + $"ghost@contoso.test,{Trustee},Reviewer\n";
        // aud-a43: run as the harness's signed-in operator - the self-grant check refuses a row it cannot say who granted.
        var bulk = await Service().ProcessCalendarPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(csv)), isSet: true, _h.NothingProtectedValidator(resolver), ExchangeWriteHarness.OperatorLogonName,
            _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: WriteAuthorityStandIn.Permission(_ => true));

        Assert.Equal(1, bulk.SuccessCount);
        Assert.Equal(1, bulk.FailedCount);
        Assert.Equal(Folder(Checked), ExchangeWriteHarness.Bound(Assert.Single(_h.CallsTo("Set-MailboxFolderPermission")), "Identity"));

        var rows = _h.AuditRows();
        var written = Assert.Single(rows, r => r.GetProperty("action").GetString() == "BulkSetCalendar");
        Assert.Equal(Typed, written.GetProperty("target").GetString());
        Assert.Equal(Checked.ToString("D"), written.GetProperty(ValidatedMailbox.AuditKey).GetString());

        var refused = Assert.Single(rows, r => r.GetProperty("action").GetString() == "BulkSetCalendar_ExcludedTarget");
        Assert.Equal("ghost@contoso.test", refused.GetProperty("target").GetString());
        Assert.Equal(PermissionValidator.NoMailboxMessage("ghost@contoso.test"), refused.GetProperty("error").GetString());
    }

    // ---- the shared re-check, asked immediately before each command --------------------------------------------------

    private bool _permitted = true;
    private bool _storeUnreadable;
    private readonly ExchangeAdminWeb.Authorization.CircuitRevocation _revocation = new();

    /// <summary>
    /// What the change is allowed on, asked afresh at every ask: the stand-in policy while <see cref="_permitted"/>, not
    /// readable once <see cref="_storeUnreadable"/>, and refused once the circuit is marked revoked.
    /// </summary>
    private WriteAuthority Switchable(TargetProtection? target = null, Func<System.Security.Claims.ClaimsPrincipal>? operatorNow = null) =>
        WriteAuthorityStandIn.Permission(
                _ => _storeUnreadable ? throw new InvalidOperationException("the stand-in policy store is unreadable") : _permitted,
                SelfGrantRefusalRecord.ReauthorizationDenied, operatorNow, _revocation)
            .ForTarget(target ?? TargetProtection.NotProtected);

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

    public static TheoryData<bool, bool, string> WithdrawnAtTheFolderRead => new()
    {
        { false, true, "permission" }, { false, true, "unreadable" }, { false, true, "circuit" }, { false, true, "holds" },
        { false, false, "permission" }, { false, false, "unreadable" }, { false, false, "circuit" }, { false, false, "holds" },
        { true, true, "permission" }, { true, true, "unreadable" }, { true, true, "circuit" }, { true, true, "holds" },
        { true, false, "permission" }, { true, false, "unreadable" }, { true, false, "circuit" }, { true, false, "holds" },
    };

    // The permission goes after the protected-principal check and every earlier ask, while the change reads its folder - the
    // last step before its command. The service's own ask, immediately before the command, refuses: nothing is sent, and
    // the refusal is the change's, recorded by what refused and as found at the re-check. One that still holds is written.
    [Theory]
    [MemberData(nameof(WithdrawnAtTheFolderRead))]
    public async Task APermissionWithdrawnAsTheFolderIsRead_IsRefusedByTheAskAtTheCommand_AndNothingIsSent(bool onPrem, bool set, string how)
    {
        TheTrusteeHoldsAnEntry();
        _h.AtCall = command => { if (command == "Get-MailboxFolderStatistics") Withdraw(how); };
        var authority = Switchable();
        var write = set ? "Set-MailboxFolderPermission" : "Remove-MailboxFolderPermission";

        var result = (onPrem, set) switch
        {
            (false, true) => await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority),
            (false, false) => await Service().RemoveCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, authority),
            (true, true) => await new OnPremService(_h).SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, authority),
            (true, false) => await new OnPremService(_h).RemoveCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, TestContext.Current.CancellationToken, BoundTrustee, authority),
        };

        if (how == "holds")
        {
            Assert.True(result.Success, result.Message);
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
        Assert.Equal(WriteRefusal.AuthorizationStep, result.RefusedBeforeWrite);
        Assert.Null(result.WrittenGrantee);
        Assert.Empty(_h.CallsTo(write));
        var extra = ExchangeServiceBase.WithRefusal(null, result)!;
        Assert.Equal(true, extra[WriteRefusal.AtRecheckKey]);
        Assert.Equal(false, extra["mutationAttempted"]);
    }

    // A Set Exchange answers "no entry" is followed by an Add, which is a write of its own: the permission withdrawn while the
    // Set was answered refuses the Add, which is not sent. The Set changed nothing - and it was sent: the result says so, the
    // refusal it carries still stops a CSV run, and its record says a mutation was attempted, never that none was.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APermissionWithdrawnAsTheSetIsAnsweredNoEntry_IsRefusedBeforeTheAdd_AndTheAddIsNotSent(bool onPrem)
    {
        var sets = 0;
        _h.AtCall = command => { if (command == "Set-MailboxFolderPermission" && ++sets == 1) Withdraw("permission"); };
        var authority = Switchable();

        var result = onPrem
            ? await new OnPremService(_h).SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, authority)
            : await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority);

        Assert.False(result.Success);
        Assert.StartsWith($"Set-MailboxFolderPermission was sent for {Trustee} on ", result.Message, StringComparison.Ordinal);
        Assert.Contains("and Exchange answered that they hold no entry there; the Add-MailboxFolderPermission that follows was not sent: "
            + "authorization was refused before the Add (", result.Message, StringComparison.Ordinal);
        Assert.EndsWith("No permission on the calendar was changed.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was written", result.Message, StringComparison.Ordinal);
        Assert.NotNull(result.RecheckRefusal); // a refusal of the operator: it stops a CSV run
        Assert.True(CalendarPermissionService.SentBeforeTheRefusal(result));
        Assert.Null(result.RefusedBeforeWrite);
        Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        Assert.Empty(_h.CallsTo("Add-MailboxFolderPermission"));
        var extra = CalendarPermissionService.WithNothingChanged(ExchangeServiceBase.WithRefusal(null, result), result)!; // as the pages and the CSV loop build the record
        Assert.Equal(true, extra["mutationAttempted"]);
        Assert.Equal(WriteRefusal.AuthorizationStep, extra["refusedAt"]);
    }

    // A protected mailbox is written only while the operator may service it, decided at the command from the servicer entry
    // as it stands then: the entry removed while the folder is read refuses as the protected mailbox's refusal.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheServicerEntryRemovedAsTheFolderIsRead_IsRefusedAsTheProtectedMailbox_AndNothingIsSent(bool onPrem)
    {
        TheTrusteeHoldsAnEntry();
        const string servicerGroup = "S-1-5-21-1000-2000-3000-2222";
        var sections = new ExchangeAdminWeb.Services.Storage.SectionAccessRepository(TestConfigStore.Create(_h.Dir));
        void SetServicers(params string[] groups) => sections.SaveAll(new Dictionary<string, string[]>
        {
            ["CalendarPermissions"] = ["S-1-5-21-1000-2000-3000-1111"],
            [ProtectedPrincipalServicerService.SectionKeyFor("CalendarPermissions")] = groups,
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
        var authority = Switchable(TargetProtection.Protected(servicers, "CalendarPermissions", ["User: protected for the test"], null,
            new WriteRefusal(protectedRefusal, WriteRefusal.ProtectedPrincipalStep)), () => servicer);
        _h.AtCall = command => { if (command == "Get-MailboxFolderStatistics") SetServicers(); };

        var result = onPrem
            ? await new OnPremService(_h).SetCalendarPermissionOnPremAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, "Reviewer", TestContext.Current.CancellationToken, BoundTrustee, authority)
            : await Service().SetCalendarPermissionAsync(Typed, ExchangeWriteHarness.Validated(Checked), Trustee, CalendarAccessRight.Reviewer, TestContext.Current.CancellationToken, authority);

        Assert.False(result.Success);
        Assert.Equal(protectedRefusal, result.Message);
        Assert.Equal(WriteRefusal.ProtectedPrincipalStep, result.RecheckRefusal!.RefusedAt);
        Assert.Null(authority.ServicedNote);
        Assert.Empty(_h.CallsTo("Set-MailboxFolderPermission"));
    }

    // A CSV run: the permission withdrawn once the first row's Set is sent. That row stands and is reported written; the
    // second row's ask at its command refuses, nothing is sent for it, and its row records the refusal.
    [Fact]
    public async Task TheBulkLoop_APermissionWithdrawnBetweenTwoRows_LeavesTheFirstWritten_AndSendsNothingForTheSecond()
    {
        TheTrusteeHoldsAnEntry();
        var resolver = ExchangeWriteHarness.ExchangeKnows(Typed, "shared@contoso.test", Checked);
        var email = Substitute.For<EmailService>(_h.Config, Substitute.For<ILogger<EmailService>>());
        _h.Forest.AddUser("jdoe", upn: Trustee, mail: Trustee, proxies: [$"SMTP:{Trustee}"]);
        _h.AtCall = command => { if (command == "Set-MailboxFolderPermission") Withdraw("permission"); };
        var permission = WriteAuthorityStandIn.Permission(_ => _permitted, SelfGrantRefusalRecord.ReauthorizationDenied);

        var csv = "Target,User,AccessRight\n" + $"{Typed},{Trustee},Reviewer\n" + $"{Typed},{Trustee},Editor\n";
        var bulk = await Service().ProcessCalendarPermissionsCsvAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(csv)), isSet: true, _h.NothingProtectedValidator(resolver), ExchangeWriteHarness.OperatorLogonName,
            _h.Audit, email, "10.0.0.5", "INC100", actingUser: _h.Operator, permission: permission);

        Assert.Equal((1, 1), (bulk.SuccessCount, bulk.FailedCount));
        Assert.Equal(new[] { "SUCCESS", "FAILED" }, bulk.Entries.Select(entry => entry.Status));
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, bulk.Entries.Last().Message);
        Assert.Single(_h.CallsTo("Set-MailboxFolderPermission"));
        var rows = _h.AuditRows().Where(r => r.GetProperty("action").GetString() == "BulkSetCalendar").ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal("Success", rows[0].GetProperty("result").GetString());
        Assert.Equal("Failed", rows[1].GetProperty("result").GetString());
        Assert.Equal(SelfGrantRefusalRecord.ReauthorizationDenied, rows[1].GetProperty("error").GetString());
        RecheckBeforeWriteHarness.AssertRefusalRow(rows[1], WriteRefusal.AuthorizationStep, foundAtRecheck: true);
    }
}
