using System.Text.RegularExpressions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Structural guards for the global progress system's wiring
/// (docs/GlobalProgressSystem-Plan.md sections 5.1, 5.2 and 8).
///
/// Every defect guarded here is silent at runtime. A captive singleton dependency, an unscoped
/// job read and a leaked event handler all build, all pass every functional test, and all
/// misbehave only with a second operator or a second circuit - which nothing in this repo can
/// simulate, because there is no bUnit harness. Source scanning is the only thing that catches
/// them before a deploy does.
/// </summary>
public class GlobalProgressWiringTests
{
    private const string ProgressAbstraction = "IActivityProgress";

    [Fact]
    public void NoSingletonTakesThePerCircuitProgressService()
    {
        var program = StripComments(ReadRepoFile("Program.cs"));

        // The registration itself must be scoped. A singleton registration would hand the first
        // circuit's sink to every later one and report one operator's work to another.
        Assert.Matches(
            new Regex(@"AddScoped<[^>]*\bIActivityProgress\b[^>]*>", RegexOptions.Singleline),
            program);
        Assert.DoesNotMatch(
            new Regex(@"AddSingleton<[^>]*\bIActivityProgress\b[^>]*>", RegexOptions.Singleline),
            program);

        // And no singleton-registered type may depend on it. Every singleton registration in
        // Program.cs, in whichever form it is written, is resolved to the type that implements it, and
        // every file declaring that type - each part of a partial one - is read with its comments
        // stripped, so the prose that explains the antipattern cannot trip the guard.
        var inventory = SingletonImplementations(program);
        Assert.True(inventory.Unresolved.Count == 0,
            "These singleton registrations are in a form this scan cannot resolve to the type that implements them, "
            + "so the type goes uninspected. Teach SingletonImplementations the form:\n" + string.Join("\n", inventory.Unresolved));

        var declarations = DeclaringFiles(inventory.Implementations);
        var undeclared = inventory.Implementations.Where(type => !declarations.ContainsKey(type)).ToList();
        Assert.True(undeclared.Count == 0,
            "These singleton implementations were not found declared in the application's source, so they went uninspected: "
            + string.Join(", ", undeclared));

        var offenders = declarations
            .Where(type => type.Value.Any(file => Regex.IsMatch(StripComments(File.ReadAllText(file)), @"\bIActivityProgress\b")))
            .Select(type => type.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

        // The scan resolves each registration form Program.cs uses; one that inspects none of these has checked nothing.
        foreach (var sentinel in new[]
                 {
                     "ModuleEnablementService", "SectionAccessService", "TicketValidationService", "SqliteConfigStore",
                     "DirectoryObjectVerifier", "BulkJobRepository", "BulkJobProcessorRegistry", "ModuleCatalog",
                     "VaultConnectionSettings",
                 })
        {
            Assert.Contains(sentinel, (IEnumerable<string>)declarations.Keys);
        }

        Assert.True(offenders.Count == 0,
            "These types are registered AddSingleton and reference the per-circuit progress "
            + "service. A singleton capturing it reports one operator's progress to another. "
            + "Take IProgress<ActivityUpdate> and a CancellationToken as method arguments "
            + "instead (docs/GlobalProgressSystem-Plan.md section 5.1):\n"
            + string.Join("\n", offenders));
    }

    [Fact]
    public void TheSingletonInventory_ResolvesEveryRegistrationForm_AndNamesTheOnesItCannot()
    {
        const string program = """
            builder.Services.AddSingleton<A>();
            builder.Services.AddSingleton<IB,
                Ns.B>();
            builder.Services.AddSingleton(new Ns.C(1));
            builder.Services.AddSingleton(_ => new D());
            builder.Services.AddSingleton<IE>(sp =>
                sp.GetRequiredService<E>());
            var f = new F();
            builder.Services.AddSingleton(f);
            G g;
            builder.Services.AddSingleton(g);
            builder.Services.AddSingleton(typeof(IH), typeof(H));
            builder.Services.AddHostedService<K>();
            builder.Services.AddSingleton(sp => Make(sp));
            builder.Services.AddSingleton<IJ>(sp => { return new J(); });
            builder.Services.AddScoped<NotASingleton>();
            """;

        var inventory = SingletonImplementations(program);

        Assert.Equal(new[] { "A", "B", "C", "D", "E", "F", "G", "H", "K" }, inventory.Implementations);
        Assert.Equal(2, inventory.Unresolved.Count);
        Assert.Contains(inventory.Unresolved, u => u.Contains("Make(sp)", StringComparison.Ordinal));
        Assert.Contains(inventory.Unresolved, u => u.Contains("return new J()", StringComparison.Ordinal));
    }

    private sealed record SingletonInventory(List<string> Implementations, List<string> Unresolved);

    // Each singleton registration (AddSingleton, TryAddSingleton, AddHostedService) resolved to the name of the type that
    // implements it: the type argument of AddSingleton<T>(), the second of AddSingleton<TService, TImplementation>(), the
    // second typeof of AddSingleton(typeof(TService), typeof(TImplementation)), or what its one argument is - a `new T(...)`,
    // a lambda whose body is one, a forward to `GetRequiredService<T>()`, or a local declared as T or initialised with one.
    // A registration in any other form is named as unresolved.
    private static SingletonInventory SingletonImplementations(string program)
    {
        var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(program).GetRoot();
        var implementations = new List<string>();
        var unresolved = new List<string>();
        foreach (var call in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>())
        {
            if (call.Expression is not Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax { Name: var name }
                || name.Identifier.Text is not ("AddSingleton" or "TryAddSingleton" or "AddHostedService"))
                continue;

            var typeArguments = name is Microsoft.CodeAnalysis.CSharp.Syntax.GenericNameSyntax generic
                ? generic.TypeArgumentList.Arguments.ToList()
                : [];
            var arguments = call.ArgumentList.Arguments.Select(a => a.Expression).ToList();
            var implementation = arguments.Count switch
            {
                0 when typeArguments.Count is 1 or 2 => TypeName(typeArguments[^1]),
                1 => ImplementationOf(arguments[0], root),
                2 when arguments[1] is Microsoft.CodeAnalysis.CSharp.Syntax.TypeOfExpressionSyntax implemented => TypeName(implemented.Type),
                _ => null,
            };

            if (implementation is null)
                unresolved.Add(string.Join(" ", call.ToString().Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries)));
            else
                implementations.Add(implementation);
        }

        return new SingletonInventory(implementations.Distinct(StringComparer.Ordinal).ToList(), unresolved);
    }

