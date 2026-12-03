using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Covers the pure decisions ConferenceRoomService makes about a synced (on-prem mastered) object:
/// IsOnPremMasteredWriteError, which classifies Exchange Online's refusal of a write it does not
/// master, and the room-list add's fallback classification and messages.
/// </summary>
public class ConferenceRoomSyncedRoomTests
{
    [Fact]
    public void IsOnPremMasteredWriteError_WriteScopeMessage_True()
    {
        const string msg = "The operation on mailbox \"e94787fa\" failed because it's out of the current user's write scope. The action 'Set-Mailbox', 'CustomAttribute9', can't be performed on the object.";
        Assert.True(ConferenceRoomService.IsOnPremMasteredWriteError(msg));
    }

    [Fact]
    public void IsOnPremMasteredWriteError_SynchronizedFromOnPremMessage_True()
    {
        const string msg = "...because the object is being synchronized from your on-premises organization. This action should be performed on the object in your on-premises organization.";
        Assert.True(ConferenceRoomService.IsOnPremMasteredWriteError(msg));
    }

    [Theory]
    [InlineData("The term 'Set-Mailbox' is not recognized.")]
    [InlineData("Insufficient permissions to perform the operation.")]
    [InlineData("")]
    [InlineData(null)]
    public void IsOnPremMasteredWriteError_UnrelatedOrEmpty_False(string? msg)
    {
        Assert.False(ConferenceRoomService.IsOnPremMasteredWriteError(msg));
    }

    // --- Room-list add fallback classification (docs/ConferenceRooms-OnPremRoomListAdd-Plan.md) ---

    [Fact]
    public void ClassifyRoomListAddFailure_SyncedFromOnPrem_FallsBackToOnPrem()
    {
        // The exact stakeholder error (2026-07-01): an on-prem-mastered room list.
        const string msg = "The operation on Identity \"40a5acc2-82d5-4010-a672-47fd7f1f44bbc\" failed because it's out of the current user's write scope. The action 'Add-DistributionGroupMember', 'ErrorAction,Identity,Member', can't be performed on the object because the object is being synchronized from your on-premises organization. This action should be performed on the object in your on-premises organization.";
        Assert.Equal(ConferenceRoomService.RoomListAddAction.OnPremFallback,
            ConferenceRoomService.ClassifyRoomListAddFailure(msg));
    }

    [Theory]
    [InlineData("The room 'x' isn't a room mailbox and can't be added to a room list.")]
    [InlineData("NonRoomMailboxAddToRoomListException: bad recipient type")]
    public void ClassifyRoomListAddFailure_NonRoomMailbox_IsAdAttributeFix_NotFallback(string msg)
    {
        // A room-attribute problem the on-prem membership add cannot fix - must NOT fall back.
        Assert.Equal(ConferenceRoomService.RoomListAddAction.AdAttributeFix,
            ConferenceRoomService.ClassifyRoomListAddFailure(msg));
    }

    [Theory]
    [InlineData("Insufficient permissions to perform the operation.")]
    [InlineData("The term 'Add-DistributionGroupMember' is not recognized.")]
    [InlineData("")]
    [InlineData(null)]
    public void ClassifyRoomListAddFailure_UnrelatedOrEmpty_Surfaced(string? msg)
    {
        // Anything else is surfaced as-is (no fallback, no masking).
        Assert.Equal(ConferenceRoomService.RoomListAddAction.Surface,
            ConferenceRoomService.ClassifyRoomListAddFailure(msg));
    }

    [Fact]
    public void BuildRoomListAddedMessage_Cloud_HasNoSyncNote()
    {
        var msg = ConferenceRoomService.BuildRoomListAddedMessage("San Jose Conference Rooms", viaOnPrem: false);
        Assert.Contains("San Jose Conference Rooms", msg);
        Assert.DoesNotContain("directory sync", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildRoomListAddedMessage_OnPrem_TellsOperatorAboutSyncDelay()
    {
        var msg = ConferenceRoomService.BuildRoomListAddedMessage("San Jose Conference Rooms", viaOnPrem: true);
        Assert.Contains("San Jose Conference Rooms", msg);
        Assert.Contains("on-prem", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("directory sync", msg, StringComparison.OrdinalIgnoreCase);
        // No synchronization is assumed and no interval named: the organization may run none, or another one.
        Assert.EndsWith("after the organization's next directory synchronization, where there is one.", msg, StringComparison.Ordinal);
        Assert.DoesNotContain("min", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PermissionRemovalStep_NoErrors_Succeeds()
    {
        var step = ConferenceRoomService.BuildPermissionRemovalStep([]);

        Assert.True(step.Success);
        Assert.Equal("Remove existing permissions", step.Stage);
    }

    [Fact]
    public void PermissionRemovalStep_AnyError_FailsWithDetail()
    {
        // A CEO conversion must never report success while previous permission
        // holders retain access; every captured removal error fails the step.
        var step = ConferenceRoomService.BuildPermissionRemovalStep(
            ["alice@contoso.com: Access is denied.", "Get-MailboxFolderPermission: timeout"]);

        Assert.False(step.Success);
        Assert.Contains("alice@contoso.com", step.Error);
        Assert.Contains("timeout", step.Error);
    }

    [Fact]
    public void PermissionRemovalStep_AnEntryThatWasGoneAlready_IsNoError_AndIsSaidApart()
    {
        // Exchange Online answered that the user held no entry and the folder no longer listed it: nothing failed, and
        // the step says what was already so. Beside a real error the step still fails, and says both.
        const string Gone = "no calendar permission of alice@contoso.com (There is no existing permission entry found for user: alice@contoso.com)";

        var done = ConferenceRoomService.BuildPermissionRemovalStep([], [Gone]);
        var failed = ConferenceRoomService.BuildPermissionRemovalStep(["bob@contoso.com: Access is denied."], [Gone]);

        Assert.True(done.Success);
        Assert.Equal($"Exchange answered that it is already in place: {Gone}.", done.Error);
        Assert.False(failed.Success);
        Assert.Equal($"bob@contoso.com: Access is denied. Exchange answered that it is already in place: {Gone}.", failed.Error);
    }
}
