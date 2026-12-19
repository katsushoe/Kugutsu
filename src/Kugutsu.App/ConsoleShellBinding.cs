using Kugutsu.Contracts;

namespace Kugutsu.App;

/// <summary>専用Console HostのウィンドウとPowerShellのコンソール所属を再照合する。</summary>
internal sealed class ConsoleShellBinding(ApplicationReference host, ApplicationReference shell, WindowReference window,
    PowerShellFlavor flavor, ManagedProcessTree tree, ConsoleAssociationProbe probe, WindowStateOperations states) : IConsoleInputBinding, IExitableShellBinding
{
    private sealed record ConsoleIdentity(ApplicationReference Host, ApplicationReference Shell, WindowReference Window);
    private readonly ConsoleIdentity _identity = new(host, shell, window);
    public ShellSessionKind Kind => ShellSessionKind.PowerShell;
    public PowerShellFlavor? PowerShell => flavor;
    public ApplicationReference Application => shell;
    public ApplicationReference ShellProcess => shell;
    public WindowReference Window => window;
    public object InputIdentity => _identity;

    public async ValueTask VerifyBindingAsync(CancellationToken token)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        VerifyRelationship(started, token);
        // コンソールウィンドウはシェルの同世代参照で保持し、Console Hostのコンソールであることは補助プロセスで照合する。
        if (window.Identity.ProcessId != shell.ProcessId || window.Identity.ProcessStartedAt != shell.ProcessStartedAt)
        {
            probe.ReportFailure(Hosting.LogFailureStage.ShellWindowOwner, ConsoleAssociationProbe.Elapsed(started));
            throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED);
        }
        await probe.VerifyAsync(shell, window, token);
        VerifyRelationship(started, token);
    }

    private void VerifyRelationship(long started, CancellationToken token)
    {
        try { tree.VerifyRelationship(host, shell, token); }
        catch (WindowReferenceException) when (!token.IsCancellationRequested)
        { probe.ReportFailure(Hosting.LogFailureStage.ShellRelationship, ConsoleAssociationProbe.Elapsed(started)); throw; }
    }

    /// <summary>
    /// 前面化・フォーカスを使わず、補助プロセス経由でこのコンソールの入力バッファへ書き込む。
    /// 補助プロセスが返した接続中プロセスを本体のプロセス木で照合し、呼出し側の再照合が通った後にだけ入力を渡す。
    /// </summary>
    public async ValueTask WriteInputAsync(ConsoleInputPayload payload, Func<CancellationToken, ValueTask> verifyReference,
        CancellationToken token)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        VerifyRelationship(started, token);
        if (window.Identity.ProcessId != shell.ProcessId || window.Identity.ProcessStartedAt != shell.ProcessStartedAt)
        {
            probe.ReportFailure(Hosting.LogFailureStage.ShellWindowOwner, ConsoleAssociationProbe.Elapsed(started));
            throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED);
        }
        await probe.WriteInputAsync(shell, window, payload, async (ids, probeId, cancellation) =>
        {
            tree.VerifyConsoleMembers(shell, ids, probeId, cancellation);
            VerifyRelationship(started, cancellation);
            await verifyReference(cancellation);
        }, token);
    }

    public async ValueTask RequestExitAsync(CancellationToken token)
    {
        await VerifyBindingAsync(token);
        await states.CloseAsync(window.WindowId, token);
    }

    public void Dispose() { /* 管理プロセスを終了せず、共通レジストリの所有権を維持する。 */ }
}
