using System.Reflection;
using System.Text.RegularExpressions;
using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// One source scan per shared piece: a page or service that grows its own copy of a behaviour the app holds in one
/// place fails here. "Holds no copy" is a rule about the source and cannot be executed, so these read the source as text.
/// </summary>
/// <remarks>
/// Each scan looks for the construct its shared piece replaced, outside the file that holds the piece. A copy that is
/// left in place on purpose is named in the scan's own list, with the file, how many it holds and why; the list must
/// match the source exactly, so an entry whose copy is gone fails the scan as well. Comments are not read.
/// </remarks>
public sealed class SharedPieceTripwireTests
{
    /// <summary>A copy left in place on purpose: the file, how many it holds, and the recorded reason.</summary>
    private sealed record Allowed(string Path, int Count, string Reason);

    private static readonly string[] ProductionRoots = ["Services", "Components", "Modules", "Authorization", "Middleware", "Models"];

    private static readonly Lazy<IReadOnlyList<(string Path, string Code)>> Production = new(() =>
    {
        var root = Path.GetDirectoryName(AuditCategoryFilingTests.FindRepoFile("ExchangeAdminWeb.csproj"))!;
        return ProductionRoots
            .Select(r => Path.Combine(root, r))
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.*", SearchOption.AllDirectories))
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Concat(Directory.EnumerateFiles(root, "*.cs", SearchOption.TopDirectoryOnly))
            .Select(f => (Path.GetRelativePath(root, f).Replace('\\', '/'), RazorSyntax.CommentsBlanked(File.ReadAllText(f))))
            .OrderBy(s => s.Item1, StringComparer.Ordinal)
            .ToList();
    });

    private static bool InComponents(string path, string code) => path.StartsWith("Components/", StringComparison.Ordinal);

    /// <summary>
    /// Fails when <paramref name="construct"/> stands anywhere but in <paramref name="homes"/> and the
    /// <paramref name="allowed"/> list, or when that list no longer matches the source.
    /// </summary>
    /// <param name="found">What a match is, in plain words.</param>
    /// <param name="useInstead">The shared piece to use, and where it lives.</param>
    /// <param name="homeHoldsIt">True when the piece's own file holds the construct, so its absence there means the scan is stale.</param>
    /// <param name="scope">Which files are read, by path and text; every file when null. The piece's own files are always read.</param>
    /// <param name="counts">Which matches count; every match when null.</param>
    private static void AssertNoCopy(
        Regex construct,
        string found,
        string useInstead,
        string[] homes,
        Allowed[] allowed,
        bool homeHoldsIt = true,
        Func<string, string, bool>? scope = null,
        Func<Match, bool>? counts = null) =>
        AssertNoCopy(
            code => construct.Matches(code).Where(m => counts is null || counts(m)).Select(m => m.Index),
            found, useInstead, homes, allowed, homeHoldsIt, scope);

