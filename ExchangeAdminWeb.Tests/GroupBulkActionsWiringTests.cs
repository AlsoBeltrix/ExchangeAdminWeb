using System.Text.RegularExpressions;
using Xunit;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// docs/GroupBulkActions-Plan.md source guards (section 8). There is no bUnit harness, so the
/// page wiring the plan's acceptance criteria depend on is pinned by reading the page text:
/// the single button and the bulk loop share ONE per-member handler (AC3/AC8), the
/// authorization re-check lives inside that handler so it runs per row (gba-1), the batch
/// audit's success comes from the summary (AC5), the loop sends no per-member admin email
/// (AC6), select-all uses the row checkbox's own predicate (AC1), and the bulk handler
/// snapshots the group before its first await (AC12). Behavior lives in
/// BulkIdentityListTests; the end-to-end proof is the plan's manual checks.
/// </summary>
public class GroupBulkActionsWiringTests
{
    private static string AdminPage() => File.ReadAllText(
        AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "GroupManagement.razor"));

    private static string SelfServicePage() => File.ReadAllText(
        AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "SelfServiceGroups.razor"));

    /// <summary>Bounds a method body from its signature to the next member at the same indent.</summary>
    private static string Body(string text, string signature)
    {
        var start = text.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, signature + " not found - tripwire is stale.");
        var end = text.IndexOf("\n    private ", start + signature.Length, StringComparison.Ordinal);
        var endDoc = text.IndexOf("\n    /// <summary>", start + signature.Length, StringComparison.Ordinal);
        var endMarker = text.IndexOf("\n    // -----", start + signature.Length, StringComparison.Ordinal);
        foreach (var candidate in new[] { endDoc, endMarker })
            if (candidate >= 0 && (end < 0 || candidate < end))
                end = candidate;
        if (end < 0)
            end = text.LastIndexOf('}');
        Assert.True(end > start, "Could not bound " + signature + " - update the tripwire.");
        return text[start..end];
    }

    private static int CountOf(string text, string needle) => Regex.Matches(text, Regex.Escape(needle)).Count;

    // ----- S2: GroupManagement bulk remove -----

    [Fact]
    public void GroupManagement_SingleAndBulkRemove_ShareRemoveOneAsync()
    {
        var page = AdminPage();

        // Exactly one service remove call on the page, inside RemoveOneAsync.
        Assert.Equal(1, CountOf(page, "GroupService.RemoveMemberAsync("));
        Assert.Contains("GroupService.RemoveMemberAsync(", Body(page, "private async Task<BulkRowOutcome> RemoveOneAsync("), StringComparison.Ordinal);

        Assert.Contains("await RemoveOneAsync(group, listed, ticket, sendAdminEmail: true,", Body(page, "private async Task RemoveMember(GroupMemberInfo listed)"), StringComparison.Ordinal);
        Assert.Contains("RemoveOneAsync(group, row, ticket, sendAdminEmail: false, permission, boundGroup, (actor, actorAddress))", Body(page, "private async Task RemoveSelectedAsync()"), StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagement_PerRowRemoveHandler_RechecksAuthorization()
    {
        var page = AdminPage();
        var one = Body(page, "private async Task<BulkRowOutcome> RemoveOneAsync(");

        // gba-1: each row asks for itself before its lookups, its refusal recorded by what refused, and hands the
        // permission to the service, which asks it again as the last step before the row's write
        // (GroupManagementRecheckBeforeWriteTests drives that ask).
        Assert.Contains("await permission.AskOperatorAsync()", one, StringComparison.Ordinal);
        Assert.Contains("RefusedRowAsync(", one, StringComparison.Ordinal);
        var iAuth = one.IndexOf("await permission.AskOperatorAsync()", StringComparison.Ordinal);
        var iWrite = one.IndexOf("GroupService.RemoveMemberAsync(", StringComparison.Ordinal);
        Assert.True(iAuth >= 0 && iWrite > iAuth, "The authorization check must precede the service write inside RemoveOneAsync.");
        Assert.Contains("listed.DistinguishedName, permission, boundGroup)", one, StringComparison.Ordinal);

        // The bulk loop itself makes no service write of its own.
        var bulk = Body(page, "private async Task RemoveSelectedAsync()");
        Assert.DoesNotContain("GroupService.RemoveMemberAsync(", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("GroupService.AddMemberAsync(", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagement_BulkRemoveAudit_UsesSummarySuccess()
    {
        var bulk = Body(AdminPage(), "private async Task RemoveSelectedAsync()");

        Assert.Contains("const string action = \"GroupManagement_BulkRemoveMembers\";", bulk, StringComparison.Ordinal);
        Assert.Contains("var summary = BulkOutcomeSummary.Of(outcomes);", bulk, StringComparison.Ordinal);
        // The detail is the summary's, or - for a batch the permission stopped part-way - what was written and what was not.
        Assert.Contains("AuditBatch(actor, actorAddress, action, group, ticket, summary.Success, errorDetail, summary.Requested, summary.Done, summary.NotDone, summary.MemberLines,", bulk, StringComparison.Ordinal);
        Assert.Contains("? summary.ErrorDetail", bulk, StringComparison.Ordinal);
        // Never a hard-coded success on the batch event.
        Assert.DoesNotContain("AuditBatch(actor, actorAddress, action, group, ticket, true,", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagement_BulkRemoveLoop_DoesNotSendPerMemberAdminEmail()
    {
        var page = AdminPage();
        var bulk = Body(page, "private async Task RemoveSelectedAsync()");

        // D1: the loop passes sendAdminEmail: false and ONE summary email follows the loop.
        Assert.Contains("sendAdminEmail: false", bulk, StringComparison.Ordinal);
        Assert.Equal(1, CountOf(bulk, "Email.SendAdminNotificationAsync("));
        var iLoop = bulk.IndexOf("await BulkOutcomeSummary.RunUntilRefusedAsync(rows,", StringComparison.Ordinal);
        var iEmail = bulk.IndexOf("Email.SendAdminNotificationAsync(", StringComparison.Ordinal);
        Assert.True(iLoop >= 0 && iEmail > iLoop, "The summary email must follow the loop.");

        // The single button still sends its own per-member email.
        Assert.Contains("sendAdminEmail: true", Body(page, "private async Task RemoveMember(GroupMemberInfo listed)"), StringComparison.Ordinal);
        var one = Body(page, "private async Task<BulkRowOutcome> RemoveOneAsync(");
        Assert.Contains("if (sendAdminEmail)", one, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagement_SelectAll_SkipsDisabledRows()
    {
        var page = AdminPage();

        // The row checkbox disables on CanRemove; select-all iterates SelectableMembers, which
        // filters on the same CanRemove predicate - the single Remove button's enablement.
        Assert.Contains("disabled=\"@(IsBusy || !CanRemove(member))\"", page, StringComparison.Ordinal);
        Assert.Contains("private List<GroupMemberInfo> SelectableMembers() => memberList?.Members.Where(CanRemove).ToList()", page, StringComparison.Ordinal);
        Assert.Contains("foreach (var m in SelectableMembers())", Body(page, "private void ToggleSelectAll(bool on)"), StringComparison.Ordinal);
        Assert.Contains("private static bool CanRemove(GroupMemberInfo m) => !string.IsNullOrEmpty(m.ObjectGuid) && !m.IsPrimaryMember;", page, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagement_BulkRemove_SnapshotsGroupBeforeFirstAwait()
    {
        // Code view (prog-8 sweep). "await " is an ordinary English word, the snapshot rule is
        // exactly what a comment in this handler would explain, and "selectedGroup." below is a
        // DoesNotContain - so prose either moves the anchor or invents the live read. Every
        // needle in this test is code, so nothing needs the raw body.
        var bulk = ProgressScan.CodeView(Body(AdminPage(), "private async Task RemoveSelectedAsync()"));

        var iSnap = bulk.IndexOf("var group = selectedGroup;", StringComparison.Ordinal);
        var iRows = bulk.IndexOf("var rows = SelectedMembers();", StringComparison.Ordinal);
        var iAwait = bulk.IndexOf("await ", StringComparison.Ordinal);
        Assert.True(iSnap >= 0 && iRows > iSnap, "Group and rows must be snapshotted.");
        Assert.True(iAwait > iRows, "The snapshot must precede the first await in RemoveSelectedAsync.");
        // The refresh guard is the one allowed read of the live selection.
        Assert.DoesNotContain("selectedGroup.", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("selectedGroup!.", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagement_BulkStateNeverSurvivesAGroupSwitchOrReload()
    {
        var page = AdminPage();

        Assert.Contains("ClearBulkState();", Body(page, "private async Task SelectGroup(GroupInfo group)"), StringComparison.Ordinal);
        Assert.Contains("ClearBulkState();", Body(page, "private async Task Search()"), StringComparison.Ordinal);
        Assert.Contains("selectedGuids.Clear();", Body(page, "private async Task LoadMembers()"), StringComparison.Ordinal);
        // S3: a resolution preview made for one group never commits against another.
        Assert.Contains("resolution = null;", Body(page, "private void ClearBulkState()"), StringComparison.Ordinal);
    }

    // ----- S3: GroupManagement bulk add -----

    [Fact]
    public void GroupManagement_SingleAndBulkAdd_ShareAddOneAsync()
    {
        var page = AdminPage();

        Assert.Equal(1, CountOf(page, "GroupService.AddMemberAsync("));
        Assert.Contains("GroupService.AddMemberAsync(", Body(page, "private async Task<BulkRowOutcome> AddOneAsync("), StringComparison.Ordinal);

        Assert.Contains("await AddOneAsync(group, memberLabel, selection?.DistinguishedName, ticket, sendAdminEmail: true,", Body(page, "private async Task AddMember()"), StringComparison.Ordinal);
        // The batch passes the resolution's DN exactly as the picker passes its held DN (AC8), and the objectGUID the
        // preview showed, which the add is bound to.
        Assert.Contains("AddOneAsync(group, row.Line.Text, row.Match!.DistinguishedName, ticket, sendAdminEmail: false, permission, boundGroup, row.Match.ObjectGuid ?? \"\",", Body(page, "private async Task AddResolvedAsync()"), StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagement_PerRowAddHandler_RechecksAuthorization()
    {
        var page = AdminPage();
        var one = Body(page, "private async Task<BulkRowOutcome> AddOneAsync(");

        Assert.Contains("await permission.AskOperatorAsync()", one, StringComparison.Ordinal);
        Assert.Contains("RefusedRowAsync(", one, StringComparison.Ordinal);
        var iAuth = one.IndexOf("await permission.AskOperatorAsync()", StringComparison.Ordinal);
        var iWrite = one.IndexOf("GroupService.AddMemberAsync(", StringComparison.Ordinal);
        Assert.True(iAuth >= 0 && iWrite > iAuth, "The authorization check must precede the service write inside AddOneAsync.");
        Assert.Contains("memberDn, permission, boundGroup, memberObjectGuid)", one, StringComparison.Ordinal);

        var bulk = Body(page, "private async Task AddResolvedAsync()");
        Assert.DoesNotContain("GroupService.AddMemberAsync(", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("GroupService.RemoveMemberAsync(", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagement_BulkAddAudit_UsesSummarySuccess_AndOneSummaryEmail()
    {
        var bulk = Body(AdminPage(), "private async Task AddResolvedAsync()");

        Assert.Contains("const string action = \"GroupManagement_BulkAddMembers\";", bulk, StringComparison.Ordinal);
        Assert.Contains("var summary = BulkOutcomeSummary.Of(outcomes);", bulk, StringComparison.Ordinal);
        Assert.Contains("AuditBatch(actor, actorAddress, action, group, ticket, summary.Success, errorDetail, summary.Requested, summary.Done, summary.NotDone, summary.MemberLines,", bulk, StringComparison.Ordinal);
        Assert.Contains("? summary.ErrorDetail", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("AuditBatch(actor, actorAddress, action, group, ticket, true,", bulk, StringComparison.Ordinal);
        Assert.Contains("sendAdminEmail: false", bulk, StringComparison.Ordinal);
        Assert.Equal(1, CountOf(bulk, "Email.SendAdminNotificationAsync("));
    }

    [Fact]
    public void GroupManagement_BulkAdd_CommitsOnlyResolvedRows()
    {
        var bulk = Body(AdminPage(), "private async Task AddResolvedAsync()");

        Assert.Contains("resolution?.Where(r => r.Status == BulkIdentityList.Status.Resolved && r.Match != null)", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagement_BulkAdd_SnapshotsGroupBeforeFirstAwait()
    {
        // Code view, for the reason on GroupManagement_BulkRemove_SnapshotsGroupBeforeFirstAwait
        // (prog-8 sweep): an "await " anchor and a DoesNotContain on a bare member access.
        var bulk = ProgressScan.CodeView(Body(AdminPage(), "private async Task AddResolvedAsync()"));

        var iSnap = bulk.IndexOf("var group = selectedGroup;", StringComparison.Ordinal);
        var iRows = bulk.IndexOf("var rows = resolution?.Where(", StringComparison.Ordinal);
        var iAwait = bulk.IndexOf("await ", StringComparison.Ordinal);
        Assert.True(iSnap >= 0 && iRows > iSnap, "Group and rows must be snapshotted.");
        Assert.True(iAwait > iRows, "The snapshot must precede the first await in AddResolvedAsync.");
        Assert.DoesNotContain("selectedGroup.", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("selectedGroup!.", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagement_ResolvePaste_UsesTheServiceBatch_AndListsEveryLine()
    {
        var body = Body(AdminPage(), "private async Task ResolvePasteAsync()");

        Assert.Contains("BulkIdentityList.Parse(paste)", body, StringComparison.Ordinal);
        Assert.Contains("await GroupService.ResolveBatchAsync(parsed.Kept)", body, StringComparison.Ordinal);
        // Duplicates and over-cap lines are shown with their reasons, never silently dropped.
        Assert.Contains("parsed.Duplicates.Select(", body, StringComparison.Ordinal);
        Assert.Contains("parsed.OverCap.Select(", body, StringComparison.Ordinal);
        Assert.Contains("BulkIdentityList.Status.NotAttempted", body, StringComparison.Ordinal);
    }

    // ----- S4: SelfServiceGroups bulk remove -----

    [Fact]
    public void SelfService_SingleAndBulkRemove_ShareRemoveOneAsync()
    {
        var page = SelfServicePage();

        Assert.Equal(1, CountOf(page, "GroupService.RemoveListedMemberAsync("));
        Assert.Contains("GroupService.RemoveListedMemberAsync(", Body(page, "private async Task<BulkRowOutcome> RemoveOneAsync("), StringComparison.Ordinal);

        Assert.Contains("await RemoveOneAsync(group, member, sendAdminEmail: true,", Body(page, "private async Task RemoveListedMember(GroupMember member)"), StringComparison.Ordinal);
        Assert.Contains("RemoveOneAsync(group, row, sendAdminEmail: false, permission, (actor, actorAddress))", Body(page, "private async Task RemoveSelectedAsync()"), StringComparison.Ordinal);
    }

    [Fact]
    public void SelfService_PerRowRemoveHandler_RechecksAuthorization()
    {
        var page = SelfServicePage();
        var one = Body(page, "private async Task<BulkRowOutcome> RemoveOneAsync(");

        // gba-1: the row asks before the lookups, a refusal is recorded as refused, and the row hands the permission to
        // the service, which asks it again as the last step before the row's write
        // (SelfServiceGroupsRecheckBeforeWriteTests drives the ask).
        Assert.Contains("await permission.AskOperatorAsync()", one, StringComparison.Ordinal);
        Assert.Contains("RefusedRowAsync(", one, StringComparison.Ordinal);
        var iAuth = one.IndexOf("await permission.AskOperatorAsync()", StringComparison.Ordinal);
        var iWrite = one.IndexOf("GroupService.RemoveListedMemberAsync(", StringComparison.Ordinal);
        Assert.True(iAuth >= 0 && iWrite > iAuth, "The authorization check must precede the service write inside RemoveOneAsync.");
        Assert.Contains("member.DistinguishedName, permission)", one, StringComparison.Ordinal);

        var bulk = Body(page, "private async Task RemoveSelectedAsync()");
        Assert.DoesNotContain("GroupService.RemoveListedMemberAsync(", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("GroupService.ChangeMemberAsync(", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfService_BulkRemoveAudit_UsesSummarySuccess()
    {
        var bulk = Body(SelfServicePage(), "private async Task RemoveSelectedAsync()");

        Assert.Contains("const string action = \"SelfServiceGroups_BulkRemoveMembers\";", bulk, StringComparison.Ordinal);
        Assert.Contains("var summary = BulkOutcomeSummary.Of(outcomes);", bulk, StringComparison.Ordinal);
        // The detail is the summary's, or - for a batch the permission stopped part-way - what was written and what was not.
        Assert.Contains("AuditBatch(actor, actorAddress, action, group, summary.Success, errorDetail, summary.Requested, summary.Done, summary.NotDone, summary.MemberLines,", bulk, StringComparison.Ordinal);
        Assert.Contains("? summary.ErrorDetail", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("AuditBatch(actor, actorAddress, action, group, true,", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfService_BulkRemoveLoop_DoesNotSendPerMemberAdminEmail_ButKeepsAffectedUserNotification()
    {
        var page = SelfServicePage();
        var bulk = Body(page, "private async Task RemoveSelectedAsync()");

        Assert.Contains("sendAdminEmail: false", bulk, StringComparison.Ordinal);
        Assert.Equal(1, CountOf(bulk, "Email.SendAdminNotificationAsync("));
        var iLoop = bulk.IndexOf("await BulkOutcomeSummary.RunUntilRefusedAsync(rows,", StringComparison.Ordinal);
        var iEmail = bulk.IndexOf("Email.SendAdminNotificationAsync(", StringComparison.Ordinal);
        Assert.True(iLoop >= 0 && iEmail > iLoop, "The summary email must follow the loop.");

        var one = Body(page, "private async Task<BulkRowOutcome> RemoveOneAsync(");
        Assert.Contains("if (sendAdminEmail)", one, StringComparison.Ordinal);
        // The affected-member notification is per row and NOT behind the admin-email flag: it
        // goes to a different recipient each time (plan D1).
        Assert.Contains("if (outcome.NotifyAffectedUser)", one, StringComparison.Ordinal);
        Assert.Contains("Email.SendGroupMembershipUserNotificationAsync(outcome.AffectedMemberEmail!, group.Name, actor, false)", one, StringComparison.Ordinal);
        var iFlag = one.IndexOf("if (sendAdminEmail)", StringComparison.Ordinal);
        var iNotify = one.IndexOf("if (outcome.NotifyAffectedUser)", StringComparison.Ordinal);
        Assert.True(iNotify > iFlag, "The affected-user notification must follow the sendAdminEmail block.");
        // ...and sit OUTSIDE it: every brace opened between the two must have closed again, so
        // the notification cannot have been tucked inside the flag's block.
        var between = one[iFlag..iNotify];
        Assert.Equal(between.Count(c => c == '{'), between.Count(c => c == '}'));

        Assert.Contains("sendAdminEmail: true", Body(page, "private async Task RemoveListedMember(GroupMember member)"), StringComparison.Ordinal);
    }

    [Fact]
    public void SelfService_SelectAll_SkipsDisabledRows()
    {
        var page = SelfServicePage();

        Assert.Contains("disabled=\"@(IsManageBusy || !CanRemove(member))\"", page, StringComparison.Ordinal);
        Assert.Contains("private List<GroupMember> SelectableMembers() => groupMembers.Where(CanRemove).ToList();", page, StringComparison.Ordinal);
        Assert.Contains("foreach (var m in SelectableMembers())", Body(page, "private void ToggleSelectAll(bool on)"), StringComparison.Ordinal);
        Assert.Contains("private static bool CanRemove(GroupMember m) => m.IsRemovable && !string.IsNullOrEmpty(m.ObjectGuid);", page, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfService_BulkConfirm_CarriesGroupWarning()
    {
        var page = SelfServicePage();
        var start = page.IndexOf("@if (showRemoveConfirm && SelectedCount > 0)", StringComparison.Ordinal);
        Assert.True(start >= 0, "Bulk confirmation block not found - tripwire is stale.");
        // The confirmation block runs up to the member table that follows it.
        var end = page.IndexOf("<table class=\"table table-sm align-middle mb-0\">", start, StringComparison.Ordinal);
        Assert.True(end > start, "Could not bound the bulk confirmation - update the tripwire.");
        var confirm = page[start..end];

        // D2: the batch confirmation carries the one-way warning for its group rows - as ONE
        // line for all of them (owner, 2026-09-04: a per-row warning pushed the confirm button
        // off the screen), never one per row.
        Assert.Contains("@if (SelectedGroupCount > 0)", confirm, StringComparison.Ordinal);
        Assert.Contains("re-adding it will require an IT Support Desk ticket", confirm, StringComparison.Ordinal);
        Assert.Equal(1, CountOf(confirm, "re-adding it will require an IT Support Desk ticket"));
        Assert.DoesNotContain("@if (sel.Kind == \"Group\")", confirm, StringComparison.Ordinal);
        Assert.DoesNotContain("<li>", confirm, StringComparison.Ordinal);
        // The confirm button precedes the name list, so a long selection cannot scroll it away.
        var iButton = confirm.IndexOf("@onclick=\"RemoveSelectedAsync\"", StringComparison.Ordinal);
        var iNames = confirm.IndexOf("string.Join(\", \", SelectedMembers()", StringComparison.Ordinal);
        Assert.True(iButton >= 0 && iNames > iButton, "The confirm button must come before the name list.");
    }

    [Fact]
    public void GroupManagement_BulkConfirm_IsCompact()
    {
        var page = AdminPage();
        var start = page.IndexOf("@if (showRemoveConfirm && SelectedCount > 0)", StringComparison.Ordinal);
        Assert.True(start >= 0, "Bulk confirmation block not found - tripwire is stale.");
        var end = page.IndexOf("string.Join(\", \", SelectedMembers()", start, StringComparison.Ordinal);
        Assert.True(end > start, "Inline name list not found - tripwire is stale.");
        var confirm = page[start..end];

        Assert.Contains("@onclick=\"RemoveSelectedAsync\"", confirm, StringComparison.Ordinal);
        Assert.DoesNotContain("<li>", confirm, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfService_BulkRemove_SnapshotsGroupBeforeFirstAwait()
    {
        // Code view, same reason as the admin twin (prog-8 sweep). Sharper here: the
        // DoesNotContain needle is "selected.", which is an ordinary English sentence ending.
        var bulk = ProgressScan.CodeView(Body(SelfServicePage(), "private async Task RemoveSelectedAsync()"));

        var iSnap = bulk.IndexOf("var group = selected;", StringComparison.Ordinal);
        var iRows = bulk.IndexOf("var rows = SelectedMembers();", StringComparison.Ordinal);
        var iAwait = bulk.IndexOf("await ", StringComparison.Ordinal);
        Assert.True(iSnap >= 0 && iRows > iSnap, "Group and rows must be snapshotted.");
        Assert.True(iAwait > iRows, "The snapshot must precede the first await in RemoveSelectedAsync.");
        Assert.DoesNotContain("selected.", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("selected!.", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfService_BulkStateNeverSurvivesAGroupSwitchOrReload()
    {
        var page = SelfServicePage();

        Assert.Contains("ClearBulkState();", Body(page, "private async Task SelectGroup(ManageableGroup group)"), StringComparison.Ordinal);
        Assert.Contains("ClearBulkState();", Body(page, "private void BackToGroups()"), StringComparison.Ordinal);
        Assert.Contains("selectedGuids.Clear();", Body(page, "private async Task LoadMembers()"), StringComparison.Ordinal);
    }

    // ----- S5: SelfServiceGroups bulk add -----

    [Fact]
    public void SelfService_SingleAndBulkAdd_ShareChangeOneAsync()
    {
        var page = SelfServicePage();

        // Exactly one typed service change call on the page, inside ChangeOneAsync - the handler
        // the plan calls AddOneAsync (this page's typed handler covers add AND remove).
        Assert.Equal(1, CountOf(page, "GroupService.ChangeMemberAsync("));
        Assert.Contains("GroupService.ChangeMemberAsync(", Body(page, "private async Task<BulkRowOutcome> ChangeOneAsync("), StringComparison.Ordinal);

        Assert.Contains("await ChangeOneAsync(group, identity, operation, sendAdminEmail: true,", Body(page, "private async Task ChangeMember(MembershipOperation operation, string? explicitIdentity = null)"), StringComparison.Ordinal);
        // The batch commits by the resolved user's UPN (sAMAccountName fallback), Add only (AC8).
        Assert.Contains("ChangeOneAsync(group, IdentityOf(row.Match!), MembershipOperation.Add, sendAdminEmail: false, permission, (actor, actorAddress))", Body(page, "private async Task AddResolvedAsync()"), StringComparison.Ordinal);
        Assert.Contains("private static string IdentityOf(BulkIdentityList.Candidate match)", page, StringComparison.Ordinal);
        Assert.Contains("!string.IsNullOrWhiteSpace(match.UserPrincipalName) ? match.UserPrincipalName : (match.SamAccountName ?? \"\")", page, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfService_PerRowChangeHandler_RechecksAuthorization()
    {
        var page = SelfServicePage();
        var one = Body(page, "private async Task<BulkRowOutcome> ChangeOneAsync(");

        Assert.Contains("await permission.AskOperatorAsync()", one, StringComparison.Ordinal);
        Assert.Contains("RefusedRowAsync(", one, StringComparison.Ordinal);
        var iAuth = one.IndexOf("await permission.AskOperatorAsync()", StringComparison.Ordinal);
        var iWrite = one.IndexOf("GroupService.ChangeMemberAsync(", StringComparison.Ordinal);
        Assert.True(iAuth >= 0 && iWrite > iAuth, "The authorization check must precede the service write inside ChangeOneAsync.");
        Assert.Contains("firstAsk.Operator, permission)", one, StringComparison.Ordinal);

        var bulk = Body(page, "private async Task AddResolvedAsync()");
        Assert.DoesNotContain("GroupService.ChangeMemberAsync(", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("GroupService.RemoveListedMemberAsync(", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfService_BulkAddAudit_UsesSummarySuccess_AndOneSummaryEmail_KeepingAffectedUserNotification()
    {
        var page = SelfServicePage();
        var bulk = Body(page, "private async Task AddResolvedAsync()");

        Assert.Contains("const string action = \"SelfServiceGroups_BulkAddMembers\";", bulk, StringComparison.Ordinal);
        Assert.Contains("var summary = BulkOutcomeSummary.Of(outcomes);", bulk, StringComparison.Ordinal);
        Assert.Contains("AuditBatch(actor, actorAddress, action, group, summary.Success, errorDetail, summary.Requested, summary.Done, summary.NotDone, summary.MemberLines,", bulk, StringComparison.Ordinal);
        Assert.Contains("? summary.ErrorDetail", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("AuditBatch(actor, actorAddress, action, group, true,", bulk, StringComparison.Ordinal);
        Assert.Contains("sendAdminEmail: false", bulk, StringComparison.Ordinal);
        Assert.Equal(1, CountOf(bulk, "Email.SendAdminNotificationAsync("));

        var one = Body(page, "private async Task<BulkRowOutcome> ChangeOneAsync(");
        Assert.Contains("if (sendAdminEmail)", one, StringComparison.Ordinal);
        Assert.Contains("if (outcome.NotifyAffectedUser)", one, StringComparison.Ordinal);
        var iFlag = one.IndexOf("if (sendAdminEmail)", StringComparison.Ordinal);
        var iNotify = one.IndexOf("if (outcome.NotifyAffectedUser)", StringComparison.Ordinal);
        Assert.True(iNotify > iFlag, "The affected-user notification must follow the sendAdminEmail block.");
        var between = one[iFlag..iNotify];
        Assert.Equal(between.Count(c => c == '{'), between.Count(c => c == '}'));
    }

    [Fact]
    public void SelfService_BulkAdd_CommitsOnlyResolvedRows_AndSnapshotsFirst()
    {
        // Code view, same reason as the admin twin (prog-8 sweep); "selected." again.
        var bulk = ProgressScan.CodeView(Body(SelfServicePage(), "private async Task AddResolvedAsync()"));

        Assert.Contains("resolution?.Where(r => r.Status == BulkIdentityList.Status.Resolved && r.Match != null)", bulk, StringComparison.Ordinal);
        var iSnap = bulk.IndexOf("var group = selected;", StringComparison.Ordinal);
        var iRows = bulk.IndexOf("var rows = resolution?.Where(", StringComparison.Ordinal);
        var iAwait = bulk.IndexOf("await ", StringComparison.Ordinal);
        Assert.True(iSnap >= 0 && iRows > iSnap, "Group and rows must be snapshotted.");
        Assert.True(iAwait > iRows, "The snapshot must precede the first await in AddResolvedAsync.");
        Assert.DoesNotContain("selected.", bulk, StringComparison.Ordinal);
        Assert.DoesNotContain("selected!.", bulk, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfService_ResolvePaste_UsesTheServiceBatch_WithTheCallerSid_AndListsEveryLine()
    {
        var page = SelfServicePage();
        var body = Body(page, "private async Task ResolvePasteAsync()");

        Assert.Contains("var text = pasteText;", body, StringComparison.Ordinal);
        Assert.Contains("BulkIdentityList.Parse(text)", body, StringComparison.Ordinal);
        Assert.Contains("await GroupService.ResolveBatchAsync(callerSid, parsed.Kept)", body, StringComparison.Ordinal);
        Assert.Contains("parsed.Duplicates.Select(", body, StringComparison.Ordinal);
        Assert.Contains("parsed.OverCap.Select(", body, StringComparison.Ordinal);
        Assert.Contains("resolution = null;", Body(page, "private void ClearBulkState()"), StringComparison.Ordinal);
        // The users-only rule is stated on the bulk card too (nesting plan D1).
        Assert.Contains("Users only: a line that names a group is reported, not added.", page, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfServiceGroupService_BatchQuery_IsUserOnly_HomeDomain_AndProjectsName()
    {
        var text = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Services", "SelfServiceGroups", "SelfServiceGroupService.cs"));
        var start = text.IndexOf("internal virtual IReadOnlyList<BulkIdentityList.Candidate> QueryBatchCandidates(", StringComparison.Ordinal);
        Assert.True(start >= 0, "QueryBatchCandidates not found - tripwire is stale.");
        var end = text.IndexOf("\n    /// <summary>", start, StringComparison.Ordinal);
        Assert.True(end > start, "Could not bound QueryBatchCandidates - update the tripwire.");
        var body = text[start..end];

        // USER-only, the same filter shape and binding the single Add's ResolveUserMember uses
        // (AC9): Get-ADUser, no group clause, no -Server.
        Assert.Contains("AddCommand(\"Get-ADUser\")", body, StringComparison.Ordinal);
        Assert.Contains("BulkIdentityList.BuildBatchFilter(chunk, allowGroups: false)", body, StringComparison.Ordinal);
        Assert.DoesNotContain("AddParameter(\"Server\"", body, StringComparison.Ordinal);
        Assert.Contains("\"Name\", \"DisplayName\", \"UserPrincipalName\", \"SamAccountName\", \"mail\", \"DistinguishedName\", \"ObjectGUID\"", body, StringComparison.Ordinal);
        Assert.Contains("if (ps.HadErrors)", body, StringComparison.Ordinal);
        Assert.Contains("throw new InvalidOperationException(", body, StringComparison.Ordinal);

        // And the resolver never allows groups through the matcher.
        var resolve = text.IndexOf("public async Task<IReadOnlyList<BulkIdentityList.Resolution>> ResolveBatchAsync(", StringComparison.Ordinal);
        Assert.True(resolve >= 0);
        var resolveBody = text[resolve..start];
        Assert.Contains("BulkIdentityList.Match(kept, candidates, allowGroups: false)", resolveBody, StringComparison.Ordinal);
        Assert.DoesNotContain("allowGroups: true", resolveBody, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupManagementService_BatchQuery_IsForestWide_ClassAgnostic_AndProjectsName()
    {
        var text = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Services", "GroupManagementService.cs"));
        var start = text.IndexOf("internal virtual IReadOnlyList<BulkIdentityList.Candidate> QueryBatchCandidates(", StringComparison.Ordinal);
        Assert.True(start >= 0, "QueryBatchCandidates not found - tripwire is stale.");
        var end = text.IndexOf("\n    // --- Helpers ---", start, StringComparison.Ordinal);
        Assert.True(end > start, "Could not bound QueryBatchCandidates - update the tripwire.");
        var body = text[start..end];

        Assert.Contains("BulkIdentityList.BuildBatchFilter(chunk, allowGroups: true)", body, StringComparison.Ordinal);
        Assert.Contains("ResolveSearchGlobalCatalog(ps, credential)", body, StringComparison.Ordinal);
        Assert.Contains("AddCommand(\"Get-ADObject\")", body, StringComparison.Ordinal);
        // gba-3: Name is projected so a group found by name matches back to its line.
        Assert.Contains("\"Name\", \"DisplayName\", \"UserPrincipalName\", \"SamAccountName\", \"mail\", \"DistinguishedName\", \"ObjectGUID\"", body, StringComparison.Ordinal);
        Assert.Contains("Name: o.Properties[\"Name\"]?.Value?.ToString()", body, StringComparison.Ordinal);
        // A partially errored query fails the whole batch closed.
        Assert.Contains("if (ps.HadErrors)", body, StringComparison.Ordinal);
        Assert.Contains("throw new InvalidOperationException(", body, StringComparison.Ordinal);
    }
}