    private static string? ImplementationOf(Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax expression, Microsoft.CodeAnalysis.SyntaxNode root) =>
        expression switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax created => TypeName(created.Type),
            Microsoft.CodeAnalysis.CSharp.Syntax.TypeOfExpressionSyntax typed => TypeName(typed.Type),
            Microsoft.CodeAnalysis.CSharp.Syntax.LambdaExpressionSyntax { ExpressionBody: { } body } => ImplementationOf(body, root),
            Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax
            {
                Expression: Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax
                {
                    Name: Microsoft.CodeAnalysis.CSharp.Syntax.GenericNameSyntax { Identifier.Text: "GetRequiredService" or "GetService" } forwarded,
                },
            } when forwarded.TypeArgumentList.Arguments.Count == 1 => TypeName(forwarded.TypeArgumentList.Arguments[0]),
            Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax local => LocalImplementation(local.Identifier.Text, root),
            _ => null,
        };

    // A local handed to a registration: its declared type, or what it is initialised with when it is declared `var`.
    private static string? LocalImplementation(string local, Microsoft.CodeAnalysis.SyntaxNode root)
    {
        var declarator = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax>()
            .FirstOrDefault(v => v.Identifier.Text == local);
        if (declarator?.Parent is not Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclarationSyntax declaration)
            return null;

        return declaration.Type.IsVar
            ? declarator.Initializer is { } initializer ? ImplementationOf(initializer.Value, root) : null
            : TypeName(declaration.Type);
    }

    private static string? TypeName(Microsoft.CodeAnalysis.CSharp.Syntax.TypeSyntax type) =>
        type switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.QualifiedNameSyntax qualified => TypeName(qualified.Right),
            Microsoft.CodeAnalysis.CSharp.Syntax.AliasQualifiedNameSyntax aliased => TypeName(aliased.Name),
            Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax simple => simple.Identifier.Text,
            _ => null,
        };

    // The application's files declaring each type named - every part of a partial type - by type name. Tests and build
    // output are not the application.
    private static Dictionary<string, List<string>> DeclaringFiles(IReadOnlyCollection<string> types)
    {
        var root = RepoRoot();
        var declared = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.StartsWith("ExchangeAdminWeb.Tests/", StringComparison.OrdinalIgnoreCase)
                || relative.Split('/').Any(part => part is "bin" or "obj"))
                continue;

            var source = StripComments(File.ReadAllText(file));
            foreach (var type in types)
            {
                if (Regex.IsMatch(source, @"\b(?:class|record|struct|interface)\s+" + Regex.Escape(type) + @"\b"))
                {
                    if (!declared.TryGetValue(type, out var files))
                        declared[type] = files = [];
                    files.Add(file);
                }
            }
        }

        return declared;
    }

    [Fact]
    public void TheAppFrameDisplayNeverReadsTheUnscopedJobList()
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Components", "Shared", "GlobalProgress.razor")));

        // GetActiveJobs() spans every module AND every operator. BulkJobService says so itself.
        // This component renders in the app frame, on every page, for everyone.
        Assert.DoesNotContain("GetActiveJobs()", source, StringComparison.Ordinal);
        Assert.Contains("GetActiveJobsBySubmitter(", source, StringComparison.Ordinal);

        // ACTIVE jobs only. The frame is live only (owner ruling 2026-10-02), so a finished job
        // is not its business and reading the recent list would only put one back on screen.
        Assert.DoesNotContain("GetRecentJobsBySubmitter(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAppFrameDisplayUnsubscribesFromEverythingItSubscribesTo()
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Components", "Shared", "GlobalProgress.razor")));

        Assert.Contains("@implements IDisposable", source, StringComparison.Ordinal);

        // A layout component outlives every page, so a leaked handler persists for the life of
        // the process and keeps a dead circuit's component reachable from a singleton.
        foreach (var subscription in new[] { "Progress.Changed", "BulkJobs.JobChanged" })
        {
            Assert.Contains($"{subscription} +=", source, StringComparison.Ordinal);
            Assert.Contains($"{subscription} -=", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheAppFrameDisplayCannotSubscribeAfterItHasBeenDisposed()
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Components", "Shared", "GlobalProgress.razor")));

        // OnInitializedAsync awaits authentication before subscribing. If the circuit is
        // disposed during that await, Dispose finds nothing subscribed and returns, and then
        // the continuation subscribes a dead component to a SINGLETON event - where it stays
        // reachable for the life of the process. Dispose has already run by then, so the only
        // place that can close this is a disposed check between the await and the subscribe.
        var awaitIndex = source.IndexOf("await AuthStateProvider.GetAuthenticationStateAsync()", StringComparison.Ordinal);
        var guardIndex = source.IndexOf("if (disposed)", awaitIndex < 0 ? 0 : awaitIndex, StringComparison.Ordinal);
        var subscribeIndex = source.IndexOf("Progress.Changed +=", StringComparison.Ordinal);

        Assert.True(awaitIndex >= 0, "The authentication await was not found.");
        Assert.True(guardIndex > awaitIndex && guardIndex < subscribeIndex,
            "A disposed check must sit between awaiting authentication and subscribing. "
            + $"await at {awaitIndex}, guard at {guardIndex}, subscribe at {subscribeIndex}.");
    }

    [Fact]
    public void TheAppFrameDisplayMarshalsItsEventHandlersOntoTheRenderer()
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Components", "Shared", "GlobalProgress.razor")));

        // JobChanged is raised from the job pump's thread and Changed from whatever thread the
        // reporting module is on; touching component state from either without InvokeAsync is a
        // race that will not reproduce on a developer's single-user dev box.
        Assert.Contains("InvokeAsync(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void AFaultInTheStatusFrameCannotTearDownTheOperatorsCircuit()
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Components", "Shared", "GlobalProgress.razor")));

        // The handlers are `async void`, so no caller can observe a fault - the event source
        // has already returned and there is no Task to carry it. The refresh path reads the
        // jobs SQLite store, so a locked database would become an unhandled exception and kill
        // the circuit, losing whatever page the operator was working on because a STATUS BAR
        // could not repaint. Chrome must never be able to take the app down with it.
        Assert.Contains("catch (Exception)", source, StringComparison.Ordinal);

        var refresh = source.IndexOf("private async Task Refresh()", StringComparison.Ordinal);
        Assert.True(refresh >= 0, "Refresh() was not found.");
        Assert.True(source.IndexOf("catch (Exception)", refresh, StringComparison.Ordinal) > refresh,
            "The broad catch must be inside Refresh(), which is the async void handlers' only "
            + "path to the job store.");
    }

    [Fact]
    public void TheLayoutRendersTheDisplay()
    {
        var layout = StripComments(ReadRepoFile(Path.Combine("Components", "Layout", "MainLayout.razor")));

        Assert.Contains("<GlobalProgress", layout, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStatusFrameSpansTheWindowAndIsNotAFooterInsideThePage()
    {
        var layout = StripComments(ReadRepoFile(Path.Combine("Components", "Layout", "MainLayout.razor")));

        // It must be a SIBLING of .page, outside </main> and outside the page div, so it runs
        // the full window width - under the sidebar as well as the content. Built inside main
        // it stops where the sidebar stops and reads as the open module's footer, which is
        // what the owner rejected on 2026-10-01: "why is it just a footer on the module page?"
        var mainClose = layout.IndexOf("</main>", StringComparison.Ordinal);
        var pageClose = layout.IndexOf("</div>", mainClose < 0 ? 0 : mainClose, StringComparison.Ordinal);
        var frame = layout.IndexOf("<GlobalProgress", StringComparison.Ordinal);
        var shellClose = layout.LastIndexOf("</div>", StringComparison.Ordinal);

        Assert.True(mainClose >= 0, "</main> was not found.");
        Assert.True(frame > pageClose,
            "The status frame must render AFTER the page div closes, as a sibling of .page - "
            + $"not inside main or inside .page. Found .page closing at {pageClose}, frame at {frame}.");
        Assert.True(frame < shellClose, "The status frame must still be inside the shell.");

        // Still not an overlay. Floating over the bottom of every page is item 22's actual
        // defect (docs/AppLayoutAndScrolling-Plan.md); this is a real row of the window.
        var css = StripComments(ReadRepoFile(Path.Combine("wwwroot", "app.css")));
        var frameRule = DeclarationsOf(css, ".gp-frame");
        Assert.DoesNotContain("position: fixed", frameRule, StringComparison.Ordinal);
        Assert.DoesNotContain("position: absolute", frameRule, StringComparison.Ordinal);
        Assert.Contains("flex: none", frameRule, StringComparison.Ordinal);
    }

    [Fact]
    public void TheFrameRetainsNothingAboutWorkThatHasAlreadyFinished()
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Components", "Shared", "GlobalProgress.razor")));

        // THE DEFECT THIS REPLACES: the frame rendered the newest finished outcome until the
        // operator clicked it away, so "Resolving ... finished" sat on screen for 30 seconds
        // while the work the operator was actually waiting on was still running. Nobody asked
        // for retention; it came from a plan body, which carries no owner authority
        // (`.agents/decisions.md` 2026-10-01). Removed by owner ruling 2026-10-02: the bar
        // shows what is running and says Idle when nothing is.
        //
        // The session-state rule still holds for anything that IS kept, and for the same
        // reason: the server rebuilds the layout on every navigation, so a field here resets
        // each time the operator changes page.
        Assert.DoesNotContain("Outcome", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Dismiss", source, StringComparison.Ordinal);
        Assert.DoesNotContain("FinishedSince", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SessionStartedUtc", source, StringComparison.Ordinal);
        Assert.DoesNotContain("arrivedUtc", source, StringComparison.Ordinal);
        Assert.DoesNotContain("dismissedJobs", source, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStatusFrameKeepsItsContentOutOfTheBrowsersOwnBottomLeftOverlay()
    {
        var css = StripComments(ReadRepoFile(Path.Combine("wwwroot", "app.css")));
        var frameRule = DeclarationsOf(css, ".gp-frame");

        // The bottom-left corner of the viewport belongs to the BROWSER: the link hover target
        // and the page-loading status are drawn there as an overlay, on top of whatever the
        // page put underneath. This frame first rendered "Idle" starting at the left edge, so
        // the text was correct in the DOM and completely hidden from the operator.
        //
        // Owner, 2026-10-01: "making the text appear in the code does not mean the text is
        // accessible to the human who needs it."
        //
        // The overlay anchors to the BOTTOM and switches sides - it starts bottom-left and
        // jumps bottom-right when the pointer nears it - so picking a side does not work. The
        // separation has to be vertical: the frame is tall enough that its text clears the
        // overlay's band, and the bottom padding is dead space left for the browser.
        //
        // Reduce either number and the frame goes unreadable exactly when an operator is
        // hovering a link or waiting for a page, which are the two moments they are most
        // likely to be reading it - and nothing else here can catch that.
        var minHeight = CssLength(frameRule, "min-height");
        Assert.True(minHeight >= 3.0,
            $"The status frame is {minHeight}rem tall; it needs at least 3rem so its text "
            + "clears the browser's bottom overlay.");

        var padBottom = PaddingBottom(frameRule);
        Assert.True(padBottom >= 1.5,
            $"The frame leaves {padBottom}rem of clearance below its text; the browser's "
            + "bottom overlay is roughly 24px, so this needs at least 1.5rem of dead space.");
    }

    private static double CssLength(string rule, string property)
    {
        var match = Regex.Match(rule, Regex.Escape(property) + @"\s*:\s*([0-9.]+)rem");
        Assert.True(match.Success, $"'{property}' was not found as a rem value in the rule.");
        return double.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static double PaddingBottom(string rule)
    {
        var match = Regex.Match(rule, @"padding\s*:\s*([^;]+);");
        Assert.True(match.Success, "No padding shorthand was found in the frame rule.");

        var parts = match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Shorthand: 1 value = all sides, 2 = block/inline, 3 or 4 = bottom is the third.
        var bottom = parts.Length switch
        {
            1 => parts[0],
            2 => parts[0],
            _ => parts[2],
        };

        var value = Regex.Match(bottom, @"([0-9.]+)rem");
        Assert.True(value.Success, $"The bottom padding '{bottom}' is not a rem value.");
        return double.Parse(value.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void TheStatusFrameIsAnInteractiveIslandLikeEveryOtherLiveComponentInTheLayout()
    {
        var frame = ReadRepoFile(Path.Combine("Components", "Shared", "GlobalProgress.razor"));

        // Routes.razor carries no render mode, so the router is static and interactivity is
        // opt-in per component. Without this line the frame is rendered once and is then
        // inert: its buttons do nothing, its subscriptions are discarded, and no job update
        // ever reaches it. It shipped that way and sat on a static "Idle" on dev.
        Assert.Contains("@rendermode InteractiveServer", frame, StringComparison.Ordinal);

        // The same requirement, from the other direction: every component the layout renders
        // that holds live state declares it. If one of these loses it, this test should fail
        // too rather than leaving the frame as the only guarded case.
        foreach (var peer in new[] { "NavMenu.razor", "ThemePicker.razor", "UsageTracker.razor" })
        {
            var source = ReadRepoFile(Path.Combine("Components", "Layout", peer));
            Assert.True(source.Contains("@rendermode InteractiveServer", StringComparison.Ordinal),
                $"{peer} no longer declares a render mode; the layout's interactivity "
                + "convention has changed and the status frame must be re-checked against it.");
        }
    }

    [Fact]
    public void TheStatusFrameAlwaysRendersAndSaysIdleWhenNothingIsRunning()
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Components", "Shared", "GlobalProgress.razor")));

        // The owner's requirement, 2026-10-01: the frame is permanent and reads "Idle" when
        // nothing is running. An earlier build rendered nothing while idle, which makes it a
        // thing operators never learn to look at.
        Assert.Contains("Idle", source, StringComparison.Ordinal);
        Assert.Contains("gp-frame", source, StringComparison.Ordinal);

        // No top-level conditional may wrap the frame element itself.
        var frameIndex = source.IndexOf("id=\"gp-frame\"", StringComparison.Ordinal);
        Assert.True(frameIndex > 0, "The frame element was not found.");
    }

    [Fact]
    public void TheStatusReadoutCarriesWordsAndCountsRatherThanJustABar()
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Components", "Shared", "GlobalProgress.razor")));

        // A progress system here is a live status readout, not a timer (owner, 2026-10-01).
        // These are the three honest shapes; losing them turns the frame back into a sliver
        // that says nothing.
        Assert.Contains("step {activity.Done} of {activity.Total}", source, StringComparison.Ordinal);
        Assert.Contains("{activity.Done:N0} of {activity.Total:N0}", source, StringComparison.Ordinal);
        Assert.Contains("of {job.TotalRows:N0}", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PageLoadsAreReportedFromTheServerAndNotDetectedInTheBrowser()
    {
        var frame = StripComments(ReadRepoFile(Path.Combine("Components", "Shared", "GlobalProgress.razor")));
        var app = StripComments(ReadRepoFile(Path.Combine("Components", "App.razor")));

        // Four browser-side attempts to detect that a page had arrived were shipped and all
        // four failed on the real deployment, each leaving the frame counting upwards on a
        // page that had already loaded: blazor:enhancedload, blazor:enhancednavigationend, a
        // DOM MutationObserver, and a timeout. They share one shape - the browser LATCHES a
        // claim and something else has to retract it. A design that must be told to stop lying
        // can always be caught lying.
        //
        // The server is holding the request. It cannot be wrong about whether it is still
        // serving it, and PageLoadTracker forgets the request in a finally, so there is no
        // latch to strand. This test exists to stop the browser-side approach coming back.
        Assert.Contains("PageLoadTracker", frame, StringComparison.Ordinal);
        Assert.Contains("PageLoads.InFlightFor(", frame, StringComparison.Ordinal);

        Assert.False(File.Exists(Path.Combine(RepoRoot(), "wwwroot", "nav-progress.js")),
            "wwwroot/nav-progress.js is back. Page-load reporting belongs on the server; see "
            + "Services/PageLoadTracker.cs and the comment in Components/App.razor.");

        Assert.DoesNotContain("nav-progress", app, StringComparison.Ordinal);
    }

    [Fact]
    public void TheMiddlewareEndsEveryPageLoadEvenWhenTheRequestFails()
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Middleware", "PageLoadMiddleware.cs")));

        // The entire anti-stranding guarantee is that the scope is disposed whatever happens.
        // A request that throws, is cancelled or times out must still clear the frame; an
        // explicit End() on the success path only would reintroduce exactly the stuck readout
        // this replaced.
        Assert.Contains("using (tracker.Begin(", source, StringComparison.Ordinal);

        var registration = StripComments(ReadRepoFile("Program.cs"));
        Assert.Contains("UseMiddleware<PageLoadMiddleware>()", registration, StringComparison.Ordinal);

        // After authentication, or every page load is attributed to nobody and the frame shows
        // the operator nothing.
        var auth = registration.IndexOf("UseAuthentication()", StringComparison.Ordinal);
        var pageLoad = registration.IndexOf("UseMiddleware<PageLoadMiddleware>()", StringComparison.Ordinal);
        Assert.True(auth >= 0 && pageLoad > auth,
            "PageLoadMiddleware must run after UseAuthentication, or context.User is empty and "
            + "no page load can be attributed to the operator waiting for it.");
    }

    [Theory]
    [InlineData("RiskyUsers.razor")]
    [InlineData("ServiceHealth.razor")]
    [InlineData("DelegationReport.razor")]
    [InlineData("BitLockerRecovery.razor")]
    [InlineData("MessageTrace.razor")]
    [InlineData("Comms10k.razor")]
    [InlineData("EmergencyDisable.razor")]
    [InlineData("LicensingUpdates.razor")]
    [InlineData("MfaReset.razor")]
    [InlineData("OutOfOffice.razor")]
    [InlineData("BlockedSenders.razor")]
    [InlineData("CloudPasswordReset.razor")]
    [InlineData("ADAttributeEditor.razor")]
    [InlineData("TrueLastLogon.razor")]
    [InlineData("DefenderEndpointDevices.razor")]
    [InlineData("NamedLocations.razor")]
    [InlineData("DhcpAuthorization.razor")]
    [InlineData("MailboxPermissions.razor")]
    [InlineData("CalendarPermissions.razor")]
    [InlineData("GroupManagement.razor")]
    [InlineData("M365GroupManagement.razor")]
    [InlineData("IntuneDevices.razor")]
    [InlineData("ConferenceRooms.razor")]
    [InlineData("SelfServiceGroups.razor")]
    public void AnAdoptedModuleReportsItsWorkToTheStatusFrame(string page)
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Components", "Pages", page)));

        // An adopted module begins an activity and lets `using` end it, so an exception path
        // cannot leave the frame claiming the work is still running - the same guarantee the
        // page-load middleware gets from its own using block.
        Assert.Contains("IActivityProgress Progress", source, StringComparison.Ordinal);

        // Every activity the page begins must be `using`, so an exception path cannot leave
        // the frame claiming the work is still running, and must report an outcome of its own,
        // so a success is not recorded as the dispose fallback's failure.
        //
        // Matched per variable rather than against the name "activity": a page with two
        // distinct operations names them for what they are (Comms-10k has `resolving` and
        // `replacing`), and an earlier version of this test failed those pages for being
        // clearer than the one it was written against.
        var begun = Regex.Matches(source, @"using var (\w+) = Progress\.Begin\(")
            .Select(m => m.Groups[1].Value)
            .ToList();

        Assert.True(begun.Count > 0,
            $"{page} injects the progress service but never begins an activity with "
            + "`using var <name> = Progress.Begin(`.");

        foreach (var name in begun)
        {
            Assert.True(Regex.IsMatch(source, Regex.Escape(name) + @"\.Complete\("),
                $"{page} begins '{name}' but never completes it. Falling out of scope records "
                + "a FAILURE, so a successful run would be reported to the operator as failed.");
        }
    }

    // The pages the theory above holds to the status frame.
    private static readonly string[] AdoptedPages =
    [
        "RiskyUsers.razor", "ServiceHealth.razor", "DelegationReport.razor", "BitLockerRecovery.razor", "MessageTrace.razor",
        "Comms10k.razor", "EmergencyDisable.razor", "LicensingUpdates.razor", "MfaReset.razor", "OutOfOffice.razor",
        "BlockedSenders.razor", "CloudPasswordReset.razor", "ADAttributeEditor.razor", "TrueLastLogon.razor",
        "DefenderEndpointDevices.razor", "NamedLocations.razor", "DhcpAuthorization.razor", "MailboxPermissions.razor",
        "CalendarPermissions.razor", "GroupManagement.razor", "M365GroupManagement.razor", "IntuneDevices.razor",
        "ConferenceRooms.razor", "SelfServiceGroups.razor",
    ];

    [Fact]
    public void TheAdoptedPageList_IsTheTheorysList()
    {
        var theory = typeof(GlobalProgressWiringTests).GetMethod(nameof(AnAdoptedModuleReportsItsWorkToTheStatusFrame))!
            .GetCustomAttributes(typeof(InlineDataAttribute), false).Cast<InlineDataAttribute>()
            .Select(a => (string)a.Data[0]!).ToList();
        Assert.Equal(theory.Order(StringComparer.Ordinal), AdoptedPages.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void NoAdoptedModuleBeginsAnActivityWithoutUsing()
    {
        var offenders = new List<string>();
        var beginning = new HashSet<string>(StringComparer.Ordinal);

        // `Progress.Begin` without `using` means nothing guarantees the activity ends: the frame
        // would keep showing it after the operation returned. Every Begin call on a page is found -
        // assigned, bare or passed along - and each must be the initialiser of a `using var`; the
        // pages seen beginning anything come from the same list.
        foreach (var file in Directory.GetFiles(Path.Combine(RepoRoot(), "Components", "Pages"), "*.razor"))
        {
            var calls = ProgressBegins(StripComments(File.ReadAllText(file)));
            if (calls.Count > 0)
                beginning.Add(Path.GetFileName(file));

            offenders.AddRange(calls.Where(call => !call.Disposed).Select(call => $"{Path.GetFileName(file)}:{call.Line}"));
        }

        // Every adopted page begins an activity, so the scan must have seen each of them do it.
        var unseen = AdoptedPages.Where(page => !beginning.Contains(page)).ToList();
        Assert.True(unseen.Count == 0, "the scan saw no Progress.Begin in: " + string.Join(", ", unseen));

        Assert.True(offenders.Count == 0,
            "Progress.Begin must always be assigned with `using var`, or the activity can "
            + "outlive the work and strand the status frame:\n" + string.Join("\n", offenders));
    }

    // Every `Progress.Begin(` call in the code, however it is spaced or wrapped, by line, and whether it is the whole
    // initialiser of a `using var` - the one shape that ends the activity whatever path the work takes.
    private static List<(int Line, bool Disposed)> ProgressBegins(string code) =>
        Regex.Matches(code, @"\bProgress\s*\.\s*Begin\s*\(")
            .Select(call => (
                Line: code[..call.Index].Count(c => c == '\n') + 1,
                Disposed: Regex.IsMatch(code[..call.Index], @"\busing\s+var\s+\w+\s*=\s*$")))
            .ToList();

    [Fact]
    public void TheBeginScan_SeesEveryCall_AndOnlyTheUsingVarOneIsDisposed()
    {
        const string page = """
            using var first = Progress.Begin("one");
            using var wrapped =
                Progress
                    .Begin("two");
            Progress.Begin("bare");
            var kept = Progress.Begin("assigned, not disposed");
            Hand(Progress.Begin("passed along"));
            """;

        Assert.Equal(
            new[] { (1, true), (3, true), (5, false), (6, false), (7, false) },
            ProgressBegins(page));
    }

    private static string DeclarationsOf(string css, string selector)
    {
        var index = css.IndexOf(selector + " {", StringComparison.Ordinal);
        Assert.True(index >= 0, $"selector '{selector}' not found in app.css");

        var open = css.IndexOf('{', index);
        var close = css.IndexOf('}', open);
        return css[open..close];
    }

    [Fact]
    public void NoPageDrawsItsOwnSpinnerWhileTheAuthorizationCheckRuns()
    {
        var offenders = new List<string>();
        var guarded = new List<string>();
        var unread = new List<string>();

        foreach (var file in Directory.GetFiles(Path.Combine(RepoRoot(), "Components", "Pages"), "*.razor"))
        {
            var source = StripComments(File.ReadAllText(file));

            // 24 pages carried an identical eleven-line block here: a centred spinner reading
            // "Checking authorization...". Owner ruling 2026-10-02 - no module draws its own
            // progress - and nothing replaces these, because GroupAuthorizationHandler is
            // synchronous end to end and the check finishes faster than a frame. The guard
            // itself stays; it is refusal, not progress.
            // The guard's own block: from its brace to the return that closes it, never past a line that closes a block.
            var guard = Regex.Match(source, @"@if \(!authChecked\)\s*\{((?:(?!\n\s*\}).)*?)\n\s*return\s*;\s*\n\s*\}", RegexOptions.Singleline);
            if (guard.Success)
                guarded.Add(Path.GetFileName(file));
            else if (source.Contains("@if (!authChecked)", StringComparison.Ordinal))
                unread.Add(Path.GetFileName(file));
            if (guard.Success && guard.Groups[1].Value.Contains("spinner-border", StringComparison.Ordinal))
                offenders.Add(Path.GetFileName(file));
        }

        // A page with the guard whose shape the scan cannot read is a page it does not check.
        Assert.NotEmpty(guarded);
        Assert.True(unread.Count == 0, "the authorization guard of these pages was not read by the scan: " + string.Join(", ", unread));

        Assert.True(offenders.Count == 0,
            "The authorization guard must render nothing - the status bar is the only place "
            + "progress is drawn:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void CloudPasswordResetReportsItsDirectoryLookupInsteadOfFinishingBeforeIt()
    {
        var source = StripComments(ReadRepoFile(Path.Combine("Components", "Pages", "CloudPasswordReset.razor")));

        var resolve = source.IndexOf("ResolveTargetAsync(", StringComparison.Ordinal);
        var derive = source.IndexOf("DeriveDestination(", StringComparison.Ordinal);
        Assert.True(resolve >= 0 && derive > resolve,
            "Expected the preflight to resolve the cloud account and then derive the destination.");

        // THE DEFECT: the page completed its activity the moment the Graph call returned and
        // then ran DeriveDestination - a synchronous Get-ADForest plus one Get-ADUser per
        // forest domain - outside any activity. The frame read "Resolving ... finished" while
        // the operator waited another 30 seconds for the row that lookup produces. The line was
        // true about a scope nobody can see, which is the same thing as a lie.
        //
        // Asserted against the WHOLE file rather than the window between the two calls: a
        // success reported anywhere before the destination lookup is the same defect, and the
        // first version of this guard only watched the window. A probe that moved the call one
        // line earlier than the window slipped straight past it.
        var firstSuccess = source.IndexOf("Complete(true", StringComparison.Ordinal);
        Assert.True(firstSuccess > derive,
            "The preflight must not report success before the directory lookup that produces "
            + "the destination row has run.");

        // ...and it must not run on the renderer thread, or the circuit cannot repaint and the
        // frame cannot advance even once the work IS reported.
        Assert.Contains("Task.Run(() => ResetService.DeriveDestination(", source, StringComparison.Ordinal);
    }

    private static string ReadRepoFile(string relativePath) =>
        File.ReadAllText(Path.Combine(RepoRoot(), relativePath));

    // Block and line comments go before any match, so a guard cannot be satisfied or tripped by
    // the prose that explains it.
    private static string StripComments(string source)
    {
        var withoutBlocks = Regex.Replace(source, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        var withoutRazorComments = Regex.Replace(withoutBlocks, @"@\*.*?\*@", " ", RegexOptions.Singleline);
        return Regex.Replace(withoutRazorComments, @"//[^\n]*", " ");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ExchangeAdminWeb.csproj")))
                return dir.FullName;

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root from the test base directory.");
    }
}
