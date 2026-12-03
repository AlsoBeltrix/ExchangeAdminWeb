using System.Reflection;
using System.Security.Claims;
using ExchangeAdminWeb.Authorization;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.AspNetCore.Components.Rendering;
using Page = ExchangeAdminWeb.Components.Pages.Comms10k;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Comms-10k's writes of the job store - a replace's enqueue and a job's cancel and removal - asked through the shared
/// permission when the click starts and asked again at the write, with the circuit's revocation mark read once more and
/// the write claimed on the continuation that issues it (<see cref="AuthorizationRecheck.SendAsync{T}"/>). A permission
/// withdrawn after the click's first ask, a circuit marked revoked then, or a store that can no longer be read queues and
/// changes nothing, is shown on the page and is recorded by what refused.
/// </summary>
/// <remarks>
/// The compiled page's handlers over the application's own policies on real section-access and enablement stores, a
/// real job store with no runner, and the audit file read back. Nothing here reaches a directory, a vault or the network.
/// </remarks>
public sealed partial class Comms10kRefusalTests
{
    private const string RecheckOwner = "EXAMPLE\\operator";

    // ---- the replace's enqueue ----

    [Fact]
    public async Task RecheckAPermissionWithdrawnAfterTheSubmissionsFirstAsk_QueuesNothing_AndIsRecordedAsFoundAtTheRecheck()
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        await RecheckSubmit(stores, stores.RemoveAccess, out var fixture, out var page, out var repository);
        using (fixture)
            RecheckAssertSubmissionRefused(fixture, page, repository, "Authorization denied.", WriteRefusal.AuthorizationStep);
    }

    [Fact]
    public async Task RecheckACircuitMarkedRevokedAfterTheSubmissionsFirstAsk_QueuesNothing()
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        Fixture? made = null;
        await RecheckSubmit(stores, () => made!.Revocation.TryRevoke(CircuitRevocationReason.MembershipChanged),
            out var fixture, out var page, out var repository, f => made = f);
        using (fixture)
            RecheckAssertSubmissionRefused(fixture, page, repository, "Authorization denied.", WriteRefusal.AuthorizationStep);
    }

    [Fact]
    public async Task RecheckAStoreThatCannotBeReadAtTheEnqueue_QueuesNothing_AndSaysItCouldNotBeRechecked()
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        await RecheckSubmit(stores, () => stores.BreakStore(enablement: false), out var fixture, out var page, out var repository);
        using (fixture)
        {
            RecheckAssertSubmissionRefused(fixture, page, repository, AuthorizationRecheck.UnreadableNothingWritten, WriteRefusal.AuthorizationStep);
            Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, C5Field<string>(page, "jobsLoadError"));
        }
    }

    // The policy passes, and the section grant the snapshot reads holds none of the operator's groups - the grant taken
    // away between the two reads: the runner would refuse every stage, so nothing is queued, as a denial.
    [Fact]
    public async Task RecheckASnapshotHoldingNoneOfTheOperatorsGroups_QueuesNothing_AndIsADenial()
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        Fixture? made = null;
        await RecheckSubmit(stores, () => C2Groups(made!, [C2OtherSid]), out var fixture, out var page, out var repository, f => made = f);
        using (fixture)
            RecheckAssertSubmissionRefused(fixture, page, repository, "Authorization denied.", WriteRefusal.AuthorizationStep);
    }

    [Fact]
    public async Task RecheckASubmissionWhosePermissionHolds_IsQueued_AsTheAccountTheAskRead()
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        await RecheckSubmit(stores, null, out var fixture, out var page, out var repository);
        using (fixture)
        {
            var job = Assert.Single(repository.GetActive());
            Assert.Equal(RecheckOwner, job.SubmittedBy);
            var snapshot = Assert.IsType<JobAuthorizationSnapshot>(JobAuthorizationSnapshot.FromJson(job.AuthSnapshotJson));
            Assert.Equal([C5GroupSid], snapshot.AuthorizedGroups);
            Assert.Contains("Submitted.", RecheckRenderText(page), StringComparison.Ordinal);
            Assert.Empty(fixture.C2Audits("Comms10k_Replace"));
        }
    }

    // ---- a job's cancel and removal ----

    public static TheoryData<string> RecheckControls() => new() { "CancelOwnedJob", "RemoveOwnedJob" };

    [Theory]
    [MemberData(nameof(RecheckControls))]
    public async Task RecheckAPermissionWithdrawnAfterTheControlsFirstAsk_ChangesNothing_AndIsRecordedAsFoundAtTheRecheck(string control)
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = await RecheckControl(fixture, progress, stores, control, stores.RemoveAccess);

        RecheckAssertUntouched(repository, control);
        RecheckAssertControlRefused(fixture, page, control, "Authorization denied.", "Job unavailable or this action is no longer allowed.");
        Assert.Contains("Access to your Comms-10k jobs was denied.", RecheckRenderText(page), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(RecheckControls))]
    public async Task RecheckACircuitMarkedRevokedAfterTheControlsFirstAsk_ChangesNothing(string control)
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = await RecheckControl(fixture, progress, stores, control,
            () => fixture.Revocation.TryRevoke(CircuitRevocationReason.MembershipChanged));

        RecheckAssertUntouched(repository, control);
        RecheckAssertControlRefused(fixture, page, control, "Authorization denied.", "Job unavailable or this action is no longer allowed.");
    }

    [Theory]
    [MemberData(nameof(RecheckControls))]
    public async Task RecheckAStoreThatCannotBeReadAtTheControlsWrite_ChangesNothing_AndSaysItCouldNotBeRechecked(string control)
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = await RecheckControl(fixture, progress, stores, control, () => stores.BreakStore(enablement: false));

        RecheckAssertUntouched(repository, control);
        RecheckAssertControlRefused(fixture, page, control, AuthorizationRecheck.UnreadableNothingWritten, AuthorizationRecheck.UnreadableNothingWritten);
        Assert.DoesNotContain("was denied", RecheckRenderText(page), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(RecheckControls))]
    public async Task RecheckAControlWhosePermissionHolds_IsDone_AndItsRowNamesTheAccountTheAskRead(string control)
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (_, repository) = await RecheckControl(fixture, progress, stores, control, null, pageLoadName: "OTHER\\page-load");

        if (control == "RemoveOwnedJob")
            Assert.Null(repository.Get("recheck-finished"));
        else
            Assert.True(repository.IsCancelRequested("recheck-active") || repository.Get("recheck-active")!.Status == BulkJobStatus.Cancelled);
        var row = Assert.Single(fixture.C5ControlAudits());
        Assert.Equal("Success", row.GetProperty("result").GetString());
        Assert.Equal(RecheckOwner, row.GetProperty("Actor").GetString());
        Assert.False(row.TryGetProperty("refusedAt", out _));
    }

    // ---- a refusal at the click's first ask, the page loaded under another account ----

    // The submission's first ask refuses the account that clicked: its row and its mail name that account, not the one that
    // opened the page.
    [Fact]
    public async Task ASubmissionRefusedAtItsFirstAsk_IsRecordedAndMailedUnderTheAccountTheAskRead()
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        stores.RemoveAccess();
        await RecheckSubmit(stores, null, out var fixture, out var page, out var repository);
        using (fixture)
        {
            Assert.Empty(repository.GetActive());
            Assert.Equal("Authorization denied.", C5Field<Comms10kUpdateResult>(page, "result").Message);
            fixture.AssertAudit("Authorization denied.", Comms10kOutcome.RefusedBeforeAnyChange, actor: "operator");
            fixture.AssertNotification("Authorization denied.", Comms10kOutcome.RefusedBeforeAnyChange, actor: RecheckOwner);
        }
    }

    // A job control's first ask refuses the account that clicked: its row names that account, not the one that opened the page.
    [Theory]
    [MemberData(nameof(RecheckControls))]
    public async Task AControlRefusedAtItsFirstAsk_IsRecordedUnderTheAccountTheAskRead(string control)
    {
        using var stores = new JobAuthorizationStores("Comms10k", "Comms10k");
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (_, repository) = await RecheckControl(fixture, progress, stores, control, null,
            pageLoadName: "OTHER\\page-load", beforeTheClick: stores.RemoveAccess);

        RecheckAssertUntouched(repository, control);
        var row = Assert.Single(fixture.C5ControlAudits());
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(RecheckOwner, row.GetProperty("Actor").GetString());
        RefusalRowConventionTests.AssertRefusalShape(row, WriteRefusal.AuthorizationStep, foundAtRecheck: false);
    }

    // The enqueue and each job-store write are made inside the shared send, with nothing awaited between it and the call.
    [Theory]
    [InlineData("BulkJobs.Enqueue(job!)", "a Comms-10k replace submission")]
    [InlineData("BulkJobs.DeleteOwnedJob(", "a Comms-10k job removal")]
    [InlineData("BulkJobs.CancelOwnedJob(", "a Comms-10k job cancel")]
    public void RecheckEveryJobStoreWriteIsMadeInsideTheSharedSend(string write, string named)
    {
        var source = File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "Comms10k.razor"));
        var at = source.IndexOf(write, StringComparison.Ordinal);
        Assert.True(at > 0, $"{write} not found");
        Assert.Equal(at, source.LastIndexOf(write, StringComparison.Ordinal));
        var send = source.LastIndexOf("AuthorizationRecheck.SendAsync(", at, StringComparison.Ordinal);
        Assert.True(send > 0 && source.IndexOf(named, send, StringComparison.Ordinal) is var name && name > send && name < at,
            $"{write} is not made through the shared send");
        Assert.DoesNotContain("await ", source[(send + "AuthorizationRecheck.SendAsync(".Length)..at], StringComparison.Ordinal);
        // Inside it, not merely after it: the write lies within the send call's own parentheses - its callback - and not
        // on a line that follows a send that has already returned.
        Assert.True(at < ClosingParenthesis(source, send + "AuthorizationRecheck.SendAsync".Length),
            $"{write} follows the shared send instead of being made inside its callback");
    }

    // The index of the parenthesis that closes the one at `open`, counting nested parentheses and skipping string literals.
    private static int ClosingParenthesis(string source, int open)
    {
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '"')
            {
                i = source.IndexOf('"', i + 1);
                continue;
            }

            if (source[i] == '(')
                depth++;
            else if (source[i] == ')' && --depth == 0)
                return i;
        }

        throw new InvalidOperationException("The shared send's call is not closed.");
    }

    // ---- the harness ----

    // A replace submitted on the page over the stores' own policies, with `afterTheFirstAsk` run as the enqueue's ask begins.
    // The operator holds the stores' group, which the policy needs, and the fixture's, which the snapshot captures.
    private static Task RecheckSubmit(JobAuthorizationStores stores, Action? afterTheFirstAsk,
        out Fixture fixture, out Page page, out BulkJobRepository repository, Action<Fixture>? made = null)
    {
        fixture = new Fixture();
        made?.Invoke(fixture);
        var progress = new ActivityProgressService();
        (page, repository) = C5Page(fixture, progress);
        SetField(page, "currentUser", "OTHER\\page-load");
        SetPageProperty(page, "AuthStateProvider", C5Authentication(RecheckOperator()));
        SetPageProperty(page, "AuthorizationService", new AfterTheFirstAsk(stores.Policies(), afterTheFirstAsk ?? (() => { })));
        SetField(page, "resolveResult", CompleteResolution());
        SetField(page, "confirmation", new Comms10kConfirmation([Address], "members.csv", "INC123", CompleteResolution().ResolvedMembers));
        return InvokeReplace(page).WaitAsync(TimeSpan.FromSeconds(60));
    }

    private static async Task<(Page Page, BulkJobRepository Repository)> RecheckControl(Fixture fixture, IActivityProgress progress,
        JobAuthorizationStores stores, string control, Action? afterTheFirstAsk, string pageLoadName = RecheckOwner, Action? beforeTheClick = null)
    {
        var (page, repository) = C5Page(fixture, progress);
        repository.Insert(C5Job("recheck-active"));
        repository.Insert(C5Job("recheck-finished", BulkJobStatus.Completed));
        SetPageProperty(page, "AuthStateProvider", C5Authentication(RecheckOperator()));
        SetPageProperty(page, "AuthorizationService", stores.Policies());
        await InvokePage(page, "RefreshOwnedJobs");
        Assert.Equal(2, C5Field<IReadOnlyList<BulkJob>>(page, "activeOwnedJobs").Count + C5Field<IReadOnlyList<BulkJob>>(page, "finishedOwnedJobs").Count);
        SetField(page, "currentUser", pageLoadName);
        SetPageProperty(page, "AuthorizationService", new AfterTheFirstAsk(stores.Policies(), afterTheFirstAsk ?? (() => { })));
        beforeTheClick?.Invoke();
        await C5Invoke(page, control, control == "CancelOwnedJob" ? "recheck-active" : "recheck-finished").WaitAsync(TimeSpan.FromSeconds(60));
        return (page, repository);
    }

    private static ClaimsPrincipal RecheckOperator() => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, RecheckOwner), new Claim(ClaimTypes.PrimarySid, C5AccountSid),
            new Claim(ClaimTypes.GroupSid, JobAuthorizationStores.GroupSid), new Claim(ClaimTypes.GroupSid, C5GroupSid)], "test"));

    private static void RecheckAssertSubmissionRefused(Fixture fixture, Page page, BulkJobRepository repository, string shown, string refusedAt)
    {
        Assert.Empty(repository.GetActive());
        Assert.Equal(shown, C5Field<Comms10kUpdateResult>(page, "result").Message);
        Assert.Contains(shown, RecheckRenderText(page), StringComparison.Ordinal);
        Assert.Null(C5Field<string?>(page, "submittedNotice"));
        // The row names the account the submission's first ask read, not the page-load name.
        fixture.AssertAudit(shown, Comms10kOutcome.RefusedBeforeAnyChange, actor: "operator");
        RefusalRowConventionTests.AssertRefusalShape(Assert.Single(fixture.C2Audits("Comms10k_Replace")), refusedAt, foundAtRecheck: true);
    }

    private static void RecheckAssertUntouched(BulkJobRepository repository, string control)
    {
        if (control == "RemoveOwnedJob")
            Assert.NotNull(repository.Get("recheck-finished"));
        else
        {
            Assert.Equal(BulkJobStatus.Queued, repository.Get("recheck-active")!.Status);
            Assert.False(repository.IsCancelRequested("recheck-active"));
        }
    }

    private static void RecheckAssertControlRefused(Fixture fixture, Page page, string control, string recorded, string shown)
    {
        Assert.False(C5Field<bool>(page, "jobsActionSucceeded"));
        Assert.False(C5Field<bool>(page, "jobsAllowed"));
        Assert.Contains(shown, RecheckRenderText(page), StringComparison.Ordinal);
        var row = Assert.Single(fixture.C5ControlAudits());
        Assert.Equal(control == "RemoveOwnedJob" ? "Comms10k_DeleteJob" : "Comms10k_CancelJob", row.GetProperty("action").GetString());
        Assert.Equal("Failed", row.GetProperty("result").GetString());
        Assert.Equal(recorded, row.GetProperty("error").GetString());
        Assert.Equal(RecheckOwner, row.GetProperty("Actor").GetString());
        RefusalRowConventionTests.AssertRefusalShape(row, WriteRefusal.AuthorizationStep, foundAtRecheck: true);
    }

#pragma warning disable BL0006 // the render tree is read as the renderer reads it
    private static string RecheckRenderText(Page page)
    {
        using var builder = new RenderTreeBuilder();
        typeof(Page).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [builder]);
        (typeof(RenderTreeBuilder).GetMethod("AssertTreeIsValid", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RenderTreeBuilder.AssertTreeIsValid not found - this test is stale"))
            .Invoke(builder, [page]);
        var frames = builder.GetFrames();
        return string.Join(" ", frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch
        {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => "",
        }));
    }
#pragma warning restore BL0006
}
