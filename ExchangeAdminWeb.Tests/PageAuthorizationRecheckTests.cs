using System.Text.RegularExpressions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Source-level guards for the Constitution rule "every mutating operation must
/// re-check authorization immediately before the write". They parse the page
/// sources (same approach as ModuleCatalogTests.RoutesHaveMatchingPagesAndPolicies)
/// and fail if a known mutating handler loses its pre-write re-check or moves it:
/// they pin where the check stands, which is a fact about the source. What the
/// check does when a permission is withdrawn is executed, by driving the compiled
/// handlers with their services stood in - the RecheckBeforeWriteTests classes,
/// AttributeEditorPageSaveAuditTests and EventLogUndoRefusalTests.
/// </summary>
public class PageAuthorizationRecheckTests
{
    [Theory]
    [InlineData("MailboxPermissions.razor", "SubmitSingle", "await permission.AskOperatorAsync()")]
    [InlineData("MailboxPermissions.razor", "ProcessBulk", "await permission.AskOperatorAsync()")]
    [InlineData("MailboxPermissions.razor", "ExecuteOnPrem", "await permission.AskOperatorAsync()")]
    [InlineData("CalendarPermissions.razor", "SubmitSingle", "await permission.AskOperatorAsync()")]
    [InlineData("CalendarPermissions.razor", "ProcessBulk", "await permission.AskOperatorAsync()")]
    [InlineData("CalendarPermissions.razor", "ExecuteOnPrem", "await permission.AskOperatorAsync()")]
    public void MutatingHandler_RechecksAuthorizationBeforeWrite(string page, string handler, string ask)
    {
        var body = GetMethodBody(page, handler);
        Assert.Contains(ask, body);
    }

    [Fact]
    public void AdminEventLog_ExecuteUndo_RechecksBothPoliciesBeforeWrite()
    {
        var body = GetMethodBody("AdminEventLog.razor", "ExecuteUndo");
        Assert.Contains(".Requiring(\"EventLog\", notAuthorized)", body);
        Assert.Contains(".Requiring(\"UndoAuditedActions\", notAuthorized)", body);

        // What the undo needs is asked before the module is called and handed to the module, which asks all of it
        // again as the last thing awaited before it writes (EventLogUndoRefusalTests runs both).
        var code = ProgressScan.CodeView(body);
        var firstAsk = code.IndexOf("await permission.AskOperatorAsync()", StringComparison.Ordinal);
        var handedOn = code.IndexOf("handler.ExecuteUndoAsync(", StringComparison.Ordinal);
        Assert.True(firstAsk >= 0 && handedOn > firstAsk, "ExecuteUndo no longer asks its re-check before it calls the module");
        Assert.Matches(new Regex(@"handler\.ExecuteUndoAsync\([^;]*\bpermission\)\s*;", RegexOptions.Singleline), code);

        // Its answer is used, not discarded: a refusal ends the handler before the module is called, and the answer
        // names the operator - read afresh - the module is called for.
        // The account it read and that account's address are taken from it first, for every record after it.
        Assert.Matches(new Regex(@"var allowed = await permission\.AskOperatorAsync\(\);\s*actor = allowed\.AccountRead \?\? [^;]*;\s*actorAddress = ClientInfo\.AuditAddressFor\(allowed\.AccountRead\);\s*if \(!allowed\.Granted\)\s*\{[^}]*\breturn;", RegexOptions.Singleline), code);
        Assert.Contains("var undoingOperator = allowed.Operator;", code);
    }

    [Fact]
    public void ModuleConfig_SaveAllowlist_WritesOnlyThroughTheRecheckingSave()
    {
        // The corrupt-config fail-closed rule: a corrupt allowlist store must not be overwritten
        // from the UI. The disabled buttons are UI only; the authoritative gate is a re-check
        // immediately before the write. Since aud-a28f that re-check is the first step of
        // ADAttributeEditorService.SaveAllowlistAndAudit, which reads the store fresh (never the
        // cached GetAllowlist) and refuses before it writes, so this guard now fails if the page
        // writes the allowlist any other way - a plain SaveAllowlist, removed in aud-a28l, would
        // skip the re-check and the audit both. The behavioural proof that the re-check catches
        // corruption a cached list would miss is
        // ADAttributeEditorServiceTests.SaveAllowlistAndAudit_StoreCorruptedBehindAValidCache_IsRefusedAndNotOverwritten.
        var body = ProgressScan.CodeView(GetMethodBody("ModuleConfig.razor", "SaveAllowlistAsync"));

        Assert.Contains("AttrEditorService.SaveAllowlistAndAudit(", body, StringComparison.Ordinal);
        Assert.DoesNotContain("AttrEditorService.SaveAllowlist(", body, StringComparison.Ordinal);
    }

