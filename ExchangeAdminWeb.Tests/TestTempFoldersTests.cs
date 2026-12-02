namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The suite's clean-up of its own temp folders, run against a stand-in temp directory this class makes - never the
/// host's. Every sweep is handed a delete that records each path it is given, and the test asserts that exact set once
/// the sweep has returned.
/// </summary>
public sealed class TestTempFoldersTests : IDisposable
{
    private static readonly DateTime Old = DateTime.UtcNow - TimeSpan.FromHours(30);

    private readonly TempDir _dir = new();
    private readonly List<string> _deleted = [];

    public void Dispose() => _dir.Dispose();

    private string HostTemp => _dir.Path;

    private string SuiteRoot => Path.Combine(HostTemp, TestTempFolders.SuiteFolderName);

    private static string Hex32() => Guid.NewGuid().ToString("N");

    private static string Folder(string path, bool old = true)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "exchangeadmin.db"), "x");
        if (old)
        {
            Directory.SetCreationTimeUtc(path, Old);
            Directory.SetLastWriteTimeUtc(path, Old);
        }

        return path;
    }

    private static string AFile(string path)
    {
        File.WriteAllText(path, "x");
        File.SetCreationTimeUtc(path, Old);
        File.SetLastWriteTimeUtc(path, Old);
        return path;
    }

    private static DateTime Cutoff => DateTime.UtcNow - TestTempFolders.LeftoverAge;

    /// <summary>Records the path, then deletes it.</summary>
    private void Record(string path)
    {
        _deleted.Add(path);
        Directory.Delete(path, recursive: true);
    }

    private void AssertDeleted(params string[] expected)
    {
        string Names(IEnumerable<string> paths) => string.Join(" | ", paths
            .Select(p => Path.GetRelativePath(HostTemp, p)).Order(StringComparer.OrdinalIgnoreCase));

        var want = Names(expected);
        var got = Names(_deleted);
        Assert.True(string.Equals(want, got, StringComparison.OrdinalIgnoreCase), $"deleted [{got}], expected [{want}]");
    }

    [Fact]
    public void TheProcessTemp_IsExactlyTheRunFolderWhereTheRedirectTook_AndOtherwiseAsItWas()
    {
        var run = TestTempRun.RunFolder;
        if (run is not null)
        {
            var hostTemp = TestTempRun.HostTemp;
            Assert.NotNull(hostTemp);
            Assert.Equal(run, Path.GetDirectoryName(Path.Combine(Path.GetTempPath(), "probe")), ignoreCase: true);
            Assert.Equal(Path.Combine(hostTemp, TestTempFolders.SuiteFolderName), Path.GetDirectoryName(run), ignoreCase: true);
            Assert.Equal(TestTempFolders.Shape.Run, TestTempFolders.ShapeOf(hostTemp, run));
        }
        else
        {
            Assert.Equal(TestTempRun.OriginalTmp, Environment.GetEnvironmentVariable("TMP"));
            Assert.Equal(TestTempRun.OriginalTemp, Environment.GetEnvironmentVariable("TEMP"));
            Assert.True(TestTempRun.AttemptedFolder is null || !Directory.Exists(TestTempRun.AttemptedFolder));
        }
    }

    [Fact]
    public void ARedirectTheProcessTempDoesNotAnswer_PutsBothVariablesBack_AndLeavesNoFolder()
    {
        var environment = new StandInEnvironment();

        var redirect = TempRedirect.Start(HostTemp, environment.Get, environment.Set, () => @"C:\elsewhere");

        Assert.Null(redirect.RunFolder);
        Assert.NotNull(redirect.Attempted);
        Assert.True(environment.PutBack, $"TMP={environment.Get("TMP")} TEMP={environment.Get("TEMP")}");
        Assert.False(Directory.Exists(redirect.Attempted));
    }

    [Fact]
    public void ASweep_RemovesOldFoldersOfTheThreeShapes_AndKeepsRecentOnes()
    {
        var run = Folder(Path.Combine(SuiteRoot, TestTempFolders.NewRunFolderName()));
        var legacy = Folder(Path.Combine(SuiteRoot, Hex32()));
        var loose = Folder(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + Hex32()));
        Folder(Path.Combine(SuiteRoot, Hex32()), old: false);
        Folder(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + Hex32()), old: false);

        TestTempFolders.Sweep(HostTemp, Cutoff, delete: Record, cancel: TestContext.Current.CancellationToken);

        AssertDeleted(run, legacy, loose);
    }

    [Fact]
    public void ASweep_TouchesNoOtherName_AndNoFile()
    {
        Folder(Path.Combine(SuiteRoot, "abc"));
        Folder(Path.Combine(SuiteRoot, Hex32()[..31]));
        Folder(Path.Combine(SuiteRoot, Hex32() + "0"));
        Folder(Path.Combine(SuiteRoot, "z" + Hex32()[..31]));
        Folder(Path.Combine(SuiteRoot, "q" + Hex32()[..12]));
        AFile(Path.Combine(SuiteRoot, Hex32()));
        AFile(Path.Combine(SuiteRoot, TestTempFolders.NewRunFolderName()));
        Folder(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + "Backup"));
        Folder(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix));
        Folder(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + Hex32()[..31] + "g"));
        Folder(Path.Combine(HostTemp, "ExchangeAdminWebTestsX" + Hex32()));
        AFile(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + Hex32()));
        Folder(Path.Combine(HostTemp, "elsewhere", TestTempFolders.LooseFolderPrefix + Hex32()));
        Folder(Path.Combine(SuiteRoot, Hex32() + "-parent", Hex32()));

        TestTempFolders.Sweep(HostTemp, DateTime.UtcNow.AddMinutes(1), delete: Record, cancel: TestContext.Current.CancellationToken);

        AssertDeleted();
    }

    /// <summary>Makes <paramref name="link"/> a junction to <paramref name="target"/>; a junction that cannot be made fails the test.</summary>
    private static void Junction(string link, string target)
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var made = System.Diagnostics.Process.Start(start)!;
        made.StandardOutput.ReadToEnd();
        made.StandardError.ReadToEnd();
        made.WaitForExit();

        Assert.True(made.ExitCode == 0 && new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint),
            "The junction could not be made: " + link);
    }

    [Fact]
    public void ALocationThatIsNotPlainlyLocal_IsNotTrusted()
    {
        Directory.CreateDirectory(SuiteRoot);
        Assert.True(TestTempFolders.IsTrustedLocation(HostTemp));

        Assert.False(TestTempFolders.IsTrustedLocation("relative-temp"));
        Assert.False(TestTempFolders.IsTrustedLocation(@"\\server\share\temp"));
        Assert.False(TestTempFolders.IsTrustedLocation(@"\\?\" + HostTemp));
        Assert.False(TestTempFolders.IsTrustedLocation(Path.GetPathRoot(HostTemp)!));
        Assert.False(TestTempFolders.IsTrustedLocation(Path.Combine(HostTemp, "missing")));

        var suiteIsAFile = Folder(Path.Combine(HostTemp, "file-case"), old: false);
        AFile(Path.Combine(suiteIsAFile, TestTempFolders.SuiteFolderName));
        Assert.False(TestTempFolders.IsTrustedLocation(suiteIsAFile));
    }

    [Fact]
    public void ASuiteFolderThatIsAJunction_IsNeitherSweptNorRemovedFrom()
    {
        var target = Folder(Path.Combine(HostTemp, "linked-target"), old: false);
        var sentinel = Folder(Path.Combine(target, Hex32()));
        var run = Folder(Path.Combine(target, TestTempFolders.NewRunFolderName()));
        var temp = Folder(Path.Combine(HostTemp, "host"), old: false);
        Junction(Path.Combine(temp, TestTempFolders.SuiteFolderName), target);

        TestTempFolders.Sweep(temp, DateTime.UtcNow.AddMinutes(1), delete: Record, cancel: TestContext.Current.CancellationToken);
        var removed = TestTempFolders.RemoveRunFolder(
            temp, Path.Combine(temp, TestTempFolders.SuiteFolderName, Path.GetFileName(run)), Record);

        AssertDeleted();
        Assert.False(removed);
        Assert.False(TestTempFolders.IsTrustedLocation(temp));
        Assert.True(File.Exists(Path.Combine(sentinel, "exchangeadmin.db")));
        Assert.True(File.Exists(Path.Combine(run, "exchangeadmin.db")));
    }

    [Fact]
    public void ASuiteShapedEntryThatIsAJunction_IsNeitherSweptNorRemoved()
    {
        var target = Folder(Path.Combine(HostTemp, "leaf-target"), old: false);
        var sentinel = Folder(Path.Combine(target, Hex32()));
        Directory.CreateDirectory(SuiteRoot);
        var legacy = Path.Combine(SuiteRoot, Hex32());
        var run = Path.Combine(SuiteRoot, TestTempFolders.NewRunFolderName());
        var loose = Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + Hex32());
        Junction(legacy, target);
        Junction(run, target);
        Junction(loose, target);

        TestTempFolders.Sweep(HostTemp, DateTime.UtcNow.AddMinutes(1), delete: Record, cancel: TestContext.Current.CancellationToken);
        var removed = TestTempFolders.RemoveRunFolder(HostTemp, run, Record);

        AssertDeleted();
        Assert.False(removed);
        Assert.True(File.Exists(Path.Combine(sentinel, "exchangeadmin.db")));
    }

    [Fact]
    public void AHostTempThatIsAJunction_IsNotSwept()
    {
        var target = Folder(Path.Combine(HostTemp, "linked-temp"), old: false);
        var sentinel = Folder(Path.Combine(target, TestTempFolders.LooseFolderPrefix + Hex32()));
        var temp = Path.Combine(HostTemp, "host-link");
        Junction(temp, target);

        TestTempFolders.Sweep(temp, DateTime.UtcNow.AddMinutes(1), delete: Record, cancel: TestContext.Current.CancellationToken);

        AssertDeleted();
        Assert.True(File.Exists(Path.Combine(sentinel, "exchangeadmin.db")));
        Assert.False(TestTempFolders.IsTrustedLocation(temp));
    }

    [Fact]
    public void ARunFolder_IsMadeOnlyUnderANameNothingHasYet()
    {
        var taken = Folder(Path.Combine(SuiteRoot, TestTempFolders.NewRunFolderName()), old: false);
        var name = Path.GetFileName(taken);

        Assert.Null(TestTempFolders.MakeRunFolder(SuiteRoot, () => name));
        Assert.True(File.Exists(Path.Combine(taken, "exchangeadmin.db")));

        var made = TestTempFolders.MakeRunFolder(SuiteRoot);
        Assert.NotNull(made);
        Assert.Equal(TestTempFolders.Shape.Run, TestTempFolders.ShapeOf(HostTemp, made));
    }

    [Fact]
    public void AnOldRunFolderWhoseLeaseIsHeld_Survives_AndIsSweptOnceTheLeaseIsClosed()
    {
        var run = Folder(Path.Combine(SuiteRoot, TestTempFolders.NewRunFolderName()));
        var lease = TestTempFolders.TakeLease(run);
        Assert.NotNull(lease);

        using (lease)
        {
            TestTempFolders.Sweep(HostTemp, DateTime.UtcNow.AddMinutes(1), delete: Record, cancel: TestContext.Current.CancellationToken);
            AssertDeleted();
        }

        TestTempFolders.Sweep(HostTemp, DateTime.UtcNow.AddMinutes(1), delete: Record, cancel: TestContext.Current.CancellationToken);
        AssertDeleted(run);
    }

    [Fact]
    public void ASweep_StopsBetweenEntries_OnceCancelled()
    {
        Folder(Path.Combine(SuiteRoot, Hex32()));
        Folder(Path.Combine(SuiteRoot, Hex32()));
        Folder(Path.Combine(SuiteRoot, Hex32()));
        using var stop = new CancellationTokenSource();

        TestTempFolders.Sweep(HostTemp, Cutoff, delete: path =>
        {
            Record(path);
            stop.Cancel();
        }, cancel: stop.Token);

        Assert.Single(_deleted);
    }

    [Fact]
    public void ASweepWhoseDeleteFails_SwallowsIt_AndStillRemovesTheRest()
    {
        var failing = Folder(Path.Combine(SuiteRoot, Hex32()));
        var second = Folder(Path.Combine(SuiteRoot, Hex32()));
        var loose = Folder(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + Hex32()));

        TestTempFolders.Sweep(HostTemp, Cutoff, delete: path =>
        {
            if (string.Equals(path, failing, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The process cannot access the file because it is being used by another process.");
            Record(path);
        }, cancel: TestContext.Current.CancellationToken);

        AssertDeleted(second, loose);
        Assert.True(Directory.Exists(failing));
    }

    [Fact]
    public void ASweep_KeepsTheRunsOwnFolder_HoweverOld()
    {
        var own = Folder(Path.Combine(SuiteRoot, TestTempFolders.NewRunFolderName()));

        TestTempFolders.Sweep(HostTemp, Cutoff, keep: own, delete: Record, cancel: TestContext.Current.CancellationToken);

        AssertDeleted();
        Assert.True(Directory.Exists(own));
    }

    /// <summary>A process environment of two variables, whose writes can be made to fail.</summary>
    private sealed class StandInEnvironment
    {
        public const string Tmp = @"C:\stand-in\tmp";
        public const string Temp = @"C:\stand-in\temp";

        public Dictionary<string, string?> Values { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            ["TMP"] = Tmp,
            ["TEMP"] = Temp,
        };

        public Func<string, string?, bool> Fails { get; set; } = (_, _) => false;

        public string? Get(string name) => Values.TryGetValue(name, out var value) ? value : null;

        public void Set(string name, string? value)
        {
            if (Fails(name, value))
                throw new InvalidOperationException("The stand-in refused to set " + name + ".");
            Values[name] = value;
        }

        public string? Answered() => Get("TMP") ?? Get("TEMP");

        public bool PutBack => Get("TMP") == Tmp && Get("TEMP") == Temp;
    }

    private TempRedirect StartRedirect(StandInEnvironment environment) =>
        TempRedirect.Start(HostTemp, environment.Get, environment.Set, environment.Answered);

    [Fact]
    public void ARedirect_PointsBothVariablesAtItsLeasedFolder_AndItsEnd_RunsOnce_PutsBothBack_AndRemovesTheFolder()
    {
        var environment = new StandInEnvironment();
        var redirect = StartRedirect(environment);
        var run = redirect.RunFolder;

        Assert.NotNull(run);
        Assert.Equal(run, environment.Get("TMP"));
        Assert.Equal(run, environment.Get("TEMP"));
        Assert.Throws<IOException>(() => File.Open(Path.Combine(run, TestTempFolders.LeaseFileName), FileMode.Open));

        var ends = 0;
        redirect.End(() => ends++);
        redirect.End(() => ends++);

        Assert.Equal(1, ends);
        Assert.True(environment.PutBack);
        Assert.False(Directory.Exists(run));
    }

    [Fact]
    public void ARedirectWhoseSecondAssignmentFails_PutsTheFirstBack_AndLeavesNoFolder()
    {
        var environment = new StandInEnvironment
        {
            Fails = (name, value) => name == "TEMP" && value != StandInEnvironment.Temp,
        };

        var redirect = StartRedirect(environment);

        Assert.Null(redirect.RunFolder);
        Assert.NotNull(redirect.Attempted);
        Assert.True(environment.PutBack, $"TMP={environment.Get("TMP")} TEMP={environment.Get("TEMP")}");
        Assert.False(Directory.Exists(redirect.Attempted));
    }

    [Fact]
    public void AnEndWhoseFirstRestoreFails_StillPutsTheOtherBack_AndKeepsTheFolder()
    {
        var environment = new StandInEnvironment();
        var redirect = StartRedirect(environment);
        var run = redirect.RunFolder;
        Assert.NotNull(run);

        environment.Fails = (name, value) => name == "TMP" && value == StandInEnvironment.Tmp;
        redirect.End(() => { });

        Assert.Equal(StandInEnvironment.Temp, environment.Get("TEMP"));
        Assert.Equal(run, environment.Get("TMP"));
        Assert.True(Directory.Exists(run), "the folder TMP still points at was removed");
    }

    [Fact]
    public void TheEndOfRunRemoval_RemovesTheRunsFolder_HoweverRecent()
    {
        var run = Folder(Path.Combine(SuiteRoot, TestTempFolders.NewRunFolderName()), old: false);
        Folder(Path.Combine(run, TestTempFolders.SuiteFolderName, Hex32()), old: false);
        var neighbour = Folder(Path.Combine(SuiteRoot, Hex32()), old: false);

        Assert.True(TestTempFolders.RemoveRunFolder(HostTemp, run));
        Assert.False(Directory.Exists(run));
        Assert.True(Directory.Exists(neighbour));
    }

    [Fact]
    public void TheEndOfRunRemoval_RefusesAnythingButARunFolder()
    {
        var outside = Folder(Path.Combine(HostTemp, "not-the-suites"), old: false);
        var legacy = Folder(Path.Combine(SuiteRoot, Hex32()), old: false);
        var deeper = Folder(Path.Combine(SuiteRoot, TestTempFolders.NewRunFolderName(), TestTempFolders.NewRunFolderName()), old: false);
        var file = AFile(Path.Combine(SuiteRoot, TestTempFolders.NewRunFolderName()));

        Assert.False(TestTempFolders.RemoveRunFolder(HostTemp, file, Record));
        Assert.False(TestTempFolders.RemoveRunFolder(HostTemp, outside, Record));
        Assert.False(TestTempFolders.RemoveRunFolder(HostTemp, legacy, Record));
        Assert.False(TestTempFolders.RemoveRunFolder(HostTemp, deeper, Record));
        Assert.False(TestTempFolders.RemoveRunFolder(HostTemp, SuiteRoot, Record));

        AssertDeleted();
    }

    [Fact]
    public void TheEndOfRunRemoval_SwallowsAFailingDelete_AfterItsAttempts()
    {
        var run = Folder(Path.Combine(SuiteRoot, TestTempFolders.NewRunFolderName()), old: false);
        var calls = 0;

        var gone = TestTempFolders.RemoveRunFolder(HostTemp, run, _ =>
        {
            calls++;
            throw new UnauthorizedAccessException("Access to the path is denied.");
        }, attempts: 2);

        Assert.False(gone);
        Assert.Equal(2, calls);
        Assert.True(Directory.Exists(run));
    }
}
