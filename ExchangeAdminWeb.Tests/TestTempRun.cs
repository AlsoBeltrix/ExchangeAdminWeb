using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

[assembly: AssemblyFixture(typeof(ExchangeAdminWeb.Tests.TestTempRun))]

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The test process's temp directory is one folder of this run's own, <c>&lt;temp&gt;\ExchangeAdminWebTests\r&lt;id&gt;</c>,
/// removed when the run ends; and the run's start sweeps what earlier runs left (<see cref="TestTempFolders"/>).
/// </summary>
/// <remarks>
/// <para>About eighty test sources ask <c>Path.GetTempPath()</c> for a place of their own, and a delete that a held SQLite
/// file defeats leaves it there. So the process's <c>TMP</c> and <c>TEMP</c> are pointed at this run's folder by a module
/// initializer, which runs before any other code of this assembly - the generated entry point and every test included.
/// On Windows <c>Path.GetTempPath()</c> asks <c>GetTempPath2W</c> (or <c>GetTempPathW</c>) on each call, and both read
/// <c>TMP</c>, then <c>TEMP</c>, from the process's environment as it is at that moment; the hosted PowerShell engine and
/// SQLite's native temp files ask the same functions in the same process. When the redirect does not take - the
/// answer is not the run's folder, as for a process running as SYSTEM - the old values are put back and the tests use
/// the host's temp directory as before, where the sweep still reaches the suite's own shapes.</para>
/// <para>At the end, with no test running, every SQLite pool of the process is cleared so the pooled connections let go of
/// their files, the variables are put back for whatever runs after, and the folder is removed. Whatever that cannot
/// remove is older than the sweep's age by the time a later run starts. A process that loads the assembly and never
/// creates the fixture removes its folder as it exits.</para>
/// </remarks>
public sealed class TestTempRun : IDisposable
{
    private static readonly TimeSpan SweepWait = TimeSpan.FromMinutes(2);

    private static string? _tmp;
    private static string? _temp;
    private static FileStream? _lease;

    private readonly Task _sweep;

    /// <summary>The host's temp directory, read before the redirect; null when it could not be read.</summary>
    internal static string? HostTemp { get; private set; }

    /// <summary>This run's folder, the process's temp directory; null when the redirect did not take.</summary>
    internal static string? RunFolder { get; private set; }

    [ModuleInitializer]
    internal static void PointTheProcessTempAtThisRunsFolder()
    {
        try
        {
            var suiteRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), TestTempFolders.SuiteFolderName));
            var hostTemp = Path.GetDirectoryName(suiteRoot);
            if (hostTemp is null || !TestTempFolders.IsTrustedLocation(hostTemp))
                return;

            Directory.CreateDirectory(suiteRoot);
            if (!TestTempFolders.IsTrustedLocation(hostTemp))
                return;
            HostTemp = hostTemp;

            var run = TestTempFolders.MakeRunFolder(suiteRoot);
            if (run is null)
                return;

            _lease = TestTempFolders.TakeLease(run);
            if (_lease is null)
            {
                TestTempFolders.RemoveRunFolder(hostTemp, run);
                return;
            }

            _tmp = Environment.GetEnvironmentVariable("TMP");
            _temp = Environment.GetEnvironmentVariable("TEMP");
            Environment.SetEnvironmentVariable("TMP", run);
            Environment.SetEnvironmentVariable("TEMP", run);

            var answered = Path.GetDirectoryName(Path.Combine(Path.GetTempPath(), "probe"));
            if (string.Equals(answered, run, StringComparison.OrdinalIgnoreCase))
            {
                RunFolder = run;
                // A process that loads the assembly and runs no test (a discovery pass) never disposes the fixture.
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    ReleaseTheLease();
                    TestTempFolders.RemoveRunFolder(hostTemp, run, attempts: 1);
                };
                return;
            }

            PutTheVariablesBack();
            ReleaseTheLease();
            TestTempFolders.RemoveRunFolder(hostTemp, run);
        }
        catch
        {
            // The tests use the host's temp directory as before.
        }
    }

    public TestTempRun()
    {
        var hostTemp = HostTemp;
        var keep = RunFolder;
        _sweep = hostTemp is null
            ? Task.CompletedTask
            : Task.Run(() =>
            {
                try
                {
                    TestTempFolders.Sweep(hostTemp, DateTime.UtcNow - TestTempFolders.LeftoverAge, keep);
                }
                catch
                {
                    // Left for a later run.
                }
            });
    }

    public void Dispose()
    {
        try
        {
            _sweep.Wait(SweepWait);
        }
        catch
        {
            // The sweep's own failures are already passed over.
        }

        var hostTemp = HostTemp;
        var run = RunFolder;
        if (hostTemp is null || run is null)
            return;

        try
        {
            SqliteConnection.ClearAllPools();
        }
        catch
        {
            // A connection still held keeps its file; the sweep takes it later.
        }

        PutTheVariablesBack();
        ReleaseTheLease();
        TestTempFolders.RemoveRunFolder(hostTemp, run);
    }

    private static void ReleaseTheLease()
    {
        try
        {
            _lease?.Dispose();
        }
        catch
        {
            // The handle goes with the process.
        }
    }

    private static void PutTheVariablesBack()
    {
        try
        {
            Environment.SetEnvironmentVariable("TMP", _tmp);
            Environment.SetEnvironmentVariable("TEMP", _temp);
        }
        catch
        {
            // Nothing after the run depends on them.
        }
    }
}
