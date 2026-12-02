namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The suite's clean-up of its own temp folders, run against a stand-in temp directory this class makes - never the
/// host's: old leftovers of the two shapes go, recent ones stay, nothing else is touched, and a delete that fails is
/// passed over.
/// </summary>
public sealed class TestTempFoldersTests : IDisposable
{
    private static readonly DateTime Old = DateTime.UtcNow - TimeSpan.FromHours(30);

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private string HostTemp => _dir.Path;

    private string SuiteRoot => Path.Combine(HostTemp, TestTempFolders.SuiteFolderName);

    private static string Folder(string path, bool old)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "exchangeadmin.db"), "x");
        if (old)
            Age(path);
        return path;
    }

    private static string AFile(string path, bool old)
    {
        File.WriteAllText(path, "x");
        if (old)
            Age(path);
        return path;
    }

    private static void Age(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.SetCreationTimeUtc(path, Old);
            Directory.SetLastWriteTimeUtc(path, Old);
        }
        else
        {
            File.SetCreationTimeUtc(path, Old);
            File.SetLastWriteTimeUtc(path, Old);
        }
    }

    private static bool Exists(string path) => Directory.Exists(path) || File.Exists(path);

    private static DateTime Cutoff => DateTime.UtcNow - TestTempFolders.LeftoverAge;

    [Fact]
    public void TheProcessTemp_IsThisRunsOwnFolder_DirectlyUnderTheSuiteFolder()
    {
        var hostTemp = TestTempRun.HostTemp;
        var run = TestTempRun.RunFolder;
        Assert.NotNull(hostTemp);
        Assert.NotNull(run);

        Assert.Equal(run, Path.GetDirectoryName(Path.Combine(Path.GetTempPath(), "probe")), ignoreCase: true);
        Assert.True(TestTempFolders.IsSuiteEntry(hostTemp, run));
        Assert.StartsWith(run + Path.DirectorySeparatorChar, _dir.Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ASweep_RemovesOldEntriesOfBothShapes_AndKeepsRecentOnes()
    {
        var oldUnderRoot = Folder(Path.Combine(SuiteRoot, Guid.NewGuid().ToString("N")), old: true);
        var oldFileUnderRoot = AFile(Path.Combine(SuiteRoot, "leftover.tmp"), old: true);
        var oldLoose = Folder(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + Guid.NewGuid().ToString("N")), old: true);
        var recentUnderRoot = Folder(Path.Combine(SuiteRoot, Guid.NewGuid().ToString("N")), old: false);
        var recentLoose = Folder(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + Guid.NewGuid().ToString("N")), old: false);

        var removed = TestTempFolders.Sweep(HostTemp, Cutoff);

        Assert.Equal(3, removed);
        Assert.False(Exists(oldUnderRoot));
        Assert.False(Exists(oldFileUnderRoot));
        Assert.False(Exists(oldLoose));
        Assert.True(Directory.Exists(recentUnderRoot));
        Assert.True(Directory.Exists(recentLoose));
        Assert.True(Directory.Exists(SuiteRoot));
    }

    [Fact]
    public void ASweep_NeverTouchesAnOldEntryOutsideTheTwoShapes()
    {
        Directory.CreateDirectory(SuiteRoot);
        var otherFolder = Folder(Path.Combine(HostTemp, "SomeoneElses_" + Guid.NewGuid().ToString("N")), old: true);
        var otherFile = AFile(Path.Combine(HostTemp, "ExchangeAdminWebTests_file.tmp"), old: true);
        var bareNamePrefix = Folder(Path.Combine(HostTemp, "ExchangeAdminWebTestsX"), old: true);
        var nested = Folder(Path.Combine(SuiteRoot, "old-parent", "child"), old: true);
        Age(Path.Combine(SuiteRoot, "old-parent"));
        var nestedLoose = Folder(
            Path.Combine(HostTemp, "elsewhere", TestTempFolders.LooseFolderPrefix + Guid.NewGuid().ToString("N")), old: true);
        Age(SuiteRoot);

        var removed = TestTempFolders.Sweep(HostTemp, Cutoff, delete: path =>
        {
            Assert.True(TestTempFolders.IsSuiteEntry(HostTemp, path), path + " is outside the suite's shapes");
            Directory.Delete(path, recursive: true);
        });

        Assert.Equal(1, removed);
        Assert.True(Directory.Exists(otherFolder));
        Assert.True(File.Exists(otherFile));
        Assert.True(Directory.Exists(bareNamePrefix));
        Assert.True(Directory.Exists(nestedLoose));
        Assert.True(Directory.Exists(SuiteRoot));
        Assert.False(Directory.Exists(nested));
    }

    [Theory]
    [InlineData(@"ExchangeAdminWebTests\abc", true)]
    [InlineData(@"ExchangeAdminWebTests\abc\def", false)]
    [InlineData(@"ExchangeAdminWebTests", false)]
    [InlineData(@"ExchangeAdminWebTests\..\other", false)]
    [InlineData(@"ExchangeAdminWebTests_", false)]
    [InlineData(@"other\ExchangeAdminWebTests\abc", false)]
    [InlineData(@"ExchangeAdminWebTestsabc", false)]
    public void TheShapeCheck_AcceptsOnlyTheSuitesEntries(string relative, bool expected)
    {
        Assert.Equal(expected, TestTempFolders.IsSuiteEntry(HostTemp, Path.Combine(HostTemp, relative)));
    }

    [Fact]
    public void TheShapeCheck_AcceptsALooseFolder_AndNotALooseFile_NorOneDeeperDown()
    {
        var folder = Folder(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + "a"), old: false);
        var file = AFile(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + "b"), old: false);
        var deeper = Folder(Path.Combine(HostTemp, "elsewhere", TestTempFolders.LooseFolderPrefix + "c"), old: false);

        Assert.True(TestTempFolders.IsSuiteEntry(HostTemp, folder));
        Assert.False(TestTempFolders.IsSuiteEntry(HostTemp, file));
        Assert.False(TestTempFolders.IsSuiteEntry(HostTemp, deeper));
    }

    [Fact]
    public void ASweepWhoseDeleteFails_SwallowsIt_AndStillRemovesTheRest()
    {
        var failing = Folder(Path.Combine(SuiteRoot, "a-" + Guid.NewGuid().ToString("N")), old: true);
        var second = Folder(Path.Combine(SuiteRoot, "b-" + Guid.NewGuid().ToString("N")), old: true);
        var loose = Folder(Path.Combine(HostTemp, TestTempFolders.LooseFolderPrefix + Guid.NewGuid().ToString("N")), old: true);

        var removed = TestTempFolders.Sweep(HostTemp, Cutoff, delete: path =>
        {
            if (string.Equals(path, failing, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The process cannot access the file because it is being used by another process.");
            Directory.Delete(path, recursive: true);
        });

        Assert.Equal(2, removed);
        Assert.True(Directory.Exists(failing));
        Assert.False(Directory.Exists(second));
        Assert.False(Directory.Exists(loose));
    }

    [Fact]
    public void ASweep_KeepsTheRunsOwnFolder_HoweverOld()
    {
        var own = Folder(Path.Combine(SuiteRoot, "r" + Guid.NewGuid().ToString("N")[..12]), old: true);

        Assert.Equal(0, TestTempFolders.Sweep(HostTemp, Cutoff, keep: own));
        Assert.True(Directory.Exists(own));
    }

    [Fact]
    public void ASweepOfATempDirectoryWithNoSuiteFolders_RemovesNothing()
    {
        var other = Folder(Path.Combine(HostTemp, "unrelated"), old: true);

        Assert.Equal(0, TestTempFolders.Sweep(HostTemp, Cutoff));
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void TheEndOfRunRemoval_RemovesTheRunsFolder_HoweverRecent()
    {
        var run = Folder(Path.Combine(SuiteRoot, "r" + Guid.NewGuid().ToString("N")[..12]), old: false);
        Folder(Path.Combine(run, TestTempFolders.SuiteFolderName, Guid.NewGuid().ToString("N")), old: false);
        var neighbour = Folder(Path.Combine(SuiteRoot, Guid.NewGuid().ToString("N")), old: false);

        Assert.True(TestTempFolders.RemoveRunFolder(HostTemp, run));
        Assert.False(Directory.Exists(run));
        Assert.True(Directory.Exists(neighbour));
    }

    [Fact]
    public void TheEndOfRunRemoval_RefusesAFolderOutsideTheTwoShapes()
    {
        var outside = Folder(Path.Combine(HostTemp, "not-the-suites"), old: false);
        var deeper = Folder(Path.Combine(SuiteRoot, "run", "inner"), old: false);
        var calls = 0;

        Assert.False(TestTempFolders.RemoveRunFolder(HostTemp, outside, _ => calls++));
        Assert.False(TestTempFolders.RemoveRunFolder(HostTemp, deeper, _ => calls++));
        Assert.False(TestTempFolders.RemoveRunFolder(HostTemp, SuiteRoot, _ => calls++));

        Assert.Equal(0, calls);
        Assert.True(Directory.Exists(outside));
        Assert.True(Directory.Exists(deeper));
    }

    [Fact]
    public void TheEndOfRunRemoval_SwallowsAFailingDelete_AfterItsAttempts()
    {
        var run = Folder(Path.Combine(SuiteRoot, "r" + Guid.NewGuid().ToString("N")[..12]), old: false);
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