    /// <summary>As the overload above, for a construct found by <paramref name="find"/>: the positions of its matches in a file's code.</summary>
    private static void AssertNoCopy(
        Func<string, IEnumerable<int>> find,
        string found,
        string useInstead,
        string[] homes,
        Allowed[] allowed,
        bool homeHoldsIt = true,
        Func<string, string, bool>? scope = null)
    {
        var hits = new SortedDictionary<string, List<int>>(StringComparer.Ordinal);
        var inHome = 0;
        foreach (var (path, code) in Production.Value)
        {
            var lines = find(code)
                .Select(index => RazorSyntax.LineOf(code, index))
                .ToList();
            if (homes.Contains(path, StringComparer.Ordinal))
                inHome += lines.Count;
            else if (lines.Count > 0 && (scope is null || scope(path, code)))
                hits[path] = lines;
        }

        var problems = new List<string>();
        if (homeHoldsIt && inHome == 0)
            problems.Add($"This scan is stale: {string.Join(" and ", homes)} no longer holds what it looks for ({found}).");

        foreach (var (path, lines) in hits)
        {
            var at = "line " + string.Join(", ", lines);
            var entry = allowed.SingleOrDefault(a => a.Path == path);
            if (entry is null)
                problems.Add($"{path}, {at}: {found}. Use {useInstead}.");
            else if (lines.Count > entry.Count)
                problems.Add($"{path}, {at}: {found}, {lines.Count} where {entry.Count} stood (allowed there: {entry.Reason}). Use {useInstead} for the new one.");
            else if (lines.Count < entry.Count)
                problems.Add($"{path} is allowed {entry.Count} and now holds {lines.Count} ({found}): lower the number in this test's list.");
        }

        foreach (var entry in allowed.Where(a => !hits.ContainsKey(a.Path)))
            problems.Add($"{entry.Path} is listed as an allowed exception and no longer holds one ({found}): take it off this test's list.");

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // A type's name however it is written: bare, namespace-qualified, global-qualified, or under an alias the file declares.
    private static string TypeName(string code, string type)
    {
        var names = new List<string> { Regex.Escape(type) };
        foreach (Match alias in Regex.Matches(code, @"\busing\s+(\w+)\s*=\s*(?:global\s*::\s*)?(?:\w+\s*\.\s*)*" + Regex.Escape(type) + @"\s*;"))
            names.Add(Regex.Escape(alias.Groups[1].Value));
        return @"(?:global\s*::\s*)?(?:\w+\s*\.\s*)*(?:" + string.Join("|", names) + @")\b";
    }

    /// <summary>
    /// Where an instance of <paramref name="type"/> is constructed: <c>new T(...)</c> however the type is written, and a
    /// target-typed <c>new(...)</c> whose type the file states - a declaration of that type, an assignment to a member or
    /// local the file declares of that type, or an expression-bodied member returning it. A target-typed <c>new(...)</c>
    /// whose type is only known from elsewhere (an argument, a block-bodied return) is not seen.
    /// </summary>
    private static Func<string, IEnumerable<int>> Constructed(string type) => code =>
    {
        var name = TypeName(code, type);
        var hits = new SortedSet<int>();
        foreach (Match m in Regex.Matches(code, @"\bnew\s+" + name + @"\s*[\(\{]"))
            hits.Add(m.Index);

        var declarations = Regex.Matches(code, @"(?<![\w.])" + name + @"\s*\??\s+(@?\w+)\s*(?:\{[^{}]*\}\s*)?=\s*new\s*\(").ToList();
        foreach (var m in declarations)
            hits.Add(m.Index);
        foreach (Match m in Regex.Matches(code, @"(?<![\w.])" + name + @"\s*\??\s*>?\s+@?\w+\s*\((?:[^()]|\([^()]*\))*\)\s*=>\s*new\s*\("))
            hits.Add(m.Index);

        var members = Regex.Matches(code, @"(?<![\w.])" + name + @"\s*\??\s+(@?\w+)\s*[;=,){]")
            .Select(m => Regex.Escape(m.Groups[1].Value)).Distinct(StringComparer.Ordinal).ToList();
        if (members.Count > 0)
        {
            foreach (Match m in Regex.Matches(code, @"(?<![\w.])(?:this\s*\.\s*)?(?:" + string.Join("|", members) + @")\s*(?:\?\?)?=\s*new\s*\("))
            {
                if (!declarations.Any(d => m.Index >= d.Index && m.Index < d.Index + d.Length))
                    hits.Add(m.Index);
            }
        }

        return hits;
    };

    /// <summary>
    /// Where <paramref name="member"/> (a pattern) of <paramref name="type"/> is named: <c>T.Member</c> however the type is
    /// written, and the bare member in a file that imports the type with <c>using static</c>.
    /// </summary>
    private static Func<string, IEnumerable<int>> MemberOf(string type, string member) => code =>
    {
        var hits = Regex.Matches(code, @"(?<![\w.])" + TypeName(code, type) + @"\s*\.\s*(?:" + member + @")\b").Select(m => m.Index).ToList();
        if (Regex.IsMatch(code, @"\busing\s+static\s+(?:global\s*::\s*)?(?:\w+\s*\.\s*)*" + Regex.Escape(type) + @"\s*;"))
            hits.AddRange(Regex.Matches(code, @"(?<![\w.])(?:" + member + @")\s*\(").Select(m => m.Index));
        return hits.Distinct();
    };

    private static readonly Func<string, IEnumerable<int>> DefaultSessionState = MemberOf("InitialSessionState", @"CreateDefault2?");

    private static readonly Regex AdModuleImport =
        new(@"(?:Import-Module|ImportPSModule)[^;]{0,200}?ActiveDirectory", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly Regex LdapEscape = new(@"\\{1,2}(?:5c|28|29|2a|00)", RegexOptions.IgnoreCase);

    private static readonly Regex MinuteFormat =
        new(@"\bToLocalTime\s*\(\s*\)\s*\.\s*ToString\s*\(\s*(?:format\s*:\s*)?""yyyy-MM-dd HH:mm""\s*[,)]");

    private static readonly Regex ApostropheDoubling =
        new(@"\.\s*Replace\s*\(\s*(?:oldValue\s*:\s*)?""'""\s*,\s*(?:newValue\s*:\s*)?""''""\s*[,)]");

    private static readonly Func<string, IEnumerable<int>> SnapshotRead = code =>
        MemberOf("JobAuthorizationSnapshot", "FromJson")(code)
            .Concat(Regex.Matches(code, @"\bDeserialize\s*<\s*" + TypeName(code, "JobAuthorizationSnapshot") + @"\s*>").Select(m => m.Index))
            .Distinct();

    [Theory]
    [InlineData("GraphTokenClient", "var c = new ExchangeAdminWeb.Services.GraphTokenClient(\n    tenantId: t, clientId: i, secret: s);")]
    [InlineData("GraphTokenClient", "private GraphTokenClient? _client = new(t, i, s);")]
    [InlineData("GraphTokenClient", "private GraphTokenClient? _client;\nvoid M() { this._client = new(t, i, s); }")]
    [InlineData("GraphTokenClient", "using G = ExchangeAdminWeb.Services.GraphTokenClient;\nclass C { object M() => new G(t, i, s); }")]
    [InlineData("GraphTokenClient", "GraphTokenClient Make() => new(t, i, s);")]
    [InlineData("PSCredential", "var c = new System.Management.Automation.PSCredential(u, p);")]
    [InlineData("PSCredential", "PSCredential credential = new(u, p);")]
    [InlineData("CsvReader", "using var csv = new CsvHelper.CsvReader(reader, culture);")]
    [InlineData("CsvReader", "CsvReader csv = new(reader, culture);")]
    public void TheConstructionScans_SeeTheTypeBuiltHoweverItIsWritten(string type, string source) =>
        Assert.NotEmpty(Constructed(type)(source));

    [Theory]
    [InlineData("var x = Other.Make();\nvar y = new GraphTokenClientFactory();\nGraphTokenClient? c = factory.Get();")]
    [InlineData("var n = nameof(GraphTokenClient);\nGraphTokenClient Get() { return _cache; }\nList<GraphTokenClient> all = new();")]
    public void TheConstructionScan_DoesNotSeeAUseThatBuildsNothing(string source) =>
        Assert.Empty(Constructed("GraphTokenClient")(source));

    [Theory]
    [InlineData("var iss = System.Management.Automation.Runspaces.InitialSessionState\n    .CreateDefault2();")]
    [InlineData("using static System.Management.Automation.Runspaces.InitialSessionState;\nclass C { void M() { var iss = CreateDefault(); } }")]
    [InlineData("using Iss = System.Management.Automation.Runspaces.InitialSessionState;\nclass C { void M() { var iss = Iss . CreateDefault(); } }")]
    public void TheSessionStateScan_SeesItHoweverItIsWritten(string source) =>
        Assert.NotEmpty(DefaultSessionState(source));

    [Theory]
    [InlineData("ps.AddScript(\"import-module ActiveDirectory\");")]
    [InlineData("ps.AddCommand(\"IMPORT-MODULE\")\n  .AddParameter(\"Name\", \"activedirectory\");")]
    public void TheModuleImportScan_SeesItInAnyCase(string source) =>
        Assert.Matches(AdModuleImport, source);

    [Theory]
    [InlineData("value.Replace(\"(\", \"\\\\28\").Replace(\")\", \"\\\\29\")")]
    [InlineData("value.Replace(\"*\", @\"\\2A\")")]
    [InlineData("value.Replace(\"\\\\\", \"\\\\5C\")")]
    public void TheLdapEscapeScan_SeesAnEscaperThatDoesNotWriteTheBackslash(string source) =>
        Assert.Matches(LdapEscape, source);

    [Theory]
    [InlineData("when.ToLocalTime()\n    .ToString(format: \"yyyy-MM-dd HH:mm\")")]
    [InlineData("when.ToLocalTime( ).ToString(\"yyyy-MM-dd HH:mm\", CultureInfo.InvariantCulture)")]
    public void TheMinuteFormatScan_SeesItHoweverItIsWritten(string source) =>
        Assert.Matches(MinuteFormat, source);

    [Theory]
    [InlineData("value.Replace(oldValue: \"'\", newValue: \"''\")")]
    [InlineData("value\n    .Replace( \"'\" ,\n        \"''\" , StringComparison.Ordinal)")]
    public void TheApostropheScan_SeesItHoweverItIsWritten(string source) =>
        Assert.Matches(ApostropheDoubling, source);

    [Theory]
    [InlineData("var s = ExchangeAdminWeb.Services.Jobs.JobAuthorizationSnapshot\n    .FromJson(json);")]
    [InlineData("using static ExchangeAdminWeb.Services.Jobs.JobAuthorizationSnapshot;\nclass C { void M() { var s = FromJson(json); } }")]
    [InlineData("var s = JsonSerializer.Deserialize< Jobs.JobAuthorizationSnapshot >(json);")]
    public void TheSnapshotScan_SeesItHoweverItIsWritten(string source) =>
        Assert.NotEmpty(SnapshotRead(source));

    // A ticket box: a plain <input> or a Blazor input component, its attributes in any order and over any lines.
    private static readonly Regex TicketInput =
        new(@"<(?:input|InputText|InputTextArea)\b(?:[^>""]|""[^""]*"")*>", RegexOptions.Singleline);

    // The missing-ticket sentence, in a C# string or as markup text that says only that (a help note that mentions the
    // requirement inside a longer sentence is not a refusal).
    private static readonly Regex MissingTicketWording =
        new(@"""[^""\r\n]*ticket( number)? is required[^""\r\n]*""|>\s*(?:an?\s+)?ticket( number)? is required\s*[.!]?\s*<", RegexOptions.IgnoreCase);

    // The ticket boxes in a file's code, by where each begins: the one finder the repository scan below and the scratch
    // cases here both use, so neither can drift from what the other proves.
    private static IEnumerable<int> TicketBoxes(string code) =>
        TicketInput.Matches(code)
            .Where(tag => tag.Value.Contains("ticket", StringComparison.OrdinalIgnoreCase))
            .Select(tag => tag.Index);

    [Theory]
    [InlineData("<InputText class=\"form-control\"\n    @bind-Value=\"ticketNumber\" />")]
    [InlineData("<input @bind=\"ticket\"\n       class=\"form-control\" placeholder=\"INC...\" />")]
    public void TheTicketBoxScan_SeesABoxHoweverItIsWritten(string markup) =>
        Assert.Single(TicketBoxes(markup));

    [Theory]
    [InlineData("<InputText class=\"form-control\" @bind-Value=\"displayName\" />")]
    [InlineData("<input @bind=\"searchTerm\" class=\"form-control\" />")]
    public void TheTicketBoxScan_DoesNotSeeAnotherBox(string markup) =>
        Assert.Empty(TicketBoxes(markup));

    [Theory]
    [InlineData("<div class=\"text-danger\">A ticket number is required.</div>")]
    [InlineData("error = \"Ticket is required before you continue.\";")]
    public void TheMissingTicketScan_SeesTheSentenceInMarkupOrCode(string source) =>
        Assert.Matches(MissingTicketWording, source);

    private const string TicketSurvey = ".agents/review/ticket-copies-survey.md";
    private const string GraphSetupSurvey = ".agents/review/graph-setup-survey.md";
    private const string GraphLookupSurvey = ".agents/review/graph-lookup-survey.md";
    private const string RunspaceSurvey = ".agents/review/runspace-survey.md";
    private const string TimeSurvey = ".agents/review/timezone-survey.md";
    private const string Plan = "docs/SharedPiecesAndSlop-Plan.md";

    [Fact]
    public void NoPage_WritesItsOwnTicketBox()
    {
        AssertNoCopy(
            TicketBoxes,
            "an <input> for a ticket written on the page",
            "<TicketBox @bind-Value=\"...\" /> (Components/Shared/TicketBox.razor), which binds on input and hands the page the ticket sanitized",
            homes: ["Components/Shared/TicketBox.razor"],
            allowed:
            [
                new("Components/Pages/Comms10k.razor", 1,
                    $"bound to a property that locks while a confirmation stands; the handler writes the cleaned ticket back into it ({TicketSurvey}; {Plan} ledger B1)"),
            ],
            homeHoldsIt: false,
            scope: InComponents);
    }

    [Fact]
    public void NoPage_WordsItsOwnMissingTicketRefusal()
    {
        Assert.Matches(MissingTicketWording, $"\"{TicketGate.RequiredMessage}\"");

        AssertNoCopy(
            MissingTicketWording,
            "the page's own words for a missing ticket",
            "the refusal TicketGate.CheckAsync returns, or TicketGate.RequiredMessage (Services/TicketGate.cs)",
            homes: [],
            allowed: [],
            homeHoldsIt: false,
            scope: InComponents);
    }

    [Fact]
    public void NoPage_AsksTheTicketSystemItself()
    {
        AssertNoCopy(
            new Regex(@"\b(?:ServiceNowService|ITicketLookup|ITicketValidator)\b"),
            "a page that names the ticket lookup or a ticket validator",
            "TicketGate.CheckAsync (Services/TicketGate.cs), the one place a ticket is put to the registered lookup; a module with its own ValidateTickets switch asks through its service",
            homes: [],
            allowed: [],
            homeHoldsIt: false,
            scope: InComponents);
    }

    [Fact]
    public void NoRefusalRow_IsBuiltByHand()
    {
        AssertNoCopy(
            new Regex(@"""refusedAt"""),
            "a refusal's audit fields written by hand (the \"refusedAt\" key)",
            "SelfGrantRefusalRecord.RefusalExtra(step), added to a row's own fields with SelfGrantRefusalRecord.WithRefusalFields (Services/SelfGrantRefusalRecord.cs)",
            homes: ["Services/SelfGrantRefusalRecord.cs"],
            allowed: []);
    }

    [Fact]
    public void NoService_BuildsItsOwnGraphClient()
    {
        AssertNoCopy(
            Constructed("GraphTokenClient"),
            "a Graph client built from a secret read by hand",
            "GraphClientFactory.GetClientAsync(moduleId) (Services/GraphClientFactory.cs)",
            homes: ["Services/GraphClientFactory.cs"],
            allowed:
            [
                new("Services/CloudPasswordResetService.cs", 1,
                    $"keeps its client five minutes, with its own vault-read test seam and log lines ({GraphSetupSurvey}; {Plan} ledger B7)"),
                new("Services/GraphOnPremisesSidSource.cs", 1,
                    $"another setting (the Graph Directory Read Credential), read fail-closed; the client is kept and dropped on an authorisation failure ({GraphSetupSurvey}; {Plan} ledger B7)"),
            ]);
    }

    [Fact]
    public void NoService_BuildsItsOwnPowerShellCredential()
    {
        AssertNoCopy(
            Constructed("PSCredential"),
            "a PSCredential built by hand",
            "VaultCredential.ToPSCredential(username, password, domain) (Services/ModuleCredentialService.cs)",
            homes: ["Services/ModuleCredentialService.cs"],
            allowed:
            [
                new("Services/DelineaService.cs", 1,
                    $"not a copy: Keep stores the raw user name with no domain rule, as a container for the password ({".agents/review/pscredential-survey.md"}; {Plan} ledger B8)"),
            ]);
    }

    [Fact]
    public void NoService_ImportsTheActiveDirectoryModuleByHand()
    {
        AssertNoCopy(
            AdModuleImport,
            "the ActiveDirectory module imported by hand",
            "ActiveDirectoryModuleImport.Import(ps) (Services/ActiveDirectoryModuleImport.cs)",
            homes: ["Services/ActiveDirectoryModuleImport.cs"],
            allowed:
            [
                new("Services/ADDirectorySearchService.cs", 1,
                    $"no Import-Module command: the module is loaded by the session state when the runspace opens ({RunspaceSurvey}; {Plan} ledger B9)"),
                new("Services/BitLockerLiveDirectorySearch.cs", 1,
                    $"no Import-Module command: the module is loaded by the session state when the runspace opens ({RunspaceSurvey}; {Plan} ledger B9)"),
                new("Services/PowerShellDirectoryCommands.cs", 1,
                    $"no Import-Module command: the module is loaded by the session state when the runspace opens ({RunspaceSurvey}; {Plan} ledger B9)"),
            ]);
    }

    [Fact]
    public void NoService_BuildsItsOwnDefaultRunspace()
    {
        AssertNoCopy(
            DefaultSessionState,
            "a session state built by hand",
            "DirectorySessionPool.DefaultRunspace() (Services/DirectorySessionPool.cs)",
            homes: ["Services/DirectorySessionPool.cs"],
            allowed:
            [
                new("Services/ADDirectorySearchService.cs", 1,
                    $"the ActiveDirectory module is in the session state ({RunspaceSurvey}; {Plan} ledger B9)"),
                new("Services/BitLockerLiveDirectorySearch.cs", 1,
                    $"the module is in the session state, and the runspace is opened and disposed on a failed open ({RunspaceSurvey}; {Plan} ledger B9)"),
                new("Services/PowerShellDirectoryCommands.cs", 1,
                    $"the module is in the session state, and the runspace is opened and disposed on a failed open ({RunspaceSurvey}; {Plan} ledger B9)"),
                new("Services/PowerShellWarmUp.cs", 1,
                    $"not a copy: it opens a session to warm the process, sets no policy, and is not a session any service uses ({RunspaceSurvey})"),
            ]);
    }

    [Fact]
    public void NoBulkUpload_ReadsItsCsvByHand()
    {
        AssertNoCopy(
            Constructed("CsvReader"),
            "a CSV reader built by hand",
            "BulkCsvRowLimit.ReadRowsAsync<T>(stream) (Services/BulkCsvRowLimit.cs), which reads the upload under the row cap",
            homes: ["Services/BulkCsvRowLimit.cs"],
            allowed:
            [
                new("Components/Pages/Comms10k.razor", 1, $"no row cap by design, and the raw text is kept ({".agents/review/bulk-csv-survey.md"}; {Plan} ledger B10)"),
                new("Services/ConferenceRoomService.cs", 1, $"no row cap, and skipped rows are reported ({".agents/review/bulk-csv-survey.md"}; {Plan} ledger B10)"),
                new("Services/LicensingUpdatesService.cs", 1, $"no header, bad data tolerated, read by index, no row cap ({".agents/review/bulk-csv-survey.md"}; {Plan} ledger B10)"),
                new("Services/MigrationService.cs", 1, $"the eligibility upload has no row cap ({".agents/review/bulk-csv-survey.md"}; {Plan} ledger B10)"),
            ]);
    }

    [Fact]
    public void NoService_EscapesAnLdapFilterValueItself()
    {
        AssertNoCopy(
            LdapEscape,
            "an LDAP filter value escaped by hand (a backslash, parenthesis, asterisk or NUL written as its \\5c, \\28, \\29, \\2a or \\00 escape)",
            "ProtectedPrincipalService.EscapeLdapFilter(value) (Services/ProtectedPrincipalService.cs)",
            homes: ["Services/ProtectedPrincipalService.cs"],
            allowed: []);
    }

    [Fact]
    public void NoPage_FormatsAStoredTimeToTheMinuteItself()
    {
        const string dash = "shows a dash for no time, where the shared piece shows a blank";

        AssertNoCopy(
            MinuteFormat,
            "a time put on the server's clock and formatted to the minute by hand",
            "ServerLocalTime.ToMinute(utc) (Services/ServerLocalTime.cs); for a Verify report's time, VerifyReport.LocalTime() and VerifyLastEntry.Summary()",
            homes: ["Services/ServerLocalTime.cs"],
            allowed:
            [
                new("Components/Pages/DefenderEndpointDevices.razor", 1, $"{dash} ({TimeSurvey}; {Plan} ledger B12)"),
                new("Components/Pages/IntuneDevices.razor", 3, $"{dash} ({TimeSurvey}; {Plan} ledger B12)"),
                new("Components/Pages/RiskyUsers.razor", 2, $"{dash} ({TimeSurvey}; {Plan} ledger B12)"),
                new("Services/DirectoryObjectVerifier.cs", 1,
                    $"VerifyReport.LocalTime, the one place a Verify report's time is formatted ({".agents/review/ui-verify-metadata-survey.md"}; {Plan} ledger B17)"),
                new("Services/ProtectedPrincipalVerifyActions.cs", 1,
                    $"VerifyLastEntry.Summary, the one place a stored Verify's line is built; it shows the stored text when the time cannot be read ({".agents/review/ui-verify-metadata-survey.md"}; {Plan} ledger B17)"),
            ]);
    }

    [Fact]
    public void NoPage_BuildsTheLastVerifiedLineItself()
    {
        AssertNoCopy(
            new Regex(@"Last verified\b"),
            "the \"Last verified ...\" line of a stored Verify built by hand",
            "VerifyLastEntry.Summary() (Services/ProtectedPrincipalVerifyActions.cs)",
            homes: ["Services/ProtectedPrincipalVerifyActions.cs"],
            allowed: []);
    }

    [Fact]
    public void NoService_QuotesAnODataValueItself()
    {
        // Doubling an apostrophe is also how a PowerShell or SQL literal is quoted, so only a file that builds an
        // OData "$filter" is read.
        const string whole = "its caller percent-encodes the whole filter; moving it changes the request, and waits on the check on dev";

        AssertNoCopy(
            ApostropheDoubling,
            "a value quoted by doubling its apostrophes by hand, in a file that builds an OData filter",
            "ODataLiteral.String(value) (Services/ODataLiteral.cs)",
            homes: ["Services/ODataLiteral.cs"],
            allowed:
            [
                new("Services/CloudSignInService.cs", 1, $"{whole} ({GraphLookupSurvey} E6; {Plan} ledger B13)"),
                new("Services/IntuneDeviceService.cs", 1,
                    $"quote doubling only, in a URL path key that only a GUID reaches; listed as a weaker builder, unfixed ({GraphLookupSurvey} E3; {Plan} ledger B13)"),
                new("Services/M365GroupManagementService.cs", 2,
                    $"the group search and the address lookup: {whole} ({GraphLookupSurvey} E5; {Plan} ledger B13)"),
                new("Services/RiskyUsersService.cs", 1, $"{whole} ({GraphLookupSurvey} E4; {Plan} ledger B13)"),
            ],
            scope: (_, code) => code.Contains("$filter", StringComparison.Ordinal));
    }

    [Fact]
    public void NoReader_ReadsASecretIdSettingItself()
    {
        // What is seen: a settings read whose arguments name a secret-ID setting by its key or by a constant named for
        // one, and an appsettings read of such a key. The settings page reads the stored text of the two
        // protected-principal secrets through a property, to show it, and that is not seen.
        var read = new Regex(
            @"\b(?:GetValue|TryGetValue|GetValueOrDefault)\s*\((?:[^()]|\([^()]*\))*?(?:""\w*SecretId""|\b(?:\w*Secret\w*ConfigKey|SecretIdKey)\b)"
            + @"|\[\s*""[^""\r\n]*SecretId""\s*\]");

        AssertNoCopy(
            read,
            "a secret-ID setting read out of configuration by hand",
            "ModuleConfigService.GetSecretId(moduleId, key) (Services/ModuleConfigService.cs), the one place a stored secret ID is read",
            homes: ["Services/ModuleConfigService.cs"],
            allowed:
            [
                new("Services/ProtectedPrincipalService.cs", 1,
                    $"the appsettings fallback of the directory-read secret, kept beside the resolver, which answers the stored value only ({".agents/review/secret-id-readers-survey.md"} section C)"),
            ]);
    }

    [Fact]
    public void NoReader_WritesADeclaredDefaultBesideTheCatalog()
    {
        // What a scan can tie to a setting: the default's own text, when it is no ordinary number or switch, and a
        // literal fallback on the line that names the setting. A fallback held in a constant elsewhere is not seen.
        var declared = new ModuleCatalog().GetAll()
            .SelectMany(m => m.ConfigFields.Select(f => (Module: m.Id, f.Key, f.DefaultValue)))
            .Where(f => !string.IsNullOrWhiteSpace(f.DefaultValue))
            .ToList();
        var texts = declared
            .Where(f => !int.TryParse(f.DefaultValue, out _) && !bool.TryParse(f.DefaultValue, out _))
            .Select(f => f.DefaultValue)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.True(texts.Count > 0 && declared.Count > texts.Count, "the catalog declares no text default or no other default - this scan is stale");

        var literal = @"(?:""[^""\r\n]*""|\d+|true|false)";
        var keys = string.Join("|", declared.Select(f => Regex.Escape(f.Key)).Distinct(StringComparer.Ordinal));
        var construct = new Regex(
            "(?:" + string.Join("|", texts.Select(t => "\"" + Regex.Escape(t) + "\"")) + ")"
            + @"|""(?:" + keys + @")""[^\r\n]*?(?:\?\?|\s:)\s*" + literal + @"\s*[;,)]");

        AssertNoCopy(
            construct,
            "a setting's default written again beside the catalog (the default's own text, or a literal fallback on the line that names the setting)",
            "ModuleCatalog.DefaultValue(moduleId, key), DefaultInt or DefaultBool (Modules/ModuleCatalog.cs), which read the default the module declares",
            homes: ["Modules/ModuleCatalog.cs"],
            allowed: []);
    }

    [Fact]
    public void NoPage_DrawsTheResultBannerItself()
    {
        var banner = new Regex(
            @"<div\s+class=""alert @\([^""\r\n]+\? ""alert-success"" : ""alert-danger""\) alert-dismissible"">\s*"
            + @"@[\w.?!]+\s*"
            + @"<button\s+type=""button""\s+class=""btn-close""\s+@onclick=""[^""\r\n]*""\s*>\s*</button>\s*"
            + @"</div>");

        AssertNoCopy(
            banner,
            "the dismissible success-or-failure banner drawn on the page",
            "<ResultBanner Success=\"...\" Message=\"...\" OnDismiss=\"...\" /> (Components/Shared/ResultBanner.razor)",
            homes: ["Components/Shared/ResultBanner.razor"],
            allowed: [],
            scope: InComponents);
    }

    [Fact]
    public void NoCaller_ResolvesACloudUserForProtectionItself()
    {
        AssertNoCopy(
            new Regex(@"\bResolveCloudUserAsync\s*\("),
            "a cloud user resolved for the protection check by hand",
            "ProtectedPrincipalServicing.ForCloudUserAsync(...) (Services/ProtectedPrincipalServicing.cs), the one protected-principal gate for a write to an Entra user",
            homes: ["Services/ProtectedPrincipalService.cs", "Services/ProtectedPrincipalServicing.cs"],
            allowed: []);
    }

    [Fact]
    public void NoPage_ReadsTheAuditAddressCacheByUserName()
    {
        // A row's address is taken through one method, for the account the row names: the circuit's own address first, the
        // cache keyed by user name only as its fallback. No page reads that cache itself - any mention of it outside a
        // comment counts, however it is spelled.
        AssertNoCopy(
            new Regex(@"\bGetIpForUser\b"),
            "the audit address cache read by user name on a page",
            "ClientInfo.AuditAddressFor(account), for the account the row names (Services/ClientInfoService.cs)",
            homes: ["Services/ClientInfoService.cs"],
            allowed: [],
            scope: InComponents);
    }

    [Fact]
    public void NoAdministratorMail_IsSentInTheMailboxShape()
    {
        // The mailbox-shaped administrator mail took the target, the user and the permission as three strings between
        // the action and the outcome. No sending method (one that returns a task) of any name, in any type, may take that
        // shape again - so no call of it, however spelled or wrapped, can be built - and no source writes that mail's
        // heading or its subject by hand. The audit log's permission rows take the same strings and return nothing.
        var all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        Type[] removed = [typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(string)];
        var shaped = typeof(EmailService).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(all).Select(m => (Type: t, Method: m)))
            .Where(x =>
            {
                if (!typeof(Task).IsAssignableFrom(x.Method.ReturnType))
                    return false;
                var types = x.Method.GetParameters().Select(p => p.ParameterType).ToArray();
                return types.Length >= removed.Length && types.Take(removed.Length).SequenceEqual(removed);
            })
            .Select(x => $"{x.Type.FullName}.{x.Method.Name}")
            .ToList();
        Assert.True(shaped.Count == 0,
            "The mailbox-shaped administrator mail is back (performedBy, ip, action, target, user, permission, success, ticket): "
            + string.Join(", ", shaped) + ". Send it with EmailService.SendAdminNotificationAsync(performedBy, ip, action, success, ticket, "
            + "PermissionChangeNotifier.AdminMailRows(target, user, permission), detail).");

        var rowShaped = typeof(EmailService).GetMethods().Where(m => m.Name == nameof(EmailService.SendAdminNotificationAsync)).ToList();
        Assert.True(rowShaped.Count == 1 && rowShaped[0].GetParameters().Any(p => p.ParameterType == typeof(IReadOnlyDictionary<string, string>)),
            "this scan is stale: EmailService no longer holds the one row-shaped SendAdminNotificationAsync");

        AssertNoCopy(
            new Regex(@"Permission Change Notification|\[Exchange Admin\]\s*\{"),
            "the mailbox-shaped administrator mail's heading or its subject written by hand",
            "EmailService.SendAdminNotificationAsync(performedBy, ip, action, success, ticket, details, detail) (Services/EmailService.cs), with PermissionChangeNotifier.AdminMailRows for a permission change",
            homes: [],
            allowed: [],
            homeHoldsIt: false);
    }

    [Fact]
    public void NoProcessor_ReadsAJobsAuthorizationSnapshotItself()
    {
        AssertNoCopy(
            SnapshotRead,
            "a queued job's saved authorization read back by hand",
            "JobAuthorization.Check (Services/Jobs/JobAuthorization.cs), which the job runner asks before every row; a processor that has to ask again asks it through IJobAuthorization",
            homes: ["Services/Jobs/JobAuthorization.cs", "Services/Jobs/JobAuthorizationSnapshot.cs"],
            allowed: []);
    }
}
