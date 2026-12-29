using System.IO.Pipes;
using System.Text.Json;
using Kugutsu.Contracts;
using Kugutsu.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kugutsu.App;

/// <summary>拡張からは送信済み要求とIDが一致する応答だけを受け取る。</summary>
internal sealed class ChromeBridge(ILogger<ChromeBridge> logger) : BackgroundService
{
    private sealed record Pending(Guid Id, TaskCompletionSource<JsonElement> Reply);
    private sealed class Connection(NamedPipeServerStream pipe)
    {
        internal NamedPipeServerStream Pipe { get; } = pipe;
        internal Pending? Current;
    }
    private readonly SemaphoreSlim _serial = new(1, 1);
    private Connection? _connected;

    internal IEnumerable<OperationDefinition> Definitions()
    {
        yield return Define("list", []);
        ArgumentProperty tab = new("tabId", ArgumentSchema.String(36, 36));
        ArgumentProperty selector = new("selector", ArgumentSchema.String(512, 1));
        yield return Define("read", [tab, selector]);
        yield return Define("fill", [tab, selector, new("text", ArgumentSchema.String(4096))]);
        yield return Define("click", [tab, selector]);
    }

    private OperationDefinition Define(string action, ArgumentProperty[] fields) =>
        new("chrome." + action, ArgumentSchema.Object(fields),
            (args, token) => SendAsync(action, args, token),
            args => action == "list" || Guid.TryParseExact(args.GetProperty("tabId").GetString(), "D", out var id) && id != Guid.Empty);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(ChromeWire.Name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
                await pipe.WaitForConnectionAsync(stoppingToken);
                ChromeWire.VerifyPeer(pipe);
                var link = new Connection(pipe);
                Volatile.Write(ref _connected, link);
                await ChromeWire.WriteAsync(pipe, """{"ready":true}"""u8.ToArray(), stoppingToken);
                logger.LogDebug("Chrome handshake completed.");
                while (true)
                {
                    var bytes = await ChromeWire.ReadAsync(pipe, stoppingToken);
                    using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
                    var reply = doc.RootElement;
                    var pending = Volatile.Read(ref link.Current);
                    if (pending != null && reply.GetProperty("id").GetGuid() == pending.Id)
                    { pending.Reply.TrySetResult(reply.Clone()); }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (EndOfStreamException) { logger.LogDebug("Chrome disconnected."); }
            catch (Exception error) { logger.LogWarning("Chrome bridge stopped: {Kind} {Code}", error.GetType().Name, error.HResult); }
            finally
            {
                var previous = Interlocked.Exchange(ref _connected, null);
                if (previous != null)
                { Volatile.Read(ref previous.Current)?.Reply.TrySetException(new IOException("Chrome disconnected.")); }
            }
            await Task.Delay(250, stoppingToken);
        }
    }

    private async ValueTask<JsonElement?> SendAsync(string action, JsonElement args, CancellationToken token)
    {
        await _serial.WaitAsync(token);
        var link = Volatile.Read(ref _connected);
        try
        {
            var pending = new Pending(Guid.NewGuid(), new(TaskCreationOptions.RunContinuationsAsynchronously));
            if (link == null) { throw new WindowReferenceException(ErrorCode.BROWSER_CONNECTION_LOST); }
            Volatile.Write(ref link.Current, pending);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var request = JsonSerializer.SerializeToUtf8Bytes(new
            {
                id = pending.Id, action, args, expires = DateTimeOffset.UtcNow.AddSeconds(9).ToUnixTimeMilliseconds()
            });
            await ChromeWire.WriteAsync(link.Pipe, request, limit.Token);
            var result = await pending.Reply.Task.WaitAsync(limit.Token);
            if (result.TryGetProperty("error", out var error))
            {
                throw new WindowReferenceException(error.GetString() switch
                {
                    "BROWSER_TAB_NOT_FOUND" => ErrorCode.BROWSER_TAB_NOT_FOUND,
                    "DOM_ELEMENT_NOT_FOUND" => ErrorCode.DOM_ELEMENT_NOT_FOUND,
                    "DOM_ELEMENT_AMBIGUOUS" => ErrorCode.DOM_ELEMENT_AMBIGUOUS,
                    "DOM_ELEMENT_NOT_INTERACTABLE" => ErrorCode.DOM_ELEMENT_NOT_INTERACTABLE,
                    "INVALID_ARGUMENT" => ErrorCode.INVALID_ARGUMENT,
                    "TIMEOUT" => ErrorCode.TIMEOUT,
                    _ => ErrorCode.ACCESS_DENIED
                });
            }
            return result.GetProperty("data");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new WindowReferenceException(ErrorCode.TIMEOUT); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException or KeyNotFoundException)
        {
            logger.LogWarning("Chrome request failed: {Kind} {Code}", error.GetType().Name, error.HResult);
            throw new WindowReferenceException(ErrorCode.BROWSER_CONNECTION_LOST);
        }
        finally
        {
            if (link != null) { Volatile.Write(ref link.Current, null); }
            _serial.Release();
        }
    }
}
