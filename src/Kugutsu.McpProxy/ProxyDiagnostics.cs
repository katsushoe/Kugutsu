using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using Kugutsu.Hosting;

namespace Kugutsu.McpProxy;

/// <summary>Reduces relay exceptions to fixed categories so failures can be located without exception text.</summary>
internal static class ProxyDiagnostics
{
    /// <summary>Records where a relay failure was observed and which exception categories it carried.</summary>
    public static void WriteFailure(this ILogger logger, LogFailureStage stage, Exception exception,
        [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0) =>
        logger.WriteFailureDetail(LogLevel.Warning, Describe(stage, exception),
            exception is ProxyException failure ? failure.Reason : null, sourceFile, sourceLine);

    /// <summary>Records which task ended the relay before shutdown observed the remaining tasks.</summary>
    public static void WriteTrigger(this ILogger logger, LogFailureStage stage,
        [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0) =>
        logger.WriteFailureDetail(LogLevel.Warning, new LogFailureDetail(stage), null, sourceFile, sourceLine);

    /// <summary>Records a status-only failure such as a rejected reachability probe.</summary>
    public static void WriteStatus(this ILogger logger, LogFailureStage stage, int status, LogError error,
        [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0) =>
        logger.WriteFailureDetail(LogLevel.Warning,
            new LogFailureDetail(stage, LogFailureKind.HttpStatus, null, ValidStatus(status)), error,
            sourceFile, sourceLine);

    /// <summary>Builds the fixed metadata for an exception and its direct inner exception.</summary>
    public static LogFailureDetail Describe(LogFailureStage stage, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var inner = exception is AggregateException { InnerExceptions.Count: > 0 } aggregate
            ? aggregate.InnerExceptions[0] : exception.InnerException;
        return new LogFailureDetail(stage, Kind(exception), inner is null ? null : Kind(inner),
            StatusOf(exception) ?? (inner is null ? null : StatusOf(inner)));
    }

    /// <summary>Maps an exception to a category. More specific types are tested before their base types.</summary>
    public static LogFailureKind Kind(Exception exception) => exception switch
    {
        ProxyException => LogFailureKind.Proxy,
        HttpRequestException { StatusCode: not null } => LogFailureKind.HttpStatus,
        HttpRequestException => LogFailureKind.HttpNoStatus,
        InvalidDataException => LogFailureKind.InvalidData,
        TimeoutException => LogFailureKind.Timeout,
        OperationCanceledException => LogFailureKind.Cancelled,
        McpProtocolException => LogFailureKind.McpProtocol,
        McpException => LogFailureKind.Mcp,
        ObjectDisposedException => LogFailureKind.ObjectDisposed,
        InvalidOperationException => LogFailureKind.InvalidOperation,
        JsonException => LogFailureKind.Json,
        IOException => LogFailureKind.Io,
        AggregateException => LogFailureKind.Aggregate,
        _ => LogFailureKind.Other
    };

    private static int? StatusOf(Exception exception) =>
        exception is HttpRequestException { StatusCode: { } status } ? ValidStatus((int)status) : null;

    private static int? ValidStatus(int status) => status is >= 100 and <= 599 ? status : null;
}