    // ---- The re-check is the last thing awaited before the write ----------------------------
    //
    // A tripwire for the order only: the handler asks the operator's permission again after its
    // protected-principal check, and awaits nothing else between that ask and the write call. Moving
    // the ask back above the protection check fails here. What a withdrawn permission then does is
    // executed in each module's own tests (BlockedSendersRecheckBeforeWriteTests and its siblings).

    [Theory]
    [InlineData("BlockedSenders.razor", "ConfirmUnblock",
        "await authority.AskAsync()", "ProtectionGate.EvaluateAsync(", "BlockedSenderSvc.UnblockSenderAsync(")]
    [InlineData("MfaReset.razor", "ExecuteReset",
        "await authority.AskAsync()", "ProtectedPrincipalServicing.ForCloudUserAsync(", "MfaService.ResetAllMethodsAsync(")]
    [InlineData("RiskyUsers.razor", "ExecuteActionAsync",
        "await authority.AskAsync()", "ProtectedPrincipalServicing.ForCloudUserAsync(", "RiskyUsersService.ApplyActionAsync(")]
    [InlineData("IntuneDevices.razor", "ExecuteActionAsync",
        "await authority.AskAsync()", "ProtectedPrincipalServicing.ForCloudUserAsync(", "PerformActionAsync(action")]
    [InlineData("OutOfOffice.razor", "SetOof",
        "await authority.AskAsync()", "Validator.ValidateTargetMailboxAsync(", "OofService.SetOutOfOfficeAsync(")]
    public void WriteHandler_AsksThePermissionAgainAfterTheProtectionCheck_AndAwaitsNothingElseBeforeTheWrite(
        string page, string handler, string recheck, string protectionCheck, string write)
    {
        var code = ProgressScan.CodeView(GetMethodBody(page, handler));

        var protectionAt = code.IndexOf(protectionCheck, StringComparison.Ordinal);
        Assert.True(protectionAt >= 0, $"{page} {handler}: the protected-principal check ({protectionCheck}) was not found");
        var writeAt = code.IndexOf(write, StringComparison.Ordinal);
        Assert.True(writeAt > protectionAt, $"{page} {handler}: the write ({write}) was not found after the protected-principal check");

        var recheckAt = code.LastIndexOf(recheck, writeAt, StringComparison.Ordinal);
        Assert.True(recheckAt > protectionAt,
            $"{page} {handler}: the permission is not asked again ({recheck}) between the protected-principal check and the write, "
            + "so an operator who lost it while that check ran still writes");

        // The write's own await is the only one left between the ask and the write call.
        var between = code[(recheckAt + recheck.Length)..writeAt];
        Assert.True(Regex.Matches(between, @"\bawait\b").Count == 1 && between.TrimEnd().EndsWith("await", StringComparison.Ordinal),
            $"{page} {handler}: something else is awaited between the permission re-check and the write");
    }

    // ---- What the write is allowed on is stated once, and all of it is what is asked ---------
    //
    // The order above says where the ask stands. This says what it is: the handler states what its
    // write is allowed on once, as a permission over its own circuit - authentication state,
    // authorization service, revocation mark - naming its own write policy; what the protected-principal
    // check finds of the target joins it; the handler ends on a refusal of that authority; and the
    // service is handed the same authority to ask last. A policy asked on its own, another policy, or
    // an authority that leaves the target out fails here - and, executed, in each module's
    // RecheckBeforeWriteTests.

