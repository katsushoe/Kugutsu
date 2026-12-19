using Kugutsu.Contracts;

namespace Kugutsu.App;

internal interface IKeyboardShellBinding : IManagedShellBinding
{
    ValueTask FocusAsync(CancellationToken token);
    ValueTask VerifyFocusAsync(CancellationToken token);
}

/// <summary>前面化せず、シェルのコンソール入力バッファへ直接書き込める入力先。</summary>
internal interface IConsoleInputBinding : IManagedShellBinding
{
    ValueTask WriteInputAsync(ConsoleInputPayload payload, Func<CancellationToken, ValueTask> verifyReference, CancellationToken token);
}

/// <summary>
/// セッション入力先を再照合し、文字とキーを順番に送る。PowerShellの専用コンソールは入力バッファへ直接書き込み、
/// Windows Terminalは前面化とフォーカスの確認を経てキーボード入力として送る。
/// </summary>
internal sealed class ShellInputOperations(ShellSessionRegistry sessions, WindowStateOperations windows, KeyboardOperations keyboard)
{
    internal OperationDefinition TerminalDefinition() => Definition("terminal.send_keys", ShellSessionKind.Terminal);
    internal OperationDefinition PowerShellDefinition() => Definition("powershell.send_keys", ShellSessionKind.PowerShell);

    private OperationDefinition Definition(string name, ShellSessionKind kind) => new(name,
        ArgumentSchema.Object([
            new("sessionId", ArgumentSchema.String(35, 35)),
            new("text", ArgumentSchema.String(65536, 1), false),
            new("keySequence", ArgumentSchema.Array(ArgumentSchema.Object([
                new("key", ArgumentSchema.String(16, 1, KeyboardOperations.KeyNames)),
                new("modifiers", ArgumentSchema.Array(ArgumentSchema.String(5, 3, KeyboardOperations.ModifierNames), 4), false)]), 100, 1), false)]),
        async (args, token) =>
        {
            var id = args.GetProperty("sessionId").GetString()!;
            // PowerShellの専用コンソールは書込み時に補助プロセスで所属を照合するため、ここでは参照の世代だけを確認する。
            var session = kind == ShellSessionKind.PowerShell
                ? await sessions.ResolveWithoutBindingAsync(id, kind, token)
                : await sessions.ResolveAsync(id, kind, token);
            if (session.Binding is IConsoleInputBinding console)
            {
                var payload = new ConsoleInputPayload(args.TryGetProperty("text", out var value) ? value.GetString()! : string.Empty,
                    args.TryGetProperty("keySequence", out var items)
                        ? items.EnumerateArray().Select(item => KeyboardOperations.ToConsoleKey(item.GetProperty("key").GetString()!,
                            KeyboardOperations.ReadModifiers(item))).ToArray()
                        : []);
                await console.WriteInputAsync(payload, async cancellation =>
                {
                    // 補助プロセスが接続中のため、ここで別の所属確認を起動せず参照の世代だけを再照合する。
                    var current = await sessions.ResolveWithoutBindingAsync(id, kind, cancellation);
                    if (current.Reference != session.Reference || !ReferenceEquals(current.Binding, console))
                    { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
                }, token);
                return ResponseJson.ToElement(new { sessionId = id, windowId = session.Reference.Window.WindowId,
                    inputSent = true, sentTextUnits = payload.Text.Length, sentKeys = payload.Keys.Count,
                    commandCompletion = "not_observed" });
            }
            if (session.Binding is not IKeyboardShellBinding binding)
            { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
            await windows.ActivateAsync(session.Reference.Window.WindowId, token);
            await VerifyReference(token);
            await binding.FocusAsync(token);
            var sentTextUnits = 0;
            var sentKeys = 0;
            if (args.TryGetProperty("text", out var text))
            {
                var content = text.GetString()!;
                await keyboard.TypeTextAsync(session.Reference.Window.WindowId, content, token, VerifyFocus);
                sentTextUnits = content.Length;
            }
            if (args.TryGetProperty("keySequence", out var keys))
            {
                foreach (var item in keys.EnumerateArray())
                {
                    await keyboard.PressAsync(session.Reference.Window.WindowId, item.GetProperty("key").GetString()!,
                        KeyboardOperations.ReadModifiers(item), token, VerifyFocus);
                    sentKeys++;
                }
            }
            return ResponseJson.ToElement(new { sessionId = id, windowId = session.Reference.Window.WindowId,
                inputSent = true, sentTextUnits, sentKeys, commandCompletion = "not_observed" });

            async ValueTask VerifyReference(CancellationToken cancellation)
            {
                var current = await sessions.ResolveAsync(id, kind, cancellation);
                if (current.Reference != session.Reference || !ReferenceEquals(current.Binding, binding))
                { throw new WindowReferenceException(ErrorCode.SESSION_TARGET_UNRESOLVED); }
            }

            async ValueTask VerifyFocus(CancellationToken cancellation)
            {
                await VerifyReference(cancellation);
                windows.VerifyInputTarget(session.Reference.Window.WindowId, cancellation);
                await binding.VerifyFocusAsync(cancellation);
                windows.VerifyInputTarget(session.Reference.Window.WindowId, cancellation);
            }
        }, args => ShellSessionRegistry.IsValidId(args.GetProperty("sessionId").GetString())
            && (args.TryGetProperty("text", out _) || args.TryGetProperty("keySequence", out _))
            && (!args.TryGetProperty("text", out var text) || KeyboardOperations.ValidText(text.GetString()!))
            && (!args.TryGetProperty("keySequence", out var keys) || keys.EnumerateArray().All(item =>
                KeyboardOperations.ReadModifiers(item).Distinct(StringComparer.Ordinal).Count() == KeyboardOperations.ReadModifiers(item).Length
                // コンソール入力バッファにはWinキーの押下状態がないため、PowerShellではWin修飾を受け付けない。
                && (kind != ShellSessionKind.PowerShell || !KeyboardOperations.ReadModifiers(item).Contains("Win", StringComparer.Ordinal)))));
}
