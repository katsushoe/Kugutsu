using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Extensions.Hosting;
using Kugutsu.Contracts;
using Microsoft.Extensions.Logging;

namespace Kugutsu.App;

/// <summary>固定WebDriverセッションを終了し、管理プロセス終了後に参照を破棄する。</summary>
internal sealed class BrowserExitOperation(BrowserSessionRegistry sessions, ApplicationReferenceRegistry applications,
    ILogger<BrowserExitOperation> logger, DomElementRegistry elements, BrowserOperationGate gate,
    IHostApplicationLifetime lifetime)
{
    private readonly ConcurrentDictionary<string, byte> _watching = new(StringComparer.Ordinal);

    internal OperationDefinition Definition() => new("browser.exit", ArgumentSchema.Object([
        new("browser", ArgumentSchema.String(7, 4, ["chrome", "edge", "firefox"])),
        new("browserId", ArgumentSchema.String(34, 34))]),
        async (args, token) =>
        {
            var id = args.GetProperty("browserId").GetString()!;
            var kind = BrowserSessionRegistry.Parse(args.GetProperty("browser").GetString()!);
            var target = await sessions.ResolveAsync(id, kind, token);
            var browser = applications.GetProcess(target.Reference.Application, token);
            applications.GetProcess(target.Reference.Driver, token);
            try
            {
                try { await target.Connection.ExecuteAsync(HttpMethod.Delete, "", null, token); }
                catch (WindowReferenceException error) when (error.Code is ErrorCode.BROWSER_CONNECTION_LOST or ErrorCode.BROWSER_NOT_FOUND)
                {
                    // 終了応答より先に接続が閉じた場合も、保持ハンドルの終了事実で判定する。
                    if (!browser.HasExited) { throw; }
                }
                while (!browser.WaitForExit(0)) { await Task.Delay(50, token); }
                token.ThrowIfCancellationRequested();
                await FinishAsync(target.Reference, token);
                return ResponseJson.ToElement(new { browser = BrowserSessionRegistry.Name(kind), browserId = id,
                    exited = true, driverExited = true, profileRetained = true });
            }
            catch (Exception error) when (error is OperationCanceledException or WindowReferenceException
                { Code: ErrorCode.TIMEOUT or ErrorCode.BROWSER_CONNECTION_LOST or ErrorCode.BROWSER_NOT_FOUND })
            {
                // 要求の結果は変更せず、送信済みの終了操作を再送しない。
                if (_watching.TryAdd(id, 0)) { _ = WatchAsync(target.Reference, lifetime.ApplicationStopping); }
                throw;
            }
            catch (Win32Exception error)
            { throw new WindowReferenceException(error.NativeErrorCode == 5 ? ErrorCode.ACCESS_DENIED : ErrorCode.BROWSER_EXIT_TIMEOUT); }
            catch (InvalidOperationException) { throw new WindowReferenceException(ErrorCode.BROWSER_CONNECTION_LOST); }
        }, args => BrowserSessionRegistry.ValidBrowserId(args.GetProperty("browserId").GetString()));

    private async Task WatchAsync(BrowserReference reference, CancellationToken stopping)
    {
        try
        {
            while (!applications.HasExitedOrCollected(reference.Application))
            { await Task.Delay(500, stopping); }

            // 待機中は他のブラウザー操作を妨げず、回収だけを通常の操作と直列化する。
            using var lease = await gate.EnterAsync(stopping);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            await FinishAsync(reference, deadline.Token);
            logger.LogInformation("[BrowserExit] Deferred cleanup completed.");
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        { logger.LogDebug("[BrowserExit] Stopping deferred cleanup."); }
        catch (Exception error)
        { logger.LogWarning("[BrowserExit] Deferred cleanup failed: {Kind} {Code}", error.GetType().Name, error.HResult); }
        finally { _watching.TryRemove(reference.BrowserId, out _); }
    }

    private async Task FinishAsync(BrowserReference reference, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!applications.HasExitedOrCollected(reference.Application))
        { throw new WindowReferenceException(ErrorCode.BROWSER_EXIT_TIMEOUT); }
        if (!applications.HasExitedOrCollected(reference.Driver))
        {
            try
            {
                // 起動時の参照・開始時刻・実行パスを再照合した保持ハンドルだけを使う。
                var driver = applications.GetProcess(reference.Driver, token);
                driver.Kill(false);
            }
            catch (Exception error) when ((error is Win32Exception or InvalidOperationException or WindowReferenceException)
                && (applications.HasExitedOrCollected(reference.Driver) || applications.HasEnded(reference.Driver, token)))
            { logger.LogDebug("[BrowserExit] Driver exited during cleanup."); }
        }
        token.ThrowIfCancellationRequested();
        // 終了コードが先に取得できても、プロセスの終了通知まで参照を残す。
        while (!applications.HasExitedOrCollected(reference.Driver)) { await Task.Delay(50, token); }
        sessions.Remove(reference.BrowserId);
        elements.InvalidateBrowser(reference.BrowserId);
    }
}
