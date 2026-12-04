using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Audit finding A28: protection and preflight refusals returned before recording anything,
/// so a refused attempt left no durable audit at all.
/// </summary>
/// <remarks>
/// Source scans, and the limit is real: both services reach a live directory or Delinea
/// before most of these refusals, so nothing here drives them. What they pin is that no
/// refusal path returns without writing a record first - which is the property that was
/// missing, and the one a later edit would quietly undo.
///
/// The operation trace already recorded these. It is diagnostic: different store, different
/// retention, different readers. "Who tried to disable this account and was stopped?" is
/// asked of the audit log, and the audit log did not know.
/// </remarks>
public class RefusalAuditTests
{
    private static string Source(string file) =>
        File.ReadAllText(AuditCategoryFilingTests.FindRepoFile("Services", file));

    // The service's file, and every other file under Services that declares a part of a partial type the file declares:
    // a declaration of the scanned method in another part is the method's too.
    private static IReadOnlyList<string> PartsOfTheClass(string file)
    {
        var path = AuditCategoryFilingTests.FindRepoFile("Services", file);
        var source = File.ReadAllText(path);
        var parts = new List<string> { source };
        var partialTypes = System.Text.RegularExpressions.Regex.Matches(source, @"\bpartial\s+(?:class|record|struct)\s+(\w+)")
            .Select(m => m.Groups[1].Value)
            .ToList();
        if (partialTypes.Count == 0)
            return parts;

        var services = Path.GetDirectoryName(path)!;
        foreach (var other in Directory.EnumerateFiles(services, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !string.Equals(Path.GetFullPath(f), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)))
        {
            var text = File.ReadAllText(other);
            if (partialTypes.Any(type => System.Text.RegularExpressions.Regex.IsMatch(text, @"\bpartial\s+(?:class|record|struct)\s+" + type + @"\b")))
                parts.Add(text);
        }

        return parts;
    }

    [Fact]
    public void EveryEmergencyDisableRefusal_WritesAnAuditRecord()
    {
        // The refusal returns, all of them before the success-path LogAudit, counted from the same parsed inventory the
        // pairing scan below reads, so a refusal laid out over several lines is counted as one. A missing Graph
        // credential and a cloud state that cannot be read are not refusals: the on-premises steps run for them.
        var scan = ScanRefusalReturns(PartsOfTheClass("EmergencyDisableService.cs"), "DisableAsync", "EmergencyDisableResult");
        Assert.True(scan.Refusals >= 6, $"Expected the refusal returns; found {scan.Refusals}.");

        // A run whose first write's ask refused has written its begun row: it is closed by its own closing row, which
        // records that nothing was attempted, and not by a refusal row beside it.
        var audited = scan.LogCalls.GetValueOrDefault("LogRefusal");
        var closedWithNothingAttempted = scan.LogCalls.GetValueOrDefault("LogClosedWithNothingWritten");
        Assert.Equal(1, closedWithNothingAttempted);
        Assert.Equal(scan.Refusals, audited + closedWithNothingAttempted);
    }

    [Fact]
    public void EveryAttributeSaveRefusal_WritesAnAuditRecord()
    {
        // The save's refusals are in SaveAndAuditAsync; SaveAsync only awaits it and announces the result. Counted from
        // the parsed inventory: one refusal log call in the method for each refusal it returns.
        var scan = ScanRefusalReturns(PartsOfTheClass("ADAttributeEditorService.cs"), "SaveAndAuditAsync", "AttributeSaveResult");
        Assert.True(scan.Refusals >= 7, $"Expected the refusal returns; found {scan.Refusals}.");

        Assert.Equal(scan.Refusals, scan.LogCalls.GetValueOrDefault("LogRefusal"));
    }

