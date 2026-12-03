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
        // that issues it: the store call is inside the send's own argument list - in the callback it is handed, its last
        // argument - and nowhere else in the handler. A call placed after a completed send is outside that list.
        const string sendCall = "AuthorizationRecheck.SendAsync(";
        var send = body.IndexOf(sendCall + "JobControlAuthority(", StringComparison.Ordinal);
        Assert.True(send > check, $"{mutation} is not made through the shared send.");
        var open = send + sendCall.Length - 1;
        var close = MatchingParenthesis(body, open);
        var callback = body.IndexOf("() =>", open, StringComparison.Ordinal);
        Assert.True(callback > open && callback < close, "The shared send is handed no callback.");
        Assert.True(acts > callback && acts < close, $"{mutation} is not inside the callback the shared send is handed.");
        Assert.Equal(acts, body.LastIndexOf(mutation, StringComparison.Ordinal));
        Assert.DoesNotContain("await ", body[callback..close], StringComparison.Ordinal);
    }

    // The position of the parenthesis that closes the one at open: the end of a call's argument list.
    private static int MatchingParenthesis(string code, int open)
    {
        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            if (code[i] == '(')
                depth++;
            else if (code[i] == ')' && --depth == 0)
                return i;
        }
        Assert.Fail("The shared send's argument list is not closed - this guard is stale.");
        return -1;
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
        // The record names the account the ask read, not the page-load account, and carries that account's address.
        Assert.Contains("var actor = ask.AccountRead ?? \"Unknown\";", helper, StringComparison.Ordinal);
        Assert.Contains("var address = ClientInfo.AuditAddressFor(ask.AccountRead);", helper, StringComparison.Ordinal);
        Assert.Contains("Refused(action, job, ask.Refusal, actor, address);", helper, StringComparison.Ordinal);
        Assert.Contains("WriteAudit(action, job, success: false, refusal.Recorded, refusal: refusal, actor: actor, address: address);",
            Handler("private void Refused("), StringComparison.Ordinal);
    }
}
