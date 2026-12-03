namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Audit finding A29: Admin Bulk Jobs decided authorization once, in
/// <c>OnInitializedAsync</c>, and a Blazor circuit outlives that decision. Revoke an
/// operator's access and their already-open tab kept working - including cancelling and
/// deleting <b>other modules'</b> jobs, which is the reach that makes this page fail-closed in
/// the first place.
/// </summary>
/// <remarks>
/// Source scans, and that is a real limit rather than a formality. This page has no test
/// harness - the reflection harness that drives a live component exists only for Comms-10k -
/// so nothing here proves a revoked operator is actually refused at runtime. What these pin is
/// the ordering the fix depends on: no mutating call reaches the service before the
/// authorization re-check.
///
/// Review of aud-a31 showed scans of this kind passing against deliberately broken code, so
/// these check the ORDER of specific calls inside each handler rather than the mere presence
/// of a string anywhere in the file.
/// </remarks>
public class AdminBulkJobsRevocationTests
{
    private static string PageCode() =>
        RazorSyntax.CommentsBlanked(File.ReadAllText(
            AuditCategoryFilingTests.FindRepoFile("Components", "Pages", "AdminBulkJobs.razor")));

    private static string Handler(string signature)
    {
        var code = PageCode();
        var start = code.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start > 0, $"{signature} not found - this guard is stale.");

        // Bounded by the next member declaration at the same indent.
        var end = code.IndexOf("\n    private ", start + 1, StringComparison.Ordinal);
        Assert.True(end > start, $"Could not bound {signature} - this guard is stale.");

        return code[start..end];
    }

    [Theory]
    [InlineData("private async Task CancelJobCore(BulkJob job)", "BulkJobs.CancelJob(")] // sweep item 42: the handler behind the busy guard
    [InlineData("private async Task RemoveJobCore(BulkJob job)", "BulkJobs.DeleteJob(")] // sweep item 42: the handler behind the busy guard
    public void NoJobIsTouchedBeforeAccessIsRecheckedAtTheMoment(string signature, string mutation)
    {
        var body = Handler(signature);

        var check = body.IndexOf("await StillAuthorized(", StringComparison.Ordinal);
        Assert.True(check > 0, "The handler must re-check access before acting.");

        var acts = body.IndexOf(mutation, StringComparison.Ordinal);
        Assert.True(acts > check,
            $"{mutation} runs before the access re-check, so a revoked operator still reaches it.");

        // The check is worthless if it does not stop the handler.
        var bail = body.IndexOf("return;", check, StringComparison.Ordinal);
        Assert.True(bail > check && bail < acts,
            "The re-check must return out of the handler, not merely be evaluated.");

        // And the store's write is made inside the shared send, which asks again and claims the write on the continuation
        // that issues it: nothing is awaited between that send and the store call.
        var send = body.IndexOf("AuthorizationRecheck.SendAsync(JobControlAuthority(", StringComparison.Ordinal);
        Assert.True(send > check && send < acts, $"{mutation} is not made through the shared send.");
        Assert.DoesNotContain("await ", body[(send + 1)..acts], StringComparison.Ordinal);
    }

    [Fact]
    public void TheRecheckAsksThePagesOwnPolicyThroughTheSharedPermissionAndFailsClosed()
    {
        var helper = Handler("private async Task<JobControlAsk?> StillAuthorized(");

        Assert.Contains("new WritePermission(AuthStateProvider, AuthorizationService, Revocation, Logger,", helper, StringComparison.Ordinal);
        Assert.Contains(".Requiring(\"AdminBulkJobs\", AuthorizationDenied)", helper, StringComparison.Ordinal);
        Assert.Contains("await permission.AskOperatorAsync()", helper, StringComparison.Ordinal);
        Assert.Contains("return null;", helper, StringComparison.Ordinal);

        // A refusal that leaves no record looks exactly like a bug to whoever investigates it. kd-26: and one that names no
        // reason reads like a cancel that found the job finished, which is Failed too.
        Assert.Contains("Refused(action, job, ask.Refusal);", helper, StringComparison.Ordinal);
        Assert.Contains("WriteAudit(action, job, success: false, refusal.Recorded, refusal: refusal, actor: actor);",
            Handler("private void Refused("), StringComparison.Ordinal);
    }
}