    [Theory]
    [InlineData("EmergencyDisableService.cs", "DisableAsync", "EmergencyDisableResult", 9)]
    [InlineData("ADAttributeEditorService.cs", "SaveAndAuditAsync", "AttributeSaveResult", 10)]
    public void EveryRefusalReturnHasItsLogImmediatelyAbove(string file, string method, string resultType, int atLeast)
    {
        // Counting calls and returns proves neither ORDER nor PAIRING: the counts stay equal if a
        // LogRefusal is moved BELOW its return (dead code), or if a braced LogRefusal has its return
        // outside the block. So the method is parsed, and every refusal return in it - however it is
        // laid out - must have a refusal log call as the statement directly before it in the same block.
        // The named exceptions below are the returns whose row is written elsewhere on some path; each
        // must still be found, once, or the list is stale.
        var scan = ScanRefusalReturns(PartsOfTheClass(file), method, resultType);

        Assert.True(scan.Refusals >= atLeast,
            $"{file}: expected at least {atLeast} refusal returns in {method}; found {scan.Refusals} - this guard is stale.");

        var named = LoggedElsewhere.Where(e => e.File == file && e.Method == method).ToList();
        foreach (var exception in named)
        {
            Assert.True(scan.Unlogged.Count(u => u.Contains(exception.Fragment, StringComparison.Ordinal)) == 1,
                $"{file}: the named exception '{exception.Fragment}' in {method} is not one unlogged refusal return - this list is stale.");
        }

        var unlogged = scan.Unlogged.Where(u => !named.Any(e => u.Contains(e.Fragment, StringComparison.Ordinal))).ToList();
        Assert.True(unlogged.Count == 0,
            $"{file}: refusal return(s) with no LogRefusal directly above them - " + string.Join("; ", unlogged));
    }

