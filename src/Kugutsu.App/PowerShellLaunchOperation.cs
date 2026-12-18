using System.Diagnostics;
using System.Globalization;
using Kugutsu.Contracts;
using Kugutsu.Hosting;

namespace Kugutsu.App;

internal sealed class PowerShellLaunchOperation(KugutsuOptions settings, LaunchTargetRegistry targets,
    ApplicationOperations app, WindowOpenOperation open, WindowReferenceRegistry windows, ManagedProcessTree tree,
    ShellSessionRegistry sessions, ConsoleAssociationProbe probe, WindowStateOperations states)
{
    internal OperationDefinition Definition() => new("powershell.launch", ArgumentSchema.Object([]),
        async (_, token) =>
        {
            if (settings.PowerShellLaunchTargetId is not { } shellId || !targets.IsRegistered(shellId))
            { throw new WindowReferenceException(ErrorCode.POWERSHELL_NOT_FOUND); }
            if (settings.ConsoleHostLaunchTargetId is not { } hostId || !targets.IsRegistered(hostId))
            { throw new WindowReferenceException(ErrorCode.CONSOLE_HOST_NOT_FOUND); }
            using var lease = await ResolveShellAsync(shellId, token);
            var flavor = PowerShellTargetInfo.Read(lease.Target);
            try { probe.EnsureAvailable(token); }
            catch (WindowReferenceException) when (!token.IsCancellationRequested)
            { probe.ReportFailure(LogFailureStage.ProbeUnavailable, 0); throw; }
            ApplicationReference host;
            try
            {
                host = await app.LaunchAsync(hostId, token, target =>
                {
                    if (target.Arguments.Count != 0 || !Path.GetFileName(target.ExecutablePath).Equals("conhost.exe", StringComparison.OrdinalIgnoreCase))
                    { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
                    var args = new List<string>();
                    if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) { args.Add("-ForceNoHandoff"); }
                    args.Add("--"); args.Add(lease.Target.ExecutablePath); args.AddRange(lease.Target.Arguments);
                    return args;
                });
            }
            catch (WindowReferenceException error) when (error.Code == ErrorCode.APP_NOT_FOUND)
            { throw new WindowReferenceException(ErrorCode.CONSOLE_HOST_NOT_FOUND); }
            // Windowsはコンソールウィンドウの所有プロセスを接続中のシェルとして返すため、
            // 先にConsole Host配下のシェルを特定し、そのシェルの表示ウィンドウを待つ。
            var step = Stopwatch.GetTimestamp();
            ApplicationReference shell;
            try { shell = await tree.FindAsync(host, lease.Target, token); }
            catch (WindowReferenceException) when (!token.IsCancellationRequested)
            { probe.ReportFailure(LogFailureStage.ShellLookup, ConsoleAssociationProbe.Elapsed(step)); throw; }
            step = Stopwatch.GetTimestamp();
            WindowInfo info;
            try { info = await open.WaitAsync(shell, false, token); }
            catch (WindowReferenceException) when (!token.IsCancellationRequested)
            { probe.ReportFailure(LogFailureStage.ShellWindow, ConsoleAssociationProbe.Elapsed(step)); throw; }
            var window = windows.Resolve(info.WindowId);
            var binding = new ConsoleShellBinding(host, shell, window, flavor, tree, probe, states);
            ShellSessionReference session;
            step = Stopwatch.GetTimestamp();
            try { session = await sessions.RegisterAsync(binding, token); }
            catch (WindowReferenceException)
            {
                // 照合の詳細な段階は補助プロセス・Bindingが別行で記録する。この行は登録中だったことを示す。
                if (!token.IsCancellationRequested)
                { probe.ReportFailure(LogFailureStage.SessionRegistration, ConsoleAssociationProbe.Elapsed(step)); }
                binding.Dispose();
                await CloseUnregisteredAsync(window.WindowId);
                throw;
            }
            catch (OperationCanceledException)
            {
                // 操作期限・取消で照合が終わらなかった場合も、照合済みのコンソールを管理外のまま残さない。
                binding.Dispose();
                await CloseUnregisteredAsync(window.WindowId);
                throw;
            }
            catch { binding.Dispose(); throw; }
            return ResponseJson.ToElement(new { sessionId = session.SessionId, applicationId = shell.ApplicationId,
                windowId = window.WindowId, processId = shell.ProcessId, shellProcessId = shell.ProcessId,
                shellProcessStartedAt = DateTime.FromFileTimeUtc(shell.ProcessStartedAt).ToString("O", CultureInfo.InvariantCulture),
                powerShellKind = flavor == PowerShellFlavor.WindowsPowerShell ? "windows_powershell" : "powershell7", inputVerified = true });
        });

    /// <summary>登録できなかったコンソールの通常終了を待つ上限。</summary>
    internal static readonly TimeSpan UnregisteredCloseWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 照合済みのウィンドウへ通常の終了要求（WM_CLOSE）を1回だけ送り、セッションとして返せなかったコンソールを
    /// 管理外のまま画面に残さない。強制終了・再送はせず、閉じられなければ記録だけ残して元の失敗を返す。
    /// </summary>
    private async ValueTask CloseUnregisteredAsync(string windowId)
    {
        var started = Stopwatch.GetTimestamp();
        using var timeout = new CancellationTokenSource(UnregisteredCloseWait);
        try { await states.CloseAsync(windowId, timeout.Token); }
        catch (Exception error) when (error is WindowReferenceException or OperationCanceledException)
        { probe.ReportFailure(LogFailureStage.UnregisteredClose, ConsoleAssociationProbe.Elapsed(started)); }
    }

    private async ValueTask<LaunchTargetLease> ResolveShellAsync(string id, CancellationToken token)
    {
        try { return await targets.ResolveAsync(id, token); }
        catch (WindowReferenceException error) when (error.Code == ErrorCode.APP_NOT_FOUND)
        { throw new WindowReferenceException(ErrorCode.POWERSHELL_NOT_FOUND); }
    }
}
