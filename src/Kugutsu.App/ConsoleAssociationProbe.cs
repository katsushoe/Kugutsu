using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Kugutsu.Contracts;
using Kugutsu.Hosting;
using Microsoft.Extensions.Logging;

namespace Kugutsu.App;

internal sealed class ConsoleAssociationProbe(ManagedProcessTree tree, ILogger<ConsoleAssociationProbe> logger)
{
    /// <summary>
    /// 補助プロセスの起動・ログ準備・設定読込みを含む期限。単独起動で約1秒だが、CPU使用率100%の状態で
    /// 10秒を超え（2026-12-11）、20秒でも起動途中のまま期限を超えた（2026-12-18、4回中1回）ため余裕を持たせる。
    /// </summary>
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(40);

    /// <summary>専用コンソールの照合で失敗した段階と所要時間だけを記録する。例外の文言は保存しない。</summary>
    internal void ReportFailure(LogFailureStage stage, long elapsedMilliseconds, LogError error = LogError.OperationFailed,
        [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int sourceLine = 0) =>
        logger.WriteShellBindingFailure(stage, elapsedMilliseconds, error, sourceFile, sourceLine);

    internal void EnsureAvailable(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.Combine(AppContext.BaseDirectory, "Kugutsu.ConsoleProbe.exe");
        if (!File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
    }

    internal async ValueTask VerifyAsync(ApplicationReference shell, WindowReference window, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        try { EnsureAvailable(token); }
        catch (WindowReferenceException) when (!token.IsCancellationRequested)
        { ReportFailure(LogFailureStage.ProbeUnavailable, 0); throw; }
        var path = Path.Combine(AppContext.BaseDirectory, "Kugutsu.ConsoleProbe.exe");
        var start = new ProcessStartInfo(path) { UseShellExecute = false, ErrorDialog = false, CreateNoWindow = true,
            RedirectStandardOutput = true, WorkingDirectory = AppContext.BaseDirectory };
        start.ArgumentList.Add(shell.ProcessId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(shell.ProcessStartedAt.ToString(CultureInfo.InvariantCulture));
        var expectedWindow = unchecked((ulong)(nuint)window.Identity.Handle);
        start.ArgumentList.Add(expectedWindow.ToString(CultureInfo.InvariantCulture));
        using var timeout = new CancellationTokenSource(Deadline);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        Process? process = null;
        var stage = LogFailureStage.ProbeStart;
        try
        {
            token.ThrowIfCancellationRequested();
            process = Process.Start(start) ?? throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED);
            stage = LogFailureStage.ProbeTimeout;
            using var output = new MemoryStream();
            var buffer = new byte[1024];
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer, linked.Token)) > 0)
            {
                if (output.Length + count > 16384) { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
                output.Write(buffer, 0, count);
            }
            await process.WaitForExitAsync(linked.Token);
            stage = LogFailureStage.ProbeExit;
            if (process.ExitCode != 0) { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
            stage = LogFailureStage.ProbeOutput;
            using var document = JsonDocument.Parse(output.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 5
                || data.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != 5
                || data.GetProperty("processId").GetInt32() != shell.ProcessId
                || data.GetProperty("processStartedAt").GetInt64() != shell.ProcessStartedAt
                || data.GetProperty("windowHandle").GetUInt64() != expectedWindow
                || data.GetProperty("probeProcessId").GetInt32() != process.Id)
            { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
            var ids = data.GetProperty("processIds").EnumerateArray().Select(id => id.GetUInt32()).ToArray();
            if (ids.Length is < 2 or > 1024 || !ids.Contains((uint)shell.ProcessId) || !ids.Contains((uint)process.Id)
                || ids.Distinct().Count() != ids.Length)
            { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
            stage = LogFailureStage.ConsoleMembers;
            tree.VerifyConsoleMembers(shell, ids, process.Id, token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            ReportFailure(LogFailureStage.ProbeTimeout, Elapsed(started), LogError.Timeout);
            throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED);
        }
        catch (Exception error) when (error is Win32Exception or IOException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or OverflowException)
        {
            ReportFailure(stage, Elapsed(started));
            throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED);
        }
        catch (WindowReferenceException) when (!token.IsCancellationRequested)
        { ReportFailure(stage, Elapsed(started)); throw; }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException or TimeoutException)
                { logger.WriteEvent(LogLevel.Warning, LogEvent.OperationCompleted, LogOutcome.Failed,
                    operation: LogOperation.PowerShell, error: LogError.OperationFailed); }
                finally { process.Dispose(); }
            }
        }
    }

    internal static long Elapsed(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
