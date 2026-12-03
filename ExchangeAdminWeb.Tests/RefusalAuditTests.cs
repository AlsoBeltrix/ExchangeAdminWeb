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

    private static string Body(string source, string signature, string endMarker)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start > 0, signature + " not found - this guard is stale.");
        var end = source.IndexOf(endMarker, start + 1, StringComparison.Ordinal);
        return source[start..(end > start ? end : source.Length)];
    }

    [Fact]
    public void EveryEmergencyDisableRefusal_WritesAnAuditRecord()
    {
        // Six early returns, all of them before the success-path LogAudit. A missing Graph credential and a cloud
        // state that cannot be read are no longer refusals: the on-premises steps run for them.
        var body = Body(Source("EmergencyDisableService.cs"),
            "public async Task<EmergencyDisableResult> DisableAsync", "\n    private ");

        var refusals = System.Text.RegularExpressions.Regex.Matches(
            body, @"return new EmergencyDisableResult\(false,");
        Assert.True(refusals.Count >= 6, $"Expected the refusal returns; found {refusals.Count}.");

        // A run whose first write's ask refused has written its begun row: it is closed by its own closing row, which
        // records that nothing was attempted, and not by a refusal row beside it.
        var audited = System.Text.RegularExpressions.Regex.Matches(body, @"LogRefusal\(target,");
        var closedWithNothingAttempted = System.Text.RegularExpressions.Regex.Matches(body, @"LogClosedWithNothingWritten\(target,");
        Assert.Single(closedWithNothingAttempted);
        Assert.Equal(refusals.Count, audited.Count + closedWithNothingAttempted.Count);
    }

    // aud-a26b moved SaveAsync's body, refusals included, into SaveAndAuditAsync; public SaveAsync
    // now only awaits it and announces the result. These guards follow the refusals there.
    [Fact]
    public void EveryAttributeSaveRefusal_WritesAnAuditRecord()
    {
        var source = Source("ADAttributeEditorService.cs");
        var body = Body(source, "private async Task<AttributeSaveResult> SaveAndAuditAsync", "\n    private ");

        var refusals = System.Text.RegularExpressions.Regex.Matches(body, @"return new\(false, ");
        Assert.True(refusals.Count >= 7, $"Expected the refusal returns; found {refusals.Count}.");

        var audited = System.Text.RegularExpressions.Regex.Matches(body, @"LogRefusal\(target,");
        Assert.Equal(refusals.Count, audited.Count);
    }

    [Theory]
    [InlineData("EmergencyDisableService.cs", "DisableAsync", "EmergencyDisableResult", 9)]
    [InlineData("ADAttributeEditorService.cs", "SaveAndAuditAsync", "AttributeSaveResult", 10)]
    public void EveryRefusalReturnHasItsLogImmediatelyAbove(string file, string method, string resultType, int atLeast)
    {
        // Counting calls and returns proves neither ORDER nor PAIRING: the counts stay equal if a
        // LogRefusal is moved BELOW its return (dead code), or if a braced LogRefusal has its return
        // outside the block. So the method is parsed, and every refusal return in it - however it is
        // laid out - must have a refusal log as the statement directly before it in the same block.
        var scan = ScanRefusalReturns(Source(file), method, resultType);

        Assert.True(scan.Refusals >= atLeast,
            $"{file}: expected at least {atLeast} refusal returns in {method}; found {scan.Refusals} - this guard is stale.");
        Assert.True(scan.Unlogged.Count == 0,
            $"{file}: refusal return(s) with no LogRefusal directly above them - " + string.Join("; ", scan.Unlogged));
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

                        return new(Success: false, "logged in the block above", null);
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
                    Func<R> f = () => { return new R(false, "a lambda's, not the method's", null); };
                    if (a)
                    {
                        return new R(true, "a success", null);
                    }
                    // return new R(false, "a comment", null);
                    return ended ?? throw new Exception("new R(false, a string)");
                }

                R Run() { return new R(false, "another method's", null); }
            }
            """;

        var scan = ScanRefusalReturns(source, "Run", "R");

        Assert.Equal(7, scan.Refusals);
        Assert.Equal(
            new[] { "wrapped, not logged", "awaited, not logged", "log not directly above", "brace-less, not logged" },
            scan.Unlogged.Select(u => u[(u.IndexOf('"') + 1)..u.IndexOf('"', u.IndexOf('"') + 1)]));
    }

    private sealed record RefusalScan(int Refusals, List<string> Unlogged);

    // The method is found by name (the first one with a body whose return type names the result type), its own
    // return statements - not a lambda's or a local function's - are read from the syntax tree, and a return is a
    // refusal when its value, through await, parentheses, casts, a ternary or Task.FromResult, is the result type
    // built with false for its first argument. The statement directly before it in its block must log a refusal.
    private static RefusalScan ScanRefusalReturns(string source, string method, string resultType)
    {
        var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source).GetRoot();
        var declaration = root.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
            .FirstOrDefault(m => m.Identifier.Text == method && m.Body is not null
                && m.ReturnType.DescendantNodesAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax>()
                    .Any(n => n.Identifier.Text == resultType));
        Assert.True(declaration is not null, $"{method} returning {resultType} not found - this guard is stale.");

        var refusals = 0;
        var unlogged = new List<string>();
        foreach (var ret in declaration!.Body!.DescendantNodes(n => n is not Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousFunctionExpressionSyntax
                     and not Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax)
                 .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax>())
        {
            if (ret.Expression is null || !IsRefusal(ret.Expression, resultType))
                continue;

            refusals++;
            if (!LoggedDirectlyAbove(ret))
            {
                var line = ret.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                unlogged.Add($"line {line} of the method's file: {string.Join(" ", ret.ToString().Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries))}");
            }
        }

        return new RefusalScan(refusals, unlogged);
    }

    private static bool IsRefusal(Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax expression, string resultType)
    {
        switch (expression)
        {
            case Microsoft.CodeAnalysis.CSharp.Syntax.AwaitExpressionSyntax awaited:
                return IsRefusal(awaited.Expression, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax inner:
                return IsRefusal(inner.Expression, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.CastExpressionSyntax cast:
                return IsRefusal(cast.Expression, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax bang:
                return IsRefusal(bang.Operand, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.ConditionalExpressionSyntax either:
                return IsRefusal(either.WhenTrue, resultType) || IsRefusal(either.WhenFalse, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax call
                when call.Expression.ToString().Split('.')[^1].StartsWith("FromResult", StringComparison.Ordinal)
                    && call.ArgumentList.Arguments.Count == 1:
                return IsRefusal(call.ArgumentList.Arguments[0].Expression, resultType);
            case Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax created
                when created.Type.ToString().Split('.')[^1] == resultType:
                return FirstArgumentIsFalse(created.ArgumentList);
            case Microsoft.CodeAnalysis.CSharp.Syntax.ImplicitObjectCreationExpressionSyntax implicitly:
                return FirstArgumentIsFalse(implicitly.ArgumentList);
            default:
                return false;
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
        if (ret.Parent is not Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax block)
            return false;

        var index = block.Statements.IndexOf(ret);
        if (index <= 0)
            return false;

        // An Emergency Disable run whose first write's ask refused is on record already: its own closing row closes it.
        return block.Statements[index - 1].DescendantNodesAndSelf()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
            .Any(c => c.Expression.ToString().Split('.')[^1] is "LogRefusal" or "LogClosedWithNothingWritten");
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
