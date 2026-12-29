using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Kugutsu.Hosting;

/// <summary>Native Messagingと同じ長さ付きUTF-8フレームをローカルIPCにも用いる。</summary>
internal static class ChromeWire
{
    internal static string Name => "Kugutsu.Chrome." + ShutdownSignals.SessionSuffix();
    private const int Limit = 256 * 1024;

    internal static async Task<byte[]> ReadAsync(Stream input, CancellationToken token)
    {
        var header = new byte[4];
        await input.ReadExactlyAsync(header, token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > Limit) { throw new InvalidDataException("Invalid frame size."); }
        var bytes = new byte[length];
        await input.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    internal static async Task WriteAsync(Stream output, byte[] bytes, CancellationToken token)
    {
        if (bytes.Length is <= 0 or > Limit) { throw new InvalidDataException("Invalid frame size."); }
        var frame = new byte[4 + bytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, bytes.Length);
        bytes.CopyTo(frame, 4);
        await output.WriteAsync(frame, token);
        if (output is not PipeStream) { await output.FlushAsync(token); }
    }

    internal static void VerifyPeer(PipeStream pipe)
    {
        bool server = pipe is NamedPipeServerStream;
        int pid;
        if (!(server ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid)
            : GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid)))
        { throw new UnauthorizedAccessException(); }
        using var peer = Process.GetProcessById(pid);
        using var current = Process.GetCurrentProcess();
        var expected = Path.Combine(AppContext.BaseDirectory, server ? "Kugutsu.ChromeHost.exe" : "Kugutsu.exe");
        if (peer.SessionId != current.SessionId ||
            !string.Equals(peer.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase))
        { throw new UnauthorizedAccessException(); }
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
}
