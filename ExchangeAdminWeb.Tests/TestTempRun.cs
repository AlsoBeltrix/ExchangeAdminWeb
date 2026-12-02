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
/// the host's temp directory as before (<see cref="TempRedirect"/>).</para>
/// <para>At the end, once: the sweep is stopped, every SQLite pool of the process is cleared so the pooled connections let
/// go of their files, the variables are put back, and the folder is removed. A process that loads the assembly and never
/// creates the fixture does the same as it exits.</para>
/// </remarks>
public sealed class TestTempRun : IDisposable
{
    private static readonly TimeSpan SweepWait = TimeSpan.FromMinutes(2);
    private static readonly CancellationTokenSource StopTheSweep = new();

    private static TempRedirect? _redirect;
    private static Task _sweep = Task.CompletedTask;

    /// <summary>The host's temp directory when it is a trusted location; null otherwise, and then nothing is swept.</summary>
    internal static string? HostTemp { get; private set; }

    /// <summary>This run's folder, the process's temp directory; null when the redirect did not take.</summary>
    internal static string? RunFolder => _redirect?.RunFolder;

    /// <summary>The run folder made for the attempt, whether or not the redirect took.</summary>
    internal static string? AttemptedFolder => _redirect?.Attempted;

    /// <summary>The process's <c>TMP</c> before the redirect.</summary>
    internal static string? OriginalTmp { get; private set; }

    /// <summary>The process's <c>TEMP</c> before the redirect.</summary>
    internal static string? OriginalTemp { get; private set; }

    [ModuleInitializer]
    internal static void PointTheProcessTempAtThisRunsFolder()
    {
        try
        {
            OriginalTmp = Environment.GetEnvironmentVariable("TMP");
            OriginalTemp = Environment.GetEnvironmentVariable("TEMP");

            var hostTemp = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(Path.GetTempPath(), TestTempFolders.SuiteFolderName)));
            if (hostTemp is null || !TestTempFolders.IsTrustedLocation(hostTemp))
                return;
            HostTemp = hostTemp;

            _redirect = TempRedirect.Start(
                hostTemp, Environment.GetEnvironmentVariable, Environment.SetEnvironmentVariable, AnsweredTemp);

            // A process that loads the assembly and runs no test (a discovery pass) never disposes the fixture.
            if (_redirect.RunFolder is not null)
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Teardown();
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
        if (hostTemp is null)
            return;

        var token = StopTheSweep.Token;
        _sweep = Task.Run(() =>
        {
            try
            {
                TestTempFolders.Sweep(hostTemp, DateTime.UtcNow - TestTempFolders.LeftoverAge, keep, cancel: token);
            }
            catch
            {
                // Left for a later run.
            }
        }, token);
    }

    public void Dispose() => Teardown();

    /// <summary>
    /// The end of the run, from the fixture's disposal or the process's exit: the sweep is told to stop and the entry it
    /// has in hand waited for, a bounded time; then the redirect's end, which runs once.
    /// </summary>
    private static void Teardown()
    {
        try
        {
            StopTheSweep.Cancel();
            _sweep.Wait(SweepWait);
        }
        catch
        {
            // The sweep's own failures are already passed over.
        }

        // A process that never opened a SQLite connection (a discovery pass, an assembly-info query) has no pool to clear,
        // and loading SQLite to clear none slows its exit enough for the runner to report foreground threads.
        // The call is in a method of its own so that compiling this one does not load SQLite.
        _redirect?.End(() =>
        {
            if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Microsoft.Data.Sqlite"))
                ClearEveryPool();
        });

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ClearEveryPool() => SqliteConnection.ClearAllPools();
    }

    private static string? AnsweredTemp() => Path.GetDirectoryName(Path.Combine(Path.GetTempPath(), "probe"));
}
