﻿using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Kugutsu.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Kugutsu.ConsoleProbe;

/// <summary>
/// 短命な別プロセスでコンソールの対応関係を確認する。<c>--input</c>指定時だけ、本体の照合後に受け取った文字・キーを
/// 対象コンソールの入力バッファへ書き込む。終了要求は行わない。
/// </summary>
internal static class Program
{
    private const string InputMode = "--input";
    private const int MaxPayloadBytes = 1024 * 1024;
    private const int MaxTextUnits = 65536;
    private const int MaxKeys = 100;
    private const int RecordChunk = 512;

    private static async Task<int> Main(string[] args)
    {
        using var provider = new StructuredLogProvider(LogComponent.ConsoleProbe,
            static line => System.Diagnostics.Trace.WriteLine(line), static () => Environment.Exit(1));
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(provider));
        var logger = factory.CreateLogger("Kugutsu.ConsoleProbe");
        AppDomain.CurrentDomain.UnhandledException += (_, _) =>
        {
            logger.WriteEvent(LogLevel.Error, LogEvent.UnhandledFailure, LogOutcome.Failed, error: LogError.UnexpectedFailure);
            Environment.Exit(1);
        };
        TaskScheduler.UnobservedTaskException += (_, error) =>
        {
            error.SetObserved();
            logger.WriteEvent(LogLevel.Error, LogEvent.UnhandledFailure, LogOutcome.Failed, error: LogError.UnexpectedFailure);
            Environment.Exit(1);
        };
        try
        {
            var paths = InstallationPaths.FromExecutableDirectory(AppContext.BaseDirectory);
            provider.OpenFile(paths);
            provider.ApplySettings(SettingsLoader.Load(paths));
            logger.WriteEvent(LogLevel.Information, LogEvent.Startup, LogOutcome.Started);
            var input = args.Length == 4 && string.Equals(args[0], InputMode, StringComparison.Ordinal);
            var offset = input ? 1 : 0;
            if (args.Length != 3 + offset
                || !uint.TryParse(args[offset], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == 0
                || !long.TryParse(args[offset + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var started) || started <= 0
                || !ulong.TryParse(args[offset + 2], NumberStyles.None, CultureInfo.InvariantCulture, out var window) || window == 0)
            { throw new ArgumentException("Invalid probe arguments."); }
            await using var output = Console.OpenStandardOutput();
            if (GetConsoleWindow() != 0) { throw new InvalidOperationException("Probe already has a console."); }
            using var process = OpenProcess(0x1000, false, pid);
            if (process.IsInvalid || !GetProcessTimes(process, out var actual, out _, out _, out _) || actual != started)
            { throw new InvalidOperationException("Probe target changed."); }
            if (!AttachConsole(pid)) { throw new Win32Exception(); }
            var written = 0;
            uint[] clients;
            try
            {
                clients = ReadClients(process, pid, started, window);
                if (input)
                {
                    // 本体が所属を照合するまで入力内容を受け取らない。1行目は照合用のメタデータだけを返す。
                    await WriteJsonLineAsync(output, new { processId = pid, processStartedAt = started,
                        windowHandle = window, probeProcessId = Environment.ProcessId, processIds = clients });
                    var payload = await ReadPayloadAsync();
                    if (payload is null)
                    {
                        logger.WriteEvent(LogLevel.Information, LogEvent.Shutdown, LogOutcome.Cancelled);
                        return 2;
                    }
                    // 照合後にコンソールの構成が変わっていれば書き込まない。
                    var current = ReadClients(process, pid, started, window);
                    if (current.Length != clients.Length || current.Except(clients).Any())
                    { throw new InvalidOperationException("Console association changed."); }
                    written = WriteInput(payload);
                }
            }
            finally { if (!FreeConsole()) { throw new Win32Exception(); } }
            if (input) { await WriteJsonLineAsync(output, new { deliveredInputs = written }); }
            else
            {
                await JsonSerializer.SerializeAsync(output, new { processId = pid, processStartedAt = started,
                    windowHandle = window, probeProcessId = Environment.ProcessId, processIds = clients });
                await output.FlushAsync();
            }
            logger.WriteEvent(LogLevel.Information, LogEvent.Shutdown, LogOutcome.Succeeded);
            return 0;
        }
        catch (Exception error)
        {
            logger.WriteEvent(LogLevel.Error, LogEvent.OperationCompleted, LogOutcome.Failed, error: AuditLog.Classify(error));
            logger.WriteEvent(LogLevel.Error, LogEvent.Shutdown, LogOutcome.Failed);
            return 1;
        }
    }

    private static uint[] ReadClients(SafeProcessHandle process, uint pid, long started, ulong window)
    {
        if (unchecked((ulong)(nuint)GetConsoleWindow()) != window)
        { throw new InvalidOperationException("Console window differs."); }
        var ids = new uint[1024];
        var count = GetConsoleProcessList(ids, (uint)ids.Length);
        if (count is 0 or > 1024 || !GetProcessTimes(process, out var actual, out _, out _, out _) || actual != started)
        { throw new InvalidOperationException("Console association unavailable."); }
        var clients = ids[..(int)count];
        if (!clients.Contains(pid) || !clients.Contains((uint)Environment.ProcessId) || clients.Any(id => id == 0)
            || clients.Distinct().Count() != clients.Length)
        { throw new InvalidOperationException("Console association differs."); }
        return clients;
    }

    private static async Task WriteJsonLineAsync<T>(Stream output, T value)
    {
        await JsonSerializer.SerializeAsync(output, value);
        output.WriteByte((byte)'\n');
        await output.FlushAsync();
    }

    private sealed record KeyPayload(ushort Code, bool Extended, bool Ctrl, bool Alt, bool Shift);
    private sealed record InputPayload(string Text, KeyPayload[] Keys);

    /// <summary>標準入力の終端までを読む。空なら本体が書込みを取りやめたものとしてnullを返す。</summary>
    private static async Task<InputPayload?> ReadPayloadAsync()
    {
        await using var stream = Console.OpenStandardInput();
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + count > MaxPayloadBytes) { throw new InvalidDataException("Input payload too large."); }
            buffer.Write(chunk, 0, count);
        }
        if (buffer.Length == 0) { return null; }
        using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2)
        { throw new InvalidDataException("Invalid input payload."); }
        var text = root.GetProperty("text").GetString() ?? throw new InvalidDataException("Invalid input payload.");
        var keys = root.GetProperty("keys").EnumerateArray().Select(item => new KeyPayload(
            item.GetProperty("code").GetUInt16(), item.GetProperty("extended").GetBoolean(), item.GetProperty("ctrl").GetBoolean(),
            item.GetProperty("alt").GetBoolean(), item.GetProperty("shift").GetBoolean())).ToArray();
        if (text.Length > MaxTextUnits || text.Contains('\0') || keys.Length > MaxKeys || (text.Length == 0 && keys.Length == 0)
            || keys.Any(key => key.Code is 0 or > 254))
        { throw new InvalidDataException("Invalid input payload."); }
        return new InputPayload(text, keys);
    }

    /// <summary>
    /// 文字列を先に、続けてキーを、押下と解放の組で入力バッファへ書き込む。修飾がCtrlだけのCは、キーボードと同じく
    /// その時点のコンソールが処理済み入力（ENABLE_PROCESSED_INPUT）ならCtrl+Cシグナルとして、そうでなければキーとして送る。
    /// 送った文字・キーの件数を返す。
    /// </summary>
    private static int WriteInput(InputPayload payload)
    {
        using var handle = CreateFileW("CONIN$", 0xC0000000, 3, 0, 3, 0, 0);
        if (handle.IsInvalid) { throw new Win32Exception(); }
        // 自分自身はCtrl+Cシグナルで終了しないようにする。
        if (!SetConsoleCtrlHandler(0, true)) { throw new Win32Exception(); }
        var pending = new List<InputRecord>();
        var delivered = 0;
        foreach (var character in payload.Text) { AddPair(pending, CharacterRecord(character)); delivered++; }
        foreach (var key in payload.Keys)
        {
            if (key is { Code: 0x43, Ctrl: true, Alt: false, Shift: false })
            {
                Flush(handle, pending);
                if (!GetConsoleMode(handle, out var mode)) { throw new Win32Exception(); }
                if ((mode & ProcessedInput) != 0)
                {
                    if (!GenerateConsoleCtrlEvent(0, 0)) { throw new Win32Exception(); }
                    delivered++;
                    continue;
                }
            }
            AddPair(pending, KeyRecord(key));
            delivered++;
        }
        Flush(handle, pending);
        return delivered;
    }

    private static void Flush(SafeFileHandle handle, List<InputRecord> pending)
    {
        var all = pending.ToArray();
        pending.Clear();
        for (var offset = 0; offset < all.Length; offset += RecordChunk)
        {
            var count = Math.Min(RecordChunk, all.Length - offset);
            if (!WriteConsoleInputW(handle, all[offset..(offset + count)], (uint)count, out var done)) { throw new Win32Exception(); }
            if (done != count) { throw new IOException("Console input partially written."); }
        }
    }

    private static void AddPair(List<InputRecord> records, InputRecord down)
    {
        records.Add(down);
        var up = down;
        up.KeyDown = 0;
        records.Add(up);
    }

    private static InputRecord CharacterRecord(char character)
    {
        // 現在のキーボード配列で対応するキーがあれば仮想キーとShiftを付け、Ctrl・Altを要する文字は文字だけで送る。
        var scan = VkKeyScanW(character);
        ushort code = 0;
        uint state = 0;
        if (scan != -1 && (scan & 0x600) == 0)
        {
            code = (ushort)(scan & 0xff);
            if ((scan & 0x100) != 0) { state |= ShiftPressed; }
        }
        return Record(code, character, state);
    }

    private static InputRecord KeyRecord(KeyPayload key)
    {
        uint state = (key.Extended ? EnhancedKey : 0) | (key.Ctrl ? LeftCtrlPressed : 0)
            | (key.Alt ? LeftAltPressed : 0) | (key.Shift ? ShiftPressed : 0);
        return Record(key.Code, KeyCharacter(key), state);
    }

    private static char KeyCharacter(KeyPayload key) => key.Code switch
    {
        >= 0x41 and <= 0x5a when key.Ctrl => (char)(key.Code - 0x40),
        >= 0x41 and <= 0x5a => key.Shift ? (char)key.Code : char.ToLowerInvariant((char)key.Code),
        >= 0x30 and <= 0x39 when !key.Shift && !key.Ctrl => (char)key.Code,
        0x0d => '\r', 0x09 => '\t', 0x1b => '\u001b', 0x08 => '\b', 0x20 => ' ',
        _ => '\0'
    };

    private static InputRecord Record(ushort code, char character, uint state) => new()
    {
        EventType = 1, KeyDown = 1, RepeatCount = 1, VirtualKeyCode = code,
        VirtualScanCode = code == 0 ? (ushort)0 : (ushort)MapVirtualKeyW(code, 0), UnicodeChar = character, ControlKeyState = state
    };

    private const uint ProcessedInput = 0x1;
    private const uint LeftAltPressed = 0x2, LeftCtrlPressed = 0x8, ShiftPressed = 0x10, EnhancedKey = 0x100;

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct InputRecord
    {
        [FieldOffset(0)] public ushort EventType;
        [FieldOffset(4)] public int KeyDown;
        [FieldOffset(8)] public ushort RepeatCount;
        [FieldOffset(10)] public ushort VirtualKeyCode;
        [FieldOffset(12)] public ushort VirtualScanCode;
        // charは既定でANSI 1バイトへ変換されるため、UTF-16単位をそのまま渡すushortで保持する。
        [FieldOffset(14)] public ushort UnicodeChar;
        [FieldOffset(16)] public uint ControlKeyState;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeConsole();
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetConsoleWindow();
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetConsoleProcessList([Out] uint[] processIds, uint count);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteConsoleInputW(SafeFileHandle input, [In] InputRecord[] records, uint count, out uint written);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(SafeFileHandle handle, out uint mode);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(nint handler, [MarshalAs(UnmanagedType.Bool)] bool add);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroupId);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanW(char character);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);
}
