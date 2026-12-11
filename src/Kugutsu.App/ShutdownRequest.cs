using System.Diagnostics;
using System.Security.Principal;

namespace Kugutsu.App;

/// <summary>
/// 同じWindowsユーザー・セッションで動いている本体へ、トレイの「終了」と同じ通常終了を依頼する。
/// 強制終了ではNotifyIconを除去できず、通知領域にアイコンが残るため、インストーラーや運用手順はこれを使う。
/// </summary>
internal static class ShutdownRequest
{
    /// <summary>本体が終了するまで待つ上限。実行中操作の停止確認を含む。</summary>
    internal static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(60);

    internal static string EventName => $"Local\\Kugutsu-Shutdown-{SessionSuffix()}";
    internal static string PresenceName => $"Local\\Kugutsu-{SessionSuffix()}";

    private static string SessionSuffix()
    {
        var userSid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("The current Windows user has no SID.");
        using var process = Process.GetCurrentProcess();
        return $"{userSid}-{process.SessionId}";
    }

    /// <summary>実行中の本体が待ち受ける終了要求イベントを作成する。</summary>
    internal static EventWaitHandle CreateListener() =>
        new(false, EventResetMode.AutoReset, EventName);

    /// <summary>
    /// 終了を依頼し、本体の終了を待つ。0は終了済みまたは未起動、3は期限内に終了しなかった場合。
    /// </summary>
    internal static int Run()
    {
        if (!EventWaitHandle.TryOpenExisting(EventName, out var request))
        { return IsRunning() ? 3 : 0; }
        using (request) { request.Set(); }
        var started = Stopwatch.GetTimestamp();
        while (IsRunning())
        {
            if (Stopwatch.GetElapsedTime(started) >= ExitWait) { return 3; }
            Thread.Sleep(200);
        }
        return 0;
    }

    private static bool IsRunning()
    {
        if (!EventWaitHandle.TryOpenExisting(PresenceName, out var presence)) { return false; }
        presence.Dispose();
        return true;
    }
}
