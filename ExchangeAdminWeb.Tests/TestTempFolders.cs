namespace ExchangeAdminWeb.Tests;

/// <summary>
/// What the suite leaves in the host's temp directory, and the only removal of it: entries directly under
/// <c>&lt;temp&gt;\ExchangeAdminWebTests</c> and folders named <c>ExchangeAdminWebTests_*</c> directly under
/// <c>&lt;temp&gt;</c>. Nothing else in the temp directory is ever enumerated or deleted.
/// </summary>
/// <remarks>
/// Every delete proves first that its full path has one of those two shapes, so a wrong argument removes nothing. A
/// failed delete is swallowed and left for a later sweep: clean-up never fails a test or the run.
/// </remarks>
internal static class TestTempFolders
{
    /// <summary>The suite's folder directly under the host's temp directory.</summary>
    internal const string SuiteFolderName = "ExchangeAdminWebTests";

    /// <summary>The prefix of the suite's loose folders directly under the host's temp directory.</summary>
    internal const string LooseFolderPrefix = SuiteFolderName + "_";

    /// <summary>
    /// How old a leftover must be before a sweep removes it. A full run lasts under half an hour; another run in progress
    /// on the machine is never this old.
    /// </summary>
    internal static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(6);

    /// <summary>
    /// Whether <paramref name="path"/> is an entry directly under <c>&lt;hostTemp&gt;\ExchangeAdminWebTests</c>, or a folder
    /// named <c>ExchangeAdminWebTests_*</c> directly under <paramref name="hostTemp"/> - the only things the suite removes.
    /// </summary>
    internal static bool IsSuiteEntry(string hostTemp, string path)
    {
        try
        {
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostTemp));
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var parent = Path.GetDirectoryName(full);
            var name = Path.GetFileName(full);
            if (parent is null || string.IsNullOrEmpty(name))
                return false;

            if (SamePath(parent, Path.Combine(temp, SuiteFolderName)))
                return true;

            return SamePath(parent, temp)
                && name.Length > LooseFolderPrefix.Length
                && name.StartsWith(LooseFolderPrefix, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(full);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes the suite's entries under <paramref name="hostTemp"/> last touched before <paramref name="olderThanUtc"/>,
    /// <paramref name="keep"/> and links aside, and answers how many it removed. A failed delete is skipped.
    /// </summary>
    internal static int Sweep(string hostTemp, DateTime olderThanUtc, string? keep = null, Action<string>? delete = null)
    {
        delete ??= DeleteEntry;
        var removed = 0;
        foreach (var entry in Candidates(hostTemp))
        {
            try
            {
                if (!IsSuiteEntry(hostTemp, entry) || (keep is not null && SamePath(entry, keep)))
                    continue;

                var info = new FileInfo(entry);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;

                var newest = info.CreationTimeUtc > info.LastWriteTimeUtc ? info.CreationTimeUtc : info.LastWriteTimeUtc;
                if (newest >= olderThanUtc)
                    continue;

                delete(entry);
                removed++;
            }
            catch
            {
                // Left for a later sweep.
            }
        }

        return removed;
    }

    /// <summary>
    /// Removes the run's own folder at its end, when it has one of the suite's shapes under <paramref name="hostTemp"/>,
    /// trying a few times while a handle lets go. Answers whether it is gone; a failure is left for a later sweep.
    /// </summary>
    internal static bool RemoveRunFolder(string hostTemp, string runFolder, Action<string>? delete = null, int attempts = 3)
    {
        delete ??= DeleteEntry;
        try
        {
            if (!IsSuiteEntry(hostTemp, runFolder))
                return false;
        }
        catch
        {
            return false;
        }

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (!Directory.Exists(runFolder))
                    return true;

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

    private static void DeleteEntry(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else
            File.Delete(path);
    }

    /// <summary>The entries of the two shapes, read one at a time; an enumeration that fails ends that shape's list.</summary>
    private static IEnumerable<string> Candidates(string hostTemp)
    {
        var suiteRoot = Path.Combine(hostTemp, SuiteFolderName);
        foreach (var entry in Read(() => Directory.EnumerateFileSystemEntries(suiteRoot)))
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

    private static bool SamePath(string a, string b) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            StringComparison.OrdinalIgnoreCase);
}
