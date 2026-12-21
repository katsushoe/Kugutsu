using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Kugutsu.Hosting;

// Embedded in the MSI: never run an executable supplied via INSTALLFOLDER.
internal static class ShutdownBeforeUpdate
{
    private const int TimeoutMilliseconds = 60000;
    private const int ListenerStartupMilliseconds = 5000;

    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (sender, error) =>
        {
            Report(error.ExceptionObject as Exception);
            Environment.Exit(1);
        };
        TaskScheduler.UnobservedTaskException += (sender, error) =>
        {
            Report(error.Exception);
            error.SetObserved();
        };
        try
        {
            if (args.Length != 4) { return 1; }
            var app = Path.GetFullPath(args[0]);
            var previous = string.IsNullOrEmpty(args[1]) || args[1] == "Kugutsu.exe"
                ? app : Path.GetFullPath(args[1]);
            // UILevel 3-5 (basic, reduced, full) shows a window to a present user; 2 is /qn.
            // Setup.exe runs the MSI at UILevel 2 and sets KUGUTSU_SHUTDOWN_PROMPT=1 when its own UI is full.
            var interactive = args[2] == "3" || args[2] == "4" || args[2] == "5" || args[3] == "1";
            using (var current = Process.GetCurrentProcess())
            {
                do
                {
                    if (Stop(app, previous, current.SessionId)) { return 0; }
                }
                while (interactive && MessageBox.Show(
                    "Close the MCP clients using Kugutsu and exit Kugutsu from the system tray, then retry.",
                    "Kugutsu", MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) == DialogResult.Retry);
            }
            return 3;
        }
        catch (Exception error)
        {
            Report(error);
            return 1;
        }
    }

    // The MSI log does not capture an EXE action's output, so keep failure details in the user's temp folder.
    private static void Report(Exception error)
    {
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "Kugutsu-ShutdownBeforeUpdate.log"),
                DateTime.UtcNow.ToString("o") + " " + (error == null ? "Unknown failure" : error.ToString())
                + Environment.NewLine);
        }
        catch (IOException) { /* Reporting must not replace the original failure exit code. */ }
        catch (UnauthorizedAccessException) { /* Same as above. */ }
    }

    private static bool Stop(string app, string previous, int session)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            // Drain all relays first. Check again after the server exits in case a client reconnected.
            var state = SignalRunning("Kugutsu.McpProxy", app, previous, session);
            if (state == State.Stopped) { state = SignalRunning("Kugutsu", app, previous, session); }
            if (state == State.Stopped) { state = SignalRunning("Kugutsu.McpProxy", app, previous, session); }
            if (state == State.Stopped) { return true; }
            if (state == State.NoListener && timer.ElapsedMilliseconds >= ListenerStartupMilliseconds)
            { return false; }
            Thread.Sleep(200);
        }
        while (timer.ElapsedMilliseconds < TimeoutMilliseconds);
        return false;
    }

    private enum State { Stopped, NoListener, Signalled }

    private static State SignalRunning(string name, string app, string previous, int session)
    {
        var state = State.Stopped;
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId != session || process.HasExited) { continue; }
                    var file = process.MainModule.FileName;
                    if (!Matches(file, app, name) && !Matches(file, previous, name)) { continue; }
                    if (state == State.Stopped) { state = State.NoListener; }
                    var key = name == "Kugutsu" ? ShutdownSignals.AppName() : ShutdownSignals.ProxyName(process.Id);
                    EventWaitHandle signal;
                    if (EventWaitHandle.TryOpenExisting(key, out signal))
                    {
                        using (signal) { signal.Set(); }
                        state = State.Signalled;
                    }
                }
                catch (InvalidOperationException) { if (!process.HasExited) { throw; } }
                catch (Win32Exception) { if (!process.HasExited) { throw; } }
            }
        }
        return state;
    }

    private static bool Matches(string file, string app, string name)
    {
        return string.Equals(file, Path.Combine(Path.GetDirectoryName(app), name + ".exe"),
            StringComparison.OrdinalIgnoreCase);
    }
}