    [Theory]
    [InlineData("BlockedSenders.razor", "ConfirmUnblock", "\"an unblock\"", "\"BlockedSendersUnblock\"",
        "authority = permission.ForTarget(gate.Protection ?? throw new InvalidOperationException(",
        "BlockedSenderSvc.UnblockSenderAsync(address, unblockReason, authority,")]
    [InlineData("MfaReset.razor", "ExecuteReset", "\"an MFA reset\"", "\"MfaReset\"",
        "authority = permission.ForTarget(protection.ForRecheck(Servicers, ServicerModuleId, protectedRefused));",
        "MfaService.ResetAllMethodsAsync(upn, authority);")]
    [InlineData("RiskyUsers.razor", "ExecuteActionAsync", "\"a risk remediation\"", "\"RiskyUsersRemediate\"",
        "authority = permission.ForTarget(protection.ForRecheck(Servicers, ServicerModuleId, protectedRefused));",
        "RiskyUsersService.ApplyActionAsync(userId, action, authority);")]
    [InlineData("IntuneDevices.razor", "ExecuteActionAsync", "\"an Intune device action\"", "policy",
        "primaryUser = protection.ForRecheck(Servicers, ServicerModuleId, protectedRefused);",
        "PerformActionAsync(action, deviceId, wipeOptions, entraDeviceId, authority);")]
    [InlineData("OutOfOffice.razor", "SetOof", "\"an auto-reply write\"", "\"OutOfOffice\"",
        "var authority = permission.ForTarget(protectedValidation.ForRecheck(Servicers, ServicerModuleId,",
        "OofService.SetOutOfOfficeAsync(request, protectedValidation.Mailbox, location, authority);")]
    public void WriteHandler_StatesWhatItsWriteIsAllowedOnOnce_AsksAllOfIt_AndHandsThatAuthorityToItsService(
        string page, string handler, string write, string policy, string target, string handedOn)
    {
        var body = Prose(GetMethodBody(page, handler));

        // Stated once, over the page's own circuit, with the handler's own write policy.
        Assert.Contains(
            $"var permission = new WritePermission(AuthStateProvider, AuthorizationService, Revocation, Logger, {write}) .Requiring({policy},",
            body);
        Assert.Single(Regex.Matches(body, @"new WritePermission\("));
        if (policy == "policy")
            Assert.Contains("var policy = PolicyFor(action);", body);

        // The authority is that permission for what the protected-principal check found of the target, never for less.
        Assert.Contains(target, body);
        Assert.Single(Regex.Matches(body, @"permission\.ForTarget\("));
        if (page == "IntuneDevices.razor")
        {
            Assert.Contains("var authority = permission.ForTarget(primaryUser);", body);
            Assert.Contains("primaryUser = TargetProtection.NotAPrincipal(\"the device has no primary user\");", body);
        }

        Assert.DoesNotContain("TargetProtection.NotProtected", body);

        // A refusal of the ask before the service is called ends the handler, and the service is handed the same authority.
        Assert.Matches(new Regex(@"if \(await authority\.AskAsync\(\) is \{ \} (\w+)\) \{ [^{}]*\b\1\b[^{}]* return; \}"), body);
        Assert.Contains(handedOn, body);
    }

    [Fact]
    public void BlockedSenders_ConfirmUnblock_RecordsTheServicesRefusalAsARefusal_AndEndsThere()
    {
        // The service asks with its connection held; what it refuses must not fall through to the outcome audit and the
        // administrator notification as a failed unblock.
        var body = Prose(GetMethodBody("BlockedSenders.razor", "ConfirmUnblock"));

        Assert.Matches(
            new Regex(@"catch \(BlockedSenderUnblockRefusedException ex\) \{ (// [^{}]*? )?scope\.Complete\(false, ex\.Refusal\.Message\); refusePermission\(ex\.Refusal\); return; \}"),
            body);
        // The service's refusal goes through the same recorder as the page's own refusals (whose first ask also names the
        // account it read).
        Assert.Contains("refusePermission = refusal => RefusePermission(refusal);", body);
    }

