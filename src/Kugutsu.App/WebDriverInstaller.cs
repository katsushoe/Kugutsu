using System.Diagnostics;
using System.Globalization;
using System.Text;
using Kugutsu.Hosting;

namespace Kugutsu.App;

/// <summary>Runs the bundled official WebDriver setup script and records its outcome for diagnosis.</summary>
internal static class WebDriverInstaller
{
    private const string LogFileName = "webdriver-setup.log";
    private const int MaxCapturedLines = 400;
    private const int MaxLineLength = 2000;
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(8);

    public static async Task<int> RunAsync(InstallationPaths paths)
    {
        var log = new SetupLog();
        var stopwatch = Stopwatch.StartNew();
        var exitCode = 1;
        try
        {
            exitCode = await RunScriptAsync(paths, log);
        }
        catch (Exception error)
        {
            log.Add("E", "setup failed: " + error.GetType().Name + ": " + error.Message);
        }
        log.Add(exitCode == 0 ? "I" : "E", string.Create(CultureInfo.InvariantCulture,
            $"finished exitCode={exitCode} elapsedSeconds={stopwatch.Elapsed.TotalSeconds:F1}"));
        log.WriteTo(Path.Combine(paths.LogsDirectory, LogFileName));
        return exitCode;
    }

    private static async Task<int> RunScriptAsync(InstallationPaths paths, SetupLog log)
    {
        var script = Path.Combine(paths.BinDirectory, "Install-WebDrivers.ps1");
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(script) || !File.Exists(powershell))
        {
            log.Add("E", "setup script or Windows PowerShell is missing");
            return 1;
        }
        var start = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = paths.BinDirectory,
            Arguments = $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" -InstallationRoot \"{paths.RootDirectory}\""
        };
        // PowerShell 7から起動すると引き継いだモジュールの場所が合わず、5.1の署名確認コマンドを読み込めないため。
        start.Environment.Remove("PSModulePath");
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, line) => { if (line.Data is not null) { log.Add("I", line.Data); } };
        process.ErrorDataReceived += (_, line) => { if (line.Data is not null) { log.Add("E", line.Data); } };
        if (!process.Start())
        {
            log.Add("E", "Windows PowerShell did not start");
            return 1;
        }
        log.Add("I", "started " + Path.GetFileName(script));
        RaisePriority(process, log);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var timeout = new CancellationTokenSource(Deadline);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            log.Add("E", string.Create(CultureInfo.InvariantCulture,
                $"timed out after {Deadline.TotalMinutes:F0} minutes; stopping the setup script"));
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            return 1;
        }
        return process.ExitCode;
    }

    /// <summary>Keeps the download from starving when other programs use all CPU time.</summary>
    private static void RaisePriority(Process process, SetupLog log)
    {
        // CPU使用率が100%のPCでは、通常の優先度だと約12MBの取得に3分以上かかり時間切れになるため。
        try { process.PriorityClass = ProcessPriorityClass.AboveNormal; }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log.Add("W", "priority was not raised: " + error.GetType().Name + ": " + error.Message);
        }
    }

    /// <summary>Collects bounded, timestamped lines and replaces the previous setup log.</summary>
    private sealed class SetupLog
    {
        private readonly object _gate = new();
        private readonly List<string> _lines = [];
        private int _dropped;

        public void Add(string level, string message)
        {
            var text = message.Length > MaxLineLength ? message[..MaxLineLength] : message;
            var line = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture)
                + " [" + level + "] [webdriver-setup] " + text;
            lock (_gate)
            {
                if (_lines.Count < MaxCapturedLines) { _lines.Add(line); }
                else { _dropped++; }
            }
        }

        public void WriteTo(string path)
        {
            string[] lines;
            lock (_gate)
            {
                if (_dropped > 0)
                {
                    _lines.Add(string.Create(CultureInfo.InvariantCulture, $"[{_dropped} further lines omitted]"));
                    _dropped = 0;
                }
                lines = [.. _lines];
            }
            // ログを書けなくてもドライバー導入の結果は変えない。
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllLines(path, lines, new UTF8Encoding(false));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
