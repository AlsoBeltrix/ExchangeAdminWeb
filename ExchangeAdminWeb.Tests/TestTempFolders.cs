namespace ExchangeAdminWeb.Tests;

/// <summary>
/// What the suite leaves in the host's temp directory, and the only removal of it. Three shapes, directories only:
/// a run folder (<c>r</c> and 12 hex digits) or a legacy folder (32 hex digits) directly under
/// <c>&lt;temp&gt;\ExchangeAdminWebTests</c>, and <c>ExchangeAdminWebTests_</c> with 32 hex digits directly under
/// <c>&lt;temp&gt;</c>. Nothing else in the temp directory is ever enumerated or deleted.
/// </summary>
/// <remarks>
/// Every delete proves first that its full path has one of those shapes, so a wrong argument removes nothing. A failed
/// delete is swallowed and left for a later sweep: clean-up never fails a test or the run.
/// </remarks>
internal static class TestTempFolders
{
    /// <summary>The suite's folder directly under the host's temp directory.</summary>
    internal const string SuiteFolderName = "ExchangeAdminWebTests";

    /// <summary>The prefix of the suite's loose folders directly under the host's temp directory.</summary>
    internal const string LooseFolderPrefix = SuiteFolderName + "_";

    private const string RunFolderPrefix = "r";
    private const int RunFolderHexDigits = 12;
    private const int GuidHexDigits = 32;

    /// <summary>
    /// How old a leftover must be before a sweep removes it. A full run lasts under half an hour; another run in progress
    /// on the machine is never this old.
    /// </summary>
    internal static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(6);

    /// <summary>Which of the suite's shapes a path has.</summary>
    internal enum Shape
    {
        None,
        Run,
        Legacy,
        Loose,
    }

    /// <summary>A new run folder's name.</summary>
    internal static string NewRunFolderName() => RunFolderPrefix + Guid.NewGuid().ToString("N")[..RunFolderHexDigits];

    /// <summary>
    /// Makes a run folder of a name nothing has yet under <paramref name="suiteRoot"/> and answers it; null when the name
    /// is taken, and the run goes without one.
    /// </summary>
    internal static string? MakeRunFolder(string suiteRoot, Func<string>? newName = null)
    {
        var run = Path.Combine(suiteRoot, (newName ?? NewRunFolderName)());
        if (Directory.Exists(run) || File.Exists(run))
            return null;

        Directory.CreateDirectory(run);
        return run;
    }

    /// <summary>
    /// The shape of <paramref name="path"/> under <paramref name="hostTemp"/>: an existing directory, not a link, with one
    /// of the suite's exact names in its one place; anything else is <see cref="Shape.None"/>.
    /// </summary>
    internal static Shape ShapeOf(string hostTemp, string path)
    {
        try
        {
            var temp = Full(hostTemp);
            var full = Full(path);
            var parent = Path.GetDirectoryName(full);
            var name = Path.GetFileName(full);
            if (parent is null || name.Length == 0)
                return Shape.None;

            var info = new DirectoryInfo(full);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return Shape.None;

            if (SamePath(parent, Path.Combine(temp, SuiteFolderName)))
            {
                if (name.Length == RunFolderPrefix.Length + RunFolderHexDigits
                    && name.StartsWith(RunFolderPrefix, StringComparison.Ordinal) && IsHex(name[RunFolderPrefix.Length..]))
                    return Shape.Run;

                return name.Length == GuidHexDigits && IsHex(name) ? Shape.Legacy : Shape.None;
            }

            return SamePath(parent, temp)
                && name.Length == LooseFolderPrefix.Length + GuidHexDigits
                && name.StartsWith(LooseFolderPrefix, StringComparison.OrdinalIgnoreCase)
                && IsHex(name[LooseFolderPrefix.Length..])
                ? Shape.Loose
                : Shape.None;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException
            or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Shape.None;
        }
    }

    /// <summary>
    /// Removes the suite's folders under <paramref name="hostTemp"/> last touched before <paramref name="olderThanUtc"/>,
    /// <paramref name="keep"/> aside. A failed delete is skipped.
    /// </summary>
    internal static void Sweep(string hostTemp, DateTime olderThanUtc, string? keep = null, Action<string>? delete = null)
    {
        delete ??= DeleteFolder;
        foreach (var entry in Candidates(hostTemp))
        {
            try
            {
                if (ShapeOf(hostTemp, entry) == Shape.None || (keep is not null && SamePath(entry, keep)))
                    continue;

                var info = new DirectoryInfo(entry);
                var newest = info.CreationTimeUtc > info.LastWriteTimeUtc ? info.CreationTimeUtc : info.LastWriteTimeUtc;
                if (newest >= olderThanUtc)
                    continue;

                delete(entry);
            }
            catch
            {
                // Left for a later sweep.
            }
        }
    }

    /// <summary>
    /// Removes the run's own folder at its end, when it is a run folder under <paramref name="hostTemp"/>, trying a few
    /// times while a handle lets go. Answers whether it is gone; a failure is left for a later sweep.
    /// </summary>
    internal static bool RemoveRunFolder(string hostTemp, string runFolder, Action<string>? delete = null, int attempts = 3)
    {
        delete ??= DeleteFolder;
        if (ShapeOf(hostTemp, runFolder) != Shape.Run)
            return false;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                delete(runFolder);
                return !Directory.Exists(runFolder);
            }
            catch
            {
                if (attempt < attempts)
                    Thread.Sleep(250);
            }
        }

        return false;
    }

    private static void DeleteFolder(string path) => Directory.Delete(path, recursive: true);

    /// <summary>The directories of the places the shapes live, read one at a time; a failed enumeration ends its list.</summary>
    private static IEnumerable<string> Candidates(string hostTemp)
    {
        var suiteRoot = Path.Combine(hostTemp, SuiteFolderName);
        foreach (var entry in Read(() => Directory.EnumerateDirectories(suiteRoot)))
            yield return entry;

        foreach (var entry in Read(() => Directory.EnumerateDirectories(hostTemp, LooseFolderPrefix + "*")))
            yield return entry;
    }

    private static IEnumerable<string> Read(Func<IEnumerable<string>> enumerate)
    {
        IEnumerator<string> items;
        try
        {
            items = enumerate().GetEnumerator();
        }
        catch
        {
            yield break;
        }

        using (items)
        {
            while (true)
            {
                string current;
                try
                {
                    if (!items.MoveNext())
                        yield break;
                    current = items.Current;
                }
                catch
                {
                    yield break;
                }

                yield return current;
            }
        }
    }

    private static bool IsHex(string text) => text.Length > 0 && text.All(Uri.IsHexDigit);

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SamePath(string a, string b) => string.Equals(Full(a), Full(b), StringComparison.OrdinalIgnoreCase);
}
