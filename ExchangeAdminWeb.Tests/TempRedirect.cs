namespace ExchangeAdminWeb.Tests;

/// <summary>
/// One run's redirect of the process's <c>TMP</c> and <c>TEMP</c> to a run folder of its own, and its undoing. The
/// environment is reached through the delegates handed in, so a test can make any step of it fail.
/// </summary>
/// <remarks>
/// The folder is removed only when both variables are known to hold their old values again: while either may still
/// point into it, it is left for a later sweep. The end runs at most once.
/// </remarks>
internal sealed class TempRedirect
{
    private readonly string _hostTemp;
    private readonly Func<string, string?> _get;
    private readonly Action<string, string?> _set;
    private string? _tmp;
    private string? _temp;
    private FileStream? _lease;
    private bool _read;
    private int _ended;

    private TempRedirect(string hostTemp, Func<string, string?> get, Action<string, string?> set)
    {
        _hostTemp = hostTemp;
        _get = get;
        _set = set;
    }

    /// <summary>The run folder the process's temp directory now is; null when the redirect did not take.</summary>
    internal string? RunFolder { get; private set; }

    /// <summary>The run folder made for the attempt, whether or not the redirect took; null when none was made.</summary>
    internal string? Attempted { get; private set; }

    /// <summary>
    /// Makes a run folder under <paramref name="hostTemp"/>, holds its lease, points both variables at it, and keeps the
    /// redirect when <paramref name="answeredTemp"/> then answers that folder. Otherwise everything is put back, and the
    /// folder removed when both variables are known to be back.
    /// </summary>
    internal static TempRedirect Start(
        string hostTemp,
        Func<string, string?> get,
        Action<string, string?> set,
        Func<string?> answeredTemp,
        Func<string>? newName = null)
    {
        var redirect = new TempRedirect(hostTemp, get, set);
        try
        {
            redirect.Begin(answeredTemp, newName);
        }
        catch
        {
            redirect.Undo();
        }

        return redirect;
    }

    private void Begin(Func<string?> answeredTemp, Func<string>? newName)
    {
        if (!TestTempFolders.IsTrustedLocation(_hostTemp))
            return;

        var suiteRoot = Path.Combine(_hostTemp, TestTempFolders.SuiteFolderName);
        Directory.CreateDirectory(suiteRoot);
        if (!TestTempFolders.IsTrustedLocation(_hostTemp))
            return;

        var run = TestTempFolders.MakeRunFolder(suiteRoot, newName);
        if (run is null)
            return;
        Attempted = run;

        _lease = TestTempFolders.TakeLease(run);
        if (_lease is null)
        {
            TestTempFolders.RemoveRunFolder(_hostTemp, run);
            return;
        }

        _tmp = _get("TMP");
        _temp = _get("TEMP");
        _read = true;
        _set("TMP", run);
        _set("TEMP", run);

        if (string.Equals(answeredTemp(), run, StringComparison.OrdinalIgnoreCase))
        {
            RunFolder = run;
            return;
        }

        Undo();
    }

    /// <summary>
    /// Ends the run once: <paramref name="releaseFiles"/>, both variables put back, the lease released, and - only when
    /// both variables are back - the folder removed.
    /// </summary>
    internal void End(Action releaseFiles)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0 || RunFolder is null)
            return;

        try
        {
            releaseFiles();
        }
        catch
        {
            // A file still held keeps the folder; a later sweep takes it.
        }

        Undo();
    }

    private void Undo()
    {
        if (Attempted is null)
            return;

        var putBack = PutTheVariablesBack();
        try
        {
            _lease?.Dispose();
        }
        catch
        {
            // The handle goes with the process.
        }

        if (putBack)
            TestTempFolders.RemoveRunFolder(_hostTemp, Attempted);
    }

    /// <summary>
    /// Puts each variable back on its own, and answers whether both now hold their old values; nothing was changed
    /// before the old values were read.
    /// </summary>
    private bool PutTheVariablesBack()
    {
        if (!_read)
            return true;

        var tmp = PutBack("TMP", _tmp);
        var temp = PutBack("TEMP", _temp);
        return tmp && temp;
    }

    private bool PutBack(string name, string? value)
    {
        try
        {
            _set(name, value);
        }
        catch
        {
            // Read back below.
        }

        try
        {
            return string.Equals(_get(name), value, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }
}
