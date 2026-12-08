using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Kugutsu.Hosting;

namespace Kugutsu.McpProxy;

/// <summary>Creates exactly one logical owner and holds its credentials only in memory.</summary>
internal sealed class ProxySession(HttpClient client, Uri endpoint, int timeoutSeconds,
    ILogger logger, CancellationToken lifetime) : IDisposable
{
    private static readonly TimeSpan MaxConnectDelay = TimeSpan.FromSeconds(5);
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _headers = [];
    private Task? _initialization;
    private byte[]? _resumeCredential;

    /// <summary>Shared SDK headers populated before the first MCP transmission, then left unchanged.</summary>
    public IDictionary<string, string> TransportHeaders => _headers;

    /// <summary>Coalesces initial callers. A failed issuance is never automatically repeated.</summary>
    public Task EnsureAsync(CancellationToken token)
    {
        lock (_gate) { return (_initialization ??= InitializeAsync()).WaitAsync(token); }
    }

    /// <summary>Allows shutdown to observe and finish the private initialization task.</summary>
    public Task Completion { get { lock (_gate) { return _initialization ?? Task.CompletedTask; } } }

    /// <summary>Confirms the existing logical owner after reachability recovery, without reissuing it.</summary>
    public async Task ResumeAsync(CancellationToken token)
    {
        if (_resumeCredential is null || !_headers.TryGetValue(SessionProtocol.IdHeader, out var id))
        { throw new ProxyException(LogError.McpSessionFailed); }
        using var request = new HttpRequestMessage(HttpMethod.Post, SessionProtocol.ResumeEndpoint(endpoint))
        { Content = new ByteArrayContent([]) };
        request.Headers.Add(SessionProtocol.IdHeader, id);
        request.Headers.Add(SessionProtocol.ResumeHeader, Encoding.ASCII.GetString(_resumeCredential));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        { throw new ProxyException(LogError.McpAuthenticationFailed); }
        if (response.StatusCode != HttpStatusCode.OK)
        {
            // 一時的なHTTP障害は回復周期へ戻す。確認は冪等で操作や資格情報を変更しない。
            if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            { throw new HttpRequestException("Session confirmation failed.", null, response.StatusCode); }
            throw new ProxyException(LogError.McpSessionFailed);
        }
        try
        {
            await InspectResponseAsync(response, root =>
            {
                if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2
                    || !string.Equals(root.GetProperty("sessionId").GetString(), id, StringComparison.Ordinal)
                    || root.GetProperty("resumed").ValueKind != JsonValueKind.True)
                { throw new ProxyException(LogError.McpSessionFailed); }
            }, token);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException)
        { throw new ProxyException(LogError.McpSessionFailed); }
    }

    private async Task InitializeAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        HttpRequestException? refused = null;
        try
        {
            using var response = await SendIssuanceAsync(deadline.Token, failure => refused = failure);
            refused = null;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            { throw new ProxyException(LogError.McpAuthenticationFailed); }
            if (response.StatusCode != HttpStatusCode.Created)
            {
                // 上限到達の503等を区別できるよう、状態コードだけを記録する。
                logger.WriteStatus(LogFailureStage.Session, (int)response.StatusCode, LogError.McpSessionFailed);
                throw new ProxyException(LogError.McpSessionFailed);
            }
            if (response.Content.Headers.ContentType?.MediaType != "application/json")
            { throw new ProxyException(LogError.McpSessionFailed); }
            await InspectResponseAsync(response, root =>
            {
                if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3)
                { throw new ProxyException(LogError.McpSessionFailed); }
                var id = root.GetProperty("sessionId").GetString();
                var credential = root.GetProperty("credential").GetString();
                var resume = root.GetProperty("resumeCredential").GetString();
                if (!Guid.TryParseExact(id, "N", out _) || !SessionProtocol.IsCredential(credential)
                    || !SessionProtocol.IsCredential(resume)) { throw new ProxyException(LogError.McpSessionFailed); }
                _resumeCredential = Encoding.ASCII.GetBytes(resume!);
                _headers.Add(SessionProtocol.IdHeader, id!);
                _headers.Add(SessionProtocol.CredentialHeader, credential!);
            }, deadline.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
        catch (ProxyException) { throw; }
        catch (OperationCanceledException) when (refused is not null)
        {
            // 本体が期限まで待ち受けなかった。発行要求は一度も届いていない。
            logger.WriteFailure(LogFailureStage.Session, refused);
            throw new ProxyException(LogError.McpTransportFailed);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException
            or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // 例外の型分類だけを残し、文言や資格情報を含む可能性のある本文は保存しない。
            logger.WriteFailure(LogFailureStage.Session, exception);
            throw new ProxyException(LogError.McpSessionFailed);
        }
    }

    /// <summary>
    /// Sends the issuance request, repeating it only while the connection itself is refused.
    /// A refused connection proves the request never reached the server, so no owner can be duplicated.
    /// </summary>
    private async Task<HttpResponseMessage> SendIssuanceAsync(CancellationToken token,
        Action<HttpRequestException> onRefused)
    {
        var delay = TimeSpan.FromMilliseconds(500);
        var reported = false;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, SessionProtocol.IssuanceEndpoint(endpoint))
            { Content = new ByteArrayContent([]) };
            try { return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token); }
            catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConnectionError)
            {
                onRefused(exception);
                if (!reported)
                {
                    // 本体の起動待ちや一時停止。最初の1回だけ記録し、待機ごとにログを増やさない。
                    logger.WriteEvent(LogLevel.Warning, LogEvent.McpReconnecting, LogOutcome.Failed,
                        error: LogError.McpTransportFailed);
                    reported = true;
                }
                var jittered = delay * (1d + Random.Shared.NextDouble() * 0.2d);
                await Task.Delay(jittered, token);
                delay = TimeSpan.FromTicks(Math.Min(MaxConnectDelay.Ticks, delay.Ticks * 2));
            }
        }
    }

    private static async Task InspectResponseAsync(HttpResponseMessage response, Action<JsonElement> inspect,
        CancellationToken token)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
        { throw new ProxyException(LogError.McpSessionFailed); }
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var bytes = new byte[2049];
        try
        {
            var length = 0;
            while (length < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(length), token);
                if (read == 0) { break; }
                length += read;
            }
            if (length == 0 || length > 2048) { throw new ProxyException(LogError.McpSessionFailed); }
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
            inspect(document.RootElement);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>Never displays credentials in diagnostic formatting.</summary>
    public override string ToString() => "(redacted)";

    /// <summary>Releases headers and clears the owned resumption credential bytes after shutdown.</summary>
    public void Dispose()
    {
        _headers.Clear();
        if (_resumeCredential is not null) { CryptographicOperations.ZeroMemory(_resumeCredential); }
    }
}
