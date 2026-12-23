using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Kugutsu.Hosting;

namespace Kugutsu.McpProxy;

/// <summary>Runs the relay at above-normal priority until the client receives its first reply.</summary>
/// <remarks>
/// CPU使用率が100%のPCでは、通常の優先度だと約1.5秒分の起動処理が順番待ちで30秒を超え、
/// MCPクライアントの接続が時間切れになるため。
/// </remarks>
internal sealed class StartupPriority
{
    private readonly bool _failed;
    private int _raised;

    private StartupPriority(bool raised, bool failed) { _raised = raised ? 1 : 0; _failed = failed; }

    /// <summary>Raises a normal priority. A priority chosen by the user or the client is left unchanged.</summary>
    public static StartupPriority Raise()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            if (process.PriorityClass != ProcessPriorityClass.Normal) { return new(false, false); }
            process.PriorityClass = ProcessPriorityClass.AboveNormal;
            return new(true, false);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        { return new(false, true); }
    }

    /// <summary>Records a failed raise once logging is available. The relay still works without it.</summary>
    public void Report(ILogger logger)
    {
        if (_failed) { WriteFailure(logger); }
    }

    /// <summary>Returns to normal priority. Only the first call has an effect.</summary>
    public void Restore(ILogger logger)
    {
        if (Interlocked.Exchange(ref _raised, 0) == 0) { return; }
        try
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = ProcessPriorityClass.Normal;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        { WriteFailure(logger); }
    }

    private static void WriteFailure(ILogger logger) => logger.WriteEvent(LogLevel.Warning,
        LogEvent.PriorityChange, LogOutcome.Failed, error: LogError.OperationFailed);
}