    /// <summary>
    /// The refusal returns that have no log call of their own directly above them, because on one of their paths the
    /// row is written by the caller. Each is named by its method and a fragment of the return, and each has a test
    /// below that drives both paths and finds the row.
    /// </summary>
    private static readonly (string File, string Method, string Fragment, string Reason)[] LoggedElsewhere =
    [
        ("ADAttributeEditorService.cs", "SaveAndAuditAsync", "new(false, notMade.Message,",
            "a servicer entry that cannot be read: a forward save logs its refusal row; a reversal's row is the undo's "
            + "refused row, which ExecuteUndoAsync writes from this result"),
        ("ADAttributeEditorService.cs", "SaveAndAuditAsync", "new(false, refusal.Message,",
            "a refusal at the ask before the write: a forward save, and a reversal the save itself refuses, log it; a "
            + "reversal its caller's permission refuses is recorded once, by the undo's refused row"),
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAttributeSaveWhoseServicerEntryCannotBeRead_LeavesItsRefusalRow_ForwardOrReversal(bool reversal)
    {
        // The named exception "return new(false, notMade.Message,": the account is protected, the operator services
        // it, and the servicer entry cannot be read when the save checks it.
        using var h = new AttributeEditorHarness();
        var alex = h.Ad.AddAlex(title: "Lead Analyst");
        var servicer = AttributeEditorHarness.Operator(AttributeEditorHarness.OperatorSid, AttributeEditorHarness.ServicerSid);
        h.GrantServicer();

        var checks = 0;
        h.Protection.Decide = _ =>
        {
            // A reversal's undo checks the account first, then its save does: the entry becomes unreadable for the
            // save's check. A forward save has only its own.
            if (++checks == (reversal ? 2 : 1))
                h.SectionStore.ReadsFail = true;
            return ProtectedPrincipalResult.Protected("protected for test", "User: alex.morgan@example.test");
        };

        bool success;
        string? error;
        if (reversal)
        {
            var undone = await h.CreateUndoService().ExecuteUndoAsync(
                AttributeEditorHarness.ForwardEdit(alex, "title", from: "Analyst", to: "Lead Analyst"),
                "EXAMPLE\\operator", "10.0.0.5", "CHG0200", servicer, AttributeEditorHarness.StillAuthorizedToUndo);
            (success, error) = (undone.Success, undone.Error);
        }
        else
        {
            var saved = await h.Service.SaveAsync(
                AttributeEditorHarness.PrincipalFor(alex), new() { ["title"] = "Analyst" }, "EXAMPLE\\operator", "10.0.0.5",
                "CHG0200", servicer, AttributeEditorHarness.StillAuthorized);
            (success, error) = (saved.Success, saved.Error);
        }

        Assert.Equal(reversal ? 2 : 1, checks);
        Assert.False(success);
        Assert.Equal(AuthorizationRecheck.UnreadableNothingWritten, error);
        Assert.Empty(h.Ad.Sets);
        AssertTheOneRefusalRow(h, reversal ? "ADAttributeEditor_Undo" : "ADAttributeEdit_Refused",
            WriteRefusal.AuthorizationStep, AuthorizationRecheck.UnreadableNothingWritten);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAttributeSaveRefusedByItsCallersPermissionAtTheWrite_LeavesItsRefusalRow_ForwardOrReversal(bool reversal)
    {
        // The named exception "return new(false, refusal.Message,": the caller's permission refuses at the ask made
        // immediately before the write.
        const string denied = "Authorization denied.";
        using var h = new AttributeEditorHarness();
        var alex = h.Ad.AddAlex(title: "Lead Analyst");
        var refusing = WriteAuthorityStandIn.Permission(
            policy => policy.StartsWith("ADAttributeEditorLevel", StringComparison.Ordinal),
            denied,
            operatorNow: () => AttributeEditorHarness.Operator());

        bool success;
        string? error;
        if (reversal)
        {
            var undone = await h.CreateUndoService().ExecuteUndoAsync(
                AttributeEditorHarness.ForwardEdit(alex, "title", from: "Analyst", to: "Lead Analyst"),
                "EXAMPLE\\operator", "10.0.0.5", "CHG0200", AttributeEditorHarness.Operator(), refusing);
            (success, error) = (undone.Success, undone.Error);
        }
        else
        {
            var saved = await h.Service.SaveAsync(
                AttributeEditorHarness.PrincipalFor(alex), new() { ["title"] = "Analyst" }, "EXAMPLE\\operator", "10.0.0.5",
                "CHG0200", AttributeEditorHarness.Operator(), refusing);
            (success, error) = (saved.Success, saved.Error);
        }

        Assert.False(success);
        Assert.Equal(denied, error);
        Assert.Empty(h.Ad.Sets);
        AssertTheOneRefusalRow(h, reversal ? "ADAttributeEditor_Undo" : "ADAttributeEdit_Refused",
            WriteRefusal.AuthorizationStep, denied);
    }

    // The one audit row the refusal left: of the action given, failed, saying where it was refused and that nothing was
    // sent.
    private static void AssertTheOneRefusalRow(AttributeEditorHarness h, string action, string refusedAt, string error)
    {
        var record = Assert.Single(h.AuditEvents());
        Assert.Equal(action, record.GetProperty("action").GetString());
        Assert.Equal("Failed", record.GetProperty("result").GetString());
        Assert.Equal(refusedAt, record.GetProperty("refusedAt").GetString());
        Assert.False(record.GetProperty("mutationAttempted").GetBoolean());
        Assert.Equal(error, record.GetProperty("error").GetString());
    }

    [Fact]
    public void TheRefusalReturnScan_SeesAWrappedOrAwaitedRefusal_AndNothingElse()
    {
        const string source = """
            class S
            {
                async Task<R> Run(bool a)
                {
                    if (a)
                    {
                        LogRefusal(1);
                        return new R(false, "logged, one line", null);
                    }
                    if (a)
                    {
                        LogRefusal(2);
                        return
                            new R(
                                false,
                                "logged, wrapped",
                                null);
                    }
                    if (a)
                    {
                        if (!a)
                        {
                            LogRefusal(3);
                        }

                        return new(Success: false, "logged only in a condition above", null);
                    }
                    if (a)
                    {
                        await LogRefusal(5);
                        return new R(false, "logged, awaited", null);
                    }
                    if (a)
                    {
                        this.LogRefusal(6);
                        return new R(false, "logged, through this", null);
                    }
                    if (a)
                    {
                        Task.Run(() => LogRefusal(7));
                        return new R(false, "logged only in a lambda above", null);
                    }
                    if (a)
                    {
                        Other();
                        return
                            new R(false,
                                "wrapped, not logged", null);
                    }
                    if (a)
                    {
                        return await Task.FromResult(
                            new R(false, "awaited, not logged", null));
                    }
                    if (a)
                    {
                        LogRefusal(4);
                        Other();
                        return (new(false, "log not directly above", null));
                    }
                    if (a)
                        return new R(false, "brace-less, not logged", null);
                    switch (a)
                    {
                        case true:
                            LogRefusal(8);
                            return new R(false, "in a case, logged", null);
                        default:
                            Other();
                            return new R(false, "in a case, not logged", null);
                    }
                    Func<R> f = () => { return new R(false, "a lambda's, not the method's", null); };
                    if (a)
                    {
                        return new R(true, "a success", null);
                    }
                    // return new R(false, "a comment", null);
                    return ended ?? throw new Exception("new R(false, a string)");
                }

                R Other() { return new R(false, "another method's", null); }
            }
            """;

        var scan = ScanRefusalReturns(source, "Run", "R");

        Assert.Equal(12, scan.Refusals);
        Assert.Equal(8, scan.LogCalls["LogRefusal"]);
        Assert.Equal(
            new[]
            {
                "logged only in a condition above", "logged only in a lambda above", "wrapped, not logged",
                "awaited, not logged", "log not directly above", "brace-less, not logged", "in a case, not logged",
            },
            scan.Unlogged.Select(u => u[(u.IndexOf('"') + 1)..u.IndexOf('"', u.IndexOf('"') + 1)]));
    }

    [Fact]
    public void TheRefusalReturnScan_ReadsEveryDeclaration_ItsLocalFunctions_AndEachSwitchArm()
    {
        const string first = """
            partial class S
            {
                R Run(int reason)
                {
                    if (reason == 0)
                    {
                        LogRefusal(1);
                        return reason switch
                        {
                            1 => new R(false, "an arm, logged", null),
                            _ => new R(true, "an arm that succeeds", null),
                        };
                    }
                    if (reason == 2)
                    {
                        return reason switch
                        {
                            2 => new R(false, "an arm, not logged", null),
                            _ => new R(false, "another arm, not logged", null),
                        };
                    }
                    return Local();

                    R Local()
                    {
                        return new R(false, "a local function's, not logged", null);
                    }

                    R Arrow() => new R(false, "an expression-bodied local function's", null);

                    string Text() { return new(false, "a local function of another type"); }
                }

                R Run(string overload)
                {
                    LogRefusal(2);
                    return new R(false, "an overload's, logged", null);
                }

                R Run(bool built) => MakeRefusal();
            }
            """;
        const string second = """
            partial class S
            {
                async Task<R> Run(long otherPart)
                {
                    return new R(false, "another partial declaration's, not logged", null);
                }
            }
            """;

        var scan = ScanRefusalReturns([first, second], "Run", "R");

        Assert.Equal(7, scan.Refusals);
        Assert.Equal(
            new[]
            {
                "an arm, not logged", "another arm, not logged", "a local function's, not logged",
                "an expression-bodied local function's", "another partial declaration's, not logged",
            },
            scan.Unlogged.Select(u => u[(u.IndexOf('"') + 1)..u.IndexOf('"', u.IndexOf('"') + 1)]));
    }

    [Fact]
    public void TheRefusalReturnScan_FailsOnASourceThatDoesNotParse()
    {
        const string broken = """
            class S
            {
                R Run(bool a)
                {
                    LogRefusal(1);
                    return new R(false, "unbalanced", null;
                }
            }
            """;

        var thrown = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => ScanRefusalReturns(broken, "Run", "R"));
        Assert.Contains("does not parse cleanly", thrown.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// What the scan found: the refusals, those with no log call directly above, and how many calls of each refusal log
    /// the method's declarations make.
    /// </summary>
    private sealed record RefusalScan(int Refusals, List<string> Unlogged, Dictionary<string, int> LogCalls);

    private static RefusalScan ScanRefusalReturns(string source, string method, string resultType) =>
        ScanRefusalReturns([source], method, resultType);

    // Every declaration of the method - each overload and each partial declaration, in every source handed in, whose
    // return type names the result type - is read from its syntax tree, with the local functions inside it that return
    // the result type; a lambda's returns are not the method's. A return is a refusal when its value, through await,
    // parentheses, casts, a ternary, a switch expression's arms or Task.FromResult, is the result type built with false
    // for its first argument; each refusing leaf counts as a refusal of its return, and an expression body is a return
    // with nothing above it. The statement directly before the return in its block must log a refusal. A refusal built
    // by a helper method that the method returns the call of is not seen: the scan reads the method's own returns.
    private static RefusalScan ScanRefusalReturns(IReadOnlyList<string> sources, string method, string resultType)
    {
        var declarations = new List<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>();
        foreach (var source in sources)
        {
            var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source,
                new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest));
            var errors = tree.GetDiagnostics()
                .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                .ToList();
            Assert.True(errors.Count == 0,
                "a scanned source does not parse cleanly, so its scan cannot be trusted: " + string.Join("; ", errors.Take(5)));

            declarations.AddRange(tree.GetRoot().DescendantNodes()
                .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
                .Where(m => m.Identifier.Text == method && NamesTheResult(m.ReturnType, resultType)));
        }

        Assert.True(declarations.Count > 0, $"{method} returning {resultType} not found - this guard is stale.");

        var refusals = 0;
        var unlogged = new List<string>();
        foreach (var node in declarations.SelectMany(d =>
                     d.DescendantNodes(n => n is not Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousFunctionExpressionSyntax)))
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax? value;
            bool logged;
            switch (node)
            {
                case Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax ret when ret.Expression is not null && ReturnsTheResult(ret, resultType):
                    value = ret.Expression;
                    logged = LoggedDirectlyAbove(ret);
                    break;
                case Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax arrow
                    when arrow.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax
                         && ReturnsTheResult(arrow, resultType):
                    value = arrow.Expression;
                    logged = false;
                    break;
                default:
                    continue;
            }

            foreach (var leaf in RefusalLeaves(value, resultType))
            {
                refusals++;
                if (!logged)
                {
                    var line = leaf.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    unlogged.Add($"line {line} of its file: {string.Join(" ", leaf.ToString().Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries))}");
                }
            }
        }

        var logCalls = declarations
            .SelectMany(d => d.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>())
            .Select(CalledName)
            .Where(name => name is "LogRefusal" or "LogClosedWithNothingWritten")
            .GroupBy(name => name!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        return new RefusalScan(refusals, unlogged, logCalls);
    }

    private static string? CalledName(Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax call) =>
        call.Expression switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
            Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax simple => simple.Identifier.Text,
            _ => null,
        };

