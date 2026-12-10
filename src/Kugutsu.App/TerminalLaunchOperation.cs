using System.Diagnostics;
using System.Globalization;
using Kugutsu.Contracts;
using Kugutsu.Hosting;

namespace Kugutsu.App;

internal sealed class TerminalLaunchOperation(KugutsuOptions settings, LaunchTargetRegistry targets,
    ApplicationOperations app, WindowOpenOperation open, WindowReferenceRegistry windows, ManagedProcessTree tree,
    ShellSessionRegistry sessions, UiDriverRegistry drivers, WindowDiscovery discovery, ApplicationReferenceRegistry applications)
{
    internal OperationDefinition Definition() => new("terminal.launch", ArgumentSchema.Object([]),
        async (_, token) =>
        {
            if (settings.TerminalLaunchTargetId is not { } terminalId || !targets.IsRegistered(terminalId))
            { throw new WindowReferenceException(ErrorCode.TERMINAL_NOT_INSTALLED); }
            if (settings.PowerShellLaunchTargetId is not { } shellId || !targets.IsRegistered(shellId))
            { throw new WindowReferenceException(ErrorCode.POWERSHELL_NOT_FOUND); }
            if (drivers.Resolve("uia") is not UiaDriver uia)
            { throw new WindowReferenceException(ErrorCode.UI_DRIVER_UNAVAILABLE); }
            using var shellLease = await ResolveShellAsync(shellId, token);
            var flavor = PowerShellTargetInfo.Read(shellLease.Target);
            if (shellLease.Target.ExecutablePath.Contains(';') || shellLease.Target.Arguments.Any(argument => argument.Contains(';')))
            { throw new WindowReferenceException(ErrorCode.TERMINAL_LAUNCH_FAILED); }
            var marker = "Kugutsu_" + Guid.NewGuid().ToString("N");
            var launchedAt = DateTime.UtcNow;
            RegisteredLaunchTarget? terminalTarget = null;
            Process launcher;
            try
            {
                launcher = await app.StartLauncherAsync(terminalId, token, target =>
                {
                    if (target.Arguments.Count != 0 || Path.GetFileName(target.ExecutablePath).ToLowerInvariant() is not
                        ("windowsterminal.exe" or "wt.exe" or "wtd.exe"))
                    { throw new WindowReferenceException(ErrorCode.TERMINAL_LAUNCH_FAILED); }
                    terminalTarget = target;
                    return new[] { "-w", "new", "new-tab", "--title", marker, "--suppressApplicationTitle", shellLease.Target.ExecutablePath }
                        .Concat(shellLease.Target.Arguments).ToArray();
                });
            }
            catch (WindowReferenceException exception) when (exception.Code == ErrorCode.APP_NOT_FOUND)
            { throw new WindowReferenceException(ErrorCode.TERMINAL_NOT_INSTALLED); }
            catch (WindowReferenceException exception) when (exception.Code is ErrorCode.APP_LAUNCH_FAILED or ErrorCode.APP_INSTANCE_UNRESOLVED)
            { throw new WindowReferenceException(ErrorCode.TERMINAL_LAUNCH_FAILED); }
            // wt.exeは既存または新規のWindowsTerminal.exeへ要求を渡して終了するため、ウィンドウとシェルは
            // 同じパッケージのWindowsTerminal.exe側に作られる。識別タイトルのウィンドウからホストを特定する。
            var host = new RegisteredLaunchTarget(terminalId,
                Path.Combine(Path.GetDirectoryName(terminalTarget!.ExecutablePath)!, HostExecutable), []);
            ApplicationReference application;
            WindowInfo found;
            using (launcher)
            {
                (application, found) = await FindHostAsync(launcher, host, marker, token);
            }
            var info = await open.PrepareAsync(found.WindowId, application, token);
            var window = windows.Resolve(info.WindowId);
            var shell = await tree.FindAsync(application, shellLease.Target, token,
                candidate => candidate.StartTime.ToUniversalTime() >= launchedAt);
            var binding = await TerminalShellBinding.CreateAsync(uia, tree, marker, application, shell, window, flavor, token);
            ShellSessionReference session;
            try { session = await sessions.RegisterAsync(binding, token); }
            catch { binding.Dispose(); throw; }
            return ResponseJson.ToElement(new { sessionId = session.SessionId, applicationId = application.ApplicationId,
                windowId = window.WindowId, processId = application.ProcessId, shellProcessId = shell.ProcessId,
                shellProcessStartedAt = DateTime.FromFileTimeUtc(shell.ProcessStartedAt).ToString("O", CultureInfo.InvariantCulture),
                powerShellKind = flavor == PowerShellFlavor.WindowsPowerShell ? "windows_powershell" : "powershell7", inputVerified = true });
        });

    private const string HostExecutable = "WindowsTerminal.exe";

    /// <summary>
    /// 識別タイトルを持つ表示ウィンドウが一意に現れるまで待ち、そのホストプロセスを共有ホストとして登録する。
    /// ランチャーが異常終了した場合、または一致が複数ある場合は推測で関連付けない。
    /// </summary>
    private async ValueTask<(ApplicationReference Application, WindowInfo Window)> FindHostAsync(Process launcher,
        RegisteredLaunchTarget host, string marker, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var list = discovery.List(marker, Path.GetFileNameWithoutExtension(HostExecutable), token);
            var matches = list.Windows.Where(window => window.Visible
                && string.Equals(window.Title, marker, StringComparison.Ordinal)).ToArray();
            if (list.Truncated || matches.Length > 1)
            { throw new WindowReferenceException(ErrorCode.TERMINAL_LAUNCH_FAILED); }
            if (matches.Length == 1)
            {
                var match = matches[0];
                using var reservation = applications.Reserve(token);
                Process? process = null;
                try
                {
                    if (match.ProcessId > int.MaxValue) { throw new WindowReferenceException(ErrorCode.TERMINAL_LAUNCH_FAILED); }
                    process = Process.GetProcessById((int)match.ProcessId);
                    var application = reservation.Register(process, host, token, sharedHost: true);
                    process = null; // プロセスハンドルの所有権を参照レジストリへ移す。
                    var window = windows.Resolve(match.WindowId);
                    if (window.Identity.ProcessId != application.ProcessId
                        || window.Identity.ProcessStartedAt != application.ProcessStartedAt)
                    { throw new WindowReferenceException(ErrorCode.TERMINAL_LAUNCH_FAILED); }
                    return (application, match);
                }
                catch (ArgumentException) { throw new WindowReferenceException(ErrorCode.TERMINAL_LAUNCH_FAILED); }
                catch (WindowReferenceException exception) when (exception.Code == ErrorCode.APP_INSTANCE_UNRESOLVED)
                { throw new WindowReferenceException(ErrorCode.TERMINAL_LAUNCH_FAILED); }
                finally { process?.Dispose(); }
            }
            if (launcher.HasExited && launcher.ExitCode != 0)
            { throw new WindowReferenceException(ErrorCode.TERMINAL_LAUNCH_FAILED); }
            await Task.Delay(100, token);
        }
    }

    private async ValueTask<LaunchTargetLease> ResolveShellAsync(string id, CancellationToken token)
    {
        try { return await targets.ResolveAsync(id, token); }
        catch (WindowReferenceException exception) when (exception.Code == ErrorCode.APP_NOT_FOUND)
        { throw new WindowReferenceException(ErrorCode.POWERSHELL_NOT_FOUND); }
    }
}