    [Fact]
    public void NoServiceAsksAPermissionOnItsOwn_OnlyAnAuthorityThatAccountsForTheTarget()
    {
        // A permission's own ask is the page's, made before the target is known. What authorizes a write is the
        // authority, which cannot be made without saying what the protected-principal check found.
        var services = Path.Combine(GetPagesDirectory(), "..", "..", "Services");
        var asking = Directory.EnumerateFiles(services, "*.cs", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) != "AuthorizationRecheck.cs")
            .Where(file => File.ReadAllText(file).Contains("AskOperatorAsync(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();

        Assert.Empty(asking);
    }

    // A page whose service makes the protected-principal check itself states what the write needs of its operator,
    // asks it once through the shared ask, and hands that same permission on: the service adds its own to it,
    // accounts for the target and asks all of it last. The page asks on its own nowhere.
    [Theory]
    [InlineData("ADAttributeEditor.razor", "ConfirmSave", "\"an attribute write\"",
        ".Requiring(\"ADAttributeEditor\", \"Authorization denied.\");",
        "var result = await EditorService.SaveAsync(target, proposedValues, actor, actorAddress, ticket, actingUser: editingOperator, permission, maxLevel: saveMaxLevel);")]
    [InlineData("AdminEventLog.razor", "ExecuteUndo", "\"an undo\"",
        ".Requiring(\"EventLog\", notAuthorized) .Requiring(\"UndoAuditedActions\", notAuthorized);",
        "var result = await handler.ExecuteUndoAsync( fields, actor, actorAddress, ticket, undoingOperator, permission);")]
    public void WriteHandlerWhoseServiceChecksTheTarget_StatesWhatItsWriteNeedsOnce_AsksItThroughTheSharedAsk_AndHandsItOn(
        string page, string handler, string write, string requiring, string handedOn)
    {
        var body = Prose(GetMethodBody(page, handler));

        Assert.Contains(
            $"var permission = new WritePermission(AuthStateProvider, AuthorizationService, Revocation, Logger, {write}) {requiring}",
            body);
        Assert.Single(Regex.Matches(body, Regex.Escape("new WritePermission(")));
        Assert.Contains("await permission.AskOperatorAsync();", body);
        Assert.Contains(handedOn, body);

        // No ask of its own beside it: the handler reads the authentication state only for a name to record, and
        // asks no policy the permission states.
        Assert.DoesNotContain("AuthorizeAsync(authState.User", body);
        Assert.DoesNotContain("AuthorizeAsync(undoState.User", body);
    }

    private static string Prose(string source) => Regex.Replace(source, @"\s+", " ");

    // ---- Protected-principal target gate ---------------------------------------------------
    //
    // Distinct from the authorization re-check above, and the distinction is the whole point:
    // re-authorization asks "may this OPERATOR act", the protection gate asks "may this TARGET be
    // acted upon". Blocked Senders had the first and not the second - it re-checked the operator,
    // audited the outcome, and mutated a protected principal's mail-flow state without ever
    // looking at the target (docs/ProtectedPrincipalGapFix-Plan.md GAP A).

    [Fact]
    public void BlockedSenders_ConfirmUnblock_ChecksTheTargetBeforeTheWrite()
    {
        // PLACEMENT ONLY. What the gate DECIDES is proven behaviourally in
        // BlockedSenderProtectionGateTests; this asserts only that the handler still calls it, on
        // the address, before the write. An earlier version of this file also tried to prove the
        // denial branch by string-matching, which review rightly called a tripwire rather than a
        // proof - it would pass with the result discarded. That job now belongs to the service
        // tests, and this one keeps the narrow wiring guarantee they cannot see.
        var body = GetMethodBody("BlockedSenders.razor", "ConfirmUnblock");

        var gate = body.IndexOf("ProtectionGate.EvaluateAsync(address", StringComparison.Ordinal);
        Assert.True(gate >= 0,
            "ConfirmUnblock no longer gates the target address through BlockedSenderProtectionGate");

        // The operator must be passed explicitly. The authorised-servicer decision depends on who
        // is acting, and reading that from ambient state would attribute a bypass to whoever
        // happened to be on the thread - so the call must carry the principal, not find it.
        Assert.Contains("ProtectionGate.EvaluateAsync(address, unblockingOperator)", body);

        var write = body.IndexOf("BlockedSenderSvc.UnblockSenderAsync(", StringComparison.Ordinal);
        Assert.True(write >= 0, "UnblockSenderAsync call not found");

        // Ordering is the guarantee, not mere presence: a check after the write protects nothing.
        Assert.True(gate < write,
            "the protected-principal gate must precede the unblock write");
    }

    [Fact]
    public void BlockedSenders_ServicedUnblock_IsRecordedWhereSuccessAuditsSurvive()
    {
        // AuditService.LogModuleAction writes ["error"] = success ? null : errorDetail, so a detail
        // passed as errorDetail on a SUCCESSFUL operation is silently discarded. The first cut of
        // the authorised-servicer feature did exactly that, which would have dropped the record in
        // the only case it exists for - a serviced unblock succeeds. Review caught it.
        //
        // The servicer detail must therefore travel in `extra`, which is written regardless of
        // outcome. This guards the shape, since the failure mode is silence rather than an error.
        var body = GetMethodBody("BlockedSenders.razor", "ConfirmUnblock");

        var extra = body.IndexOf("protectedPrincipalServiced", StringComparison.Ordinal);
        Assert.True(extra >= 0,
            "a serviced unblock no longer records which protection rules were overridden");

        Assert.Contains("extra: serviced", body);
        Assert.DoesNotContain("errorDetail: detail", body);
    }

    private static string GetMethodBody(string pageFile, string methodName)
    {
        var path = Path.Combine(GetPagesDirectory(), pageFile);
        var source = File.ReadAllText(path);

        var signature = Regex.Match(source,
            $@"private\s+async\s+Task(<[^>]+>)?\s+{Regex.Escape(methodName)}\s*\(");
        Assert.True(signature.Success, $"{pageFile}: handler '{methodName}' not found");

        // Body = everything from the signature to the next method declaration
        // (or end of file). Coarse, but sufficient to detect a removed re-check.
        var start = signature.Index;
        var next = Regex.Match(source[(start + signature.Length)..],
            @"\n    private\s+(async\s+)?[A-Za-z]");
        return next.Success
            ? source.Substring(start, signature.Length + next.Index)
            : source[start..];
    }

    private static string GetPagesDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var pages = Path.Combine(dir.FullName, "Components", "Pages");
            if (Directory.Exists(pages))
                return pages;

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Components/Pages from test base directory.");
    }
}
