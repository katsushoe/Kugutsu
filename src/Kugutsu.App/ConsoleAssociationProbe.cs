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
            var ids = ReadMembers(output.ToArray(), shell, expectedWindow, process.Id);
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

    /// <summary>
    /// 補助プロセスに対象コンソールへ接続させ、返された所属を<paramref name="verifyMembers"/>で照合してから、
    /// 文字・キーを標準入力で渡して入力バッファへ書き込ませる。前面ウィンドウとフォーカスには依存しない。
    /// 照合までの失敗はSESSION_TARGET_UNRESOLVED、入力を渡した後の失敗・期限超過はINPUT_SEND_FAILEDとする。
    /// </summary>
    internal async ValueTask WriteInputAsync(ApplicationReference shell, WindowReference window, ConsoleInputPayload payload,
        Func<IReadOnlyList<uint>, int, CancellationToken, ValueTask> verifyMembers, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        try { EnsureAvailable(token); }
        catch (WindowReferenceException) when (!token.IsCancellationRequested)
        { ReportFailure(LogFailureStage.ProbeUnavailable, 0); throw; }
        var path = Path.Combine(AppContext.BaseDirectory, "Kugutsu.ConsoleProbe.exe");
        var start = new ProcessStartInfo(path) { UseShellExecute = false, ErrorDialog = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardInput = true, WorkingDirectory = AppContext.BaseDirectory };
        start.ArgumentList.Add("--input");
        start.ArgumentList.Add(shell.ProcessId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(shell.ProcessStartedAt.ToString(CultureInfo.InvariantCulture));
        var expectedWindow = unchecked((ulong)(nuint)window.Identity.Handle);
        start.ArgumentList.Add(expectedWindow.ToString(CultureInfo.InvariantCulture));
        using var timeout = new CancellationTokenSource(Deadline);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        Process? process = null;
        var stage = LogFailureStage.ProbeStart;
        var sent = false;
        try
        {
            token.ThrowIfCancellationRequested();
            process = Process.Start(start) ?? throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED);
            stage = LogFailureStage.ProbeTimeout;
            var stream = process.StandardOutput.BaseStream;
            var first = await ReadOutputAsync(stream, true, linked.Token);
            stage = LogFailureStage.ProbeOutput;
            var ids = ReadMembers(first, shell, expectedWindow, process.Id);
            stage = LogFailureStage.ConsoleMembers;
            await verifyMembers(ids, process.Id, token);
            token.ThrowIfCancellationRequested();
            // ここから先は入力が届いた可能性があるため、要求の取消では中断せず補助プロセスの完了を期限まで待つ。
            stage = LogFailureStage.InputWrite;
            sent = true;
            await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, new
            {
                text = payload.Text,
                keys = payload.Keys.Select(key => new { code = key.Code, extended = key.Extended, ctrl = key.Ctrl,
                    alt = key.Alt, shift = key.Shift })
            }, cancellationToken: timeout.Token);
            process.StandardInput.Close();
            var result = await ReadOutputAsync(stream, false, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) { throw new WindowReferenceException(ErrorCode.INPUT_SEND_FAILED); }
            using var document = JsonDocument.Parse(result, new JsonDocumentOptions { MaxDepth = 2 });
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 1
                || data.GetProperty("deliveredInputs").GetInt32() != payload.InputCount)
            { throw new WindowReferenceException(ErrorCode.INPUT_SEND_FAILED); }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested || sent)
        {
            ReportFailure(stage, Elapsed(started), LogError.Timeout);
            throw new WindowReferenceException(sent ? ErrorCode.INPUT_SEND_FAILED : ErrorCode.SESSION_TARGET_UNRESOLVED);
        }
        catch (Exception error) when (error is Win32Exception or IOException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or OverflowException)
        {
            ReportFailure(stage, Elapsed(started));
            throw new WindowReferenceException(sent ? ErrorCode.INPUT_SEND_FAILED : ErrorCode.SESSION_TARGET_UNRESOLVED);
        }
        catch (WindowReferenceException) when (!token.IsCancellationRequested || sent)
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

    /// <summary>補助プロセスの出力を16KiBまで読む。<paramref name="line"/>なら最初の改行まで、そうでなければ終端まで。</summary>
    private static async ValueTask<byte[]> ReadOutputAsync(Stream stream, bool line, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[1];
        while (await stream.ReadAsync(buffer, token) > 0)
        {
            if (line && buffer[0] == (byte)'\n') { return output.ToArray(); }
            if (output.Length >= 16384) { throw new IOException("Probe output too large."); }
            output.WriteByte(buffer[0]);
        }
        if (line) { throw new IOException("Probe output ended before the membership line."); }
        return output.ToArray();
    }

    /// <summary>補助プロセスが返した所属メタデータを検証し、コンソールに接続中のプロセスIDを返す。</summary>
    private static uint[] ReadMembers(byte[] output, ApplicationReference shell, ulong expectedWindow, int probeId)
    {
        using var document = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 4 });
        var data = document.RootElement;
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 5
            || data.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != 5
            || data.GetProperty("processId").GetInt32() != shell.ProcessId
            || data.GetProperty("processStartedAt").GetInt64() != shell.ProcessStartedAt
            || data.GetProperty("windowHandle").GetUInt64() != expectedWindow
            || data.GetProperty("probeProcessId").GetInt32() != probeId)
        { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
        var ids = data.GetProperty("processIds").EnumerateArray().Select(id => id.GetUInt32()).ToArray();
        if (ids.Length is < 2 or > 1024 || !ids.Contains((uint)shell.ProcessId) || !ids.Contains((uint)probeId)
            || ids.Distinct().Count() != ids.Length)
        { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
        return ids;
    }

    internal static long Elapsed(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}

/// <summary>コンソール入力バッファへ書き込む1件のキー。修飾キーは押下状態として付ける。</summary>
internal sealed record ConsoleKeyInput(ushort Code, bool Extended, bool Ctrl, bool Alt, bool Shift);

/// <summary>コンソール入力バッファへ書き込む文字列とキー列。</summary>
internal sealed record ConsoleInputPayload(string Text, IReadOnlyList<ConsoleKeyInput> Keys)
{
    /// <summary>補助プロセスが送ったと報告すべき文字（UTF-16単位）とキーの合計。</summary>
    internal int InputCount => Text.Length + Keys.Count;
}