    private static bool NamesTheResult(Microsoft.CodeAnalysis.CSharp.Syntax.TypeSyntax type, string resultType) =>
        type.DescendantNodesAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax>()
            .Any(n => n.Identifier.Text == resultType);

    // Whether the innermost method or local function the node returns from returns the result type: a lambda's return
    // never reaches here, and a local function of another type is not the method's.
    private static bool ReturnsTheResult(Microsoft.CodeAnalysis.SyntaxNode node, string resultType) =>
        node.Ancestors().FirstOrDefault(a => a is Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax
                or Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax) switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax local => NamesTheResult(local.ReturnType, resultType),
            Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax => true,
            _ => false,
        };

    // The refusals a returned value can be: each result built with false first, through the shapes that pass a value on.
    private static IEnumerable<Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax> RefusalLeaves(
        Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax expression, string resultType)
    {
        switch (expression)
        {
            case Microsoft.CodeAnalysis.CSharp.Syntax.AwaitExpressionSyntax awaited:
                return RefusalLeaves(awaited.Expression, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax inner:
                return RefusalLeaves(inner.Expression, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.CastExpressionSyntax cast:
                return RefusalLeaves(cast.Expression, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax bang:
                return RefusalLeaves(bang.Operand, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.ConditionalExpressionSyntax either:
                return RefusalLeaves(either.WhenTrue, resultType).Concat(RefusalLeaves(either.WhenFalse, resultType));
            case Microsoft.CodeAnalysis.CSharp.Syntax.SwitchExpressionSyntax switched:
                return switched.Arms.SelectMany(arm => RefusalLeaves(arm.Expression, resultType));
            case Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax call
                when call.Expression.ToString().Split('.')[^1].StartsWith("FromResult", StringComparison.Ordinal)
                    && call.ArgumentList.Arguments.Count == 1:
                return RefusalLeaves(call.ArgumentList.Arguments[0].Expression, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax created
                when created.Type.ToString().Split('.')[^1] == resultType && FirstArgumentIsFalse(created.ArgumentList):
                return [created];
            case Microsoft.CodeAnalysis.CSharp.Syntax.ImplicitObjectCreationExpressionSyntax implicitly
                when FirstArgumentIsFalse(implicitly.ArgumentList):
                return [implicitly];
            default:
                return [];
        }
    }

    private static bool FirstArgumentIsFalse(Microsoft.CodeAnalysis.CSharp.Syntax.ArgumentListSyntax? arguments)
    {
        if (arguments is null || arguments.Arguments.Count == 0)
            return false;

        var success = arguments.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.Text == "Success")
            ?? arguments.Arguments[0];
        return success.Expression.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.FalseLiteralExpression;
    }

    private static bool LoggedDirectlyAbove(Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax ret)
    {
        // A block's statements, or a switch section's: both are statement lists.
        var statements = ret.Parent switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax block => block.Statements,
            Microsoft.CodeAnalysis.CSharp.Syntax.SwitchSectionSyntax section => section.Statements,
            _ => default(Microsoft.CodeAnalysis.SyntaxList<Microsoft.CodeAnalysis.CSharp.Syntax.StatementSyntax>?),
        };
        if (statements is not { } list)
            return false;

        var index = list.IndexOf(ret);
        return index > 0 && IsRefusalLog(list[index - 1]);
    }

    // The statement IS the log call, awaited or not, so it runs whenever the return after it does: a log nested in a
    // condition, a block or a lambda inside that statement does not count. An Emergency Disable run whose first
    // write's ask refused is on record already: its own closing row closes it.
    private static bool IsRefusalLog(Microsoft.CodeAnalysis.CSharp.Syntax.StatementSyntax statement)
    {
        if (statement is not Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax { Expression: var expression })
            return false;

        if (expression is Microsoft.CodeAnalysis.CSharp.Syntax.AwaitExpressionSyntax awaited)
            expression = awaited.Expression;

        return expression is Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax call
            && CalledName(call) is "LogRefusal" or "LogClosedWithNothingWritten";
    }

    [Theory]
    [InlineData("EmergencyDisableService.cs")]
    [InlineData("ADAttributeEditorService.cs")]
    public void ARefusalLogSitsInsideABracedBlock(string file)
    {
        // This caught a real one. The first A28 edit inserted the LogRefusal call above a
        // return that a brace-less `if` had governed alone, so the `if` then guarded only the
        // logging and the refusal return became UNCONDITIONAL - SaveAsync failed every call.
        //
        // The counting guards above passed anyway: the call and the return were both present,
        // so the totals matched. Counting proves a line exists, not that it is reachable on
        // the path it was written for. This pins the shape instead.
        var source = Source(file).Split('\n');
        var brittle = new List<string>();

        for (var i = 1; i < source.Length; i++)
        {
            if (!source[i].TrimStart().StartsWith("LogRefusal(", StringComparison.Ordinal))
                continue;

            var previous = source[i - 1].Trim();
            if (previous.StartsWith("if (", StringComparison.Ordinal) && !previous.EndsWith("{", StringComparison.Ordinal))
                brittle.Add($"line {i + 1}: {previous}");
        }

        Assert.True(
            brittle.Count == 0,
            $"{file}: a LogRefusal is the lone statement of a brace-less if, which leaves the "
            + "refusal return below it unconditional. Wrap the refusal in braces. "
            + string.Join("; ", brittle));
    }
}
