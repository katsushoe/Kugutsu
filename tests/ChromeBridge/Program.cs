using Kugutsu.Contracts;
using Kugutsu.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Kugutsu.App;

// Isolated console fixture: the production dispatcher and bridge, no installed tray app or MCP credentials.
internal sealed record SignalBatchBindings;
internal sealed class WindowReferenceException(ErrorCode code) : Exception
{
    internal ErrorCode Code => code;
}
internal static class Program
{
    private static async Task Main(string[] args)
    {
        await TargetLeaseTests.RunAsync();
        if (args is ["--leases-only"]) { return; }
        foreach (int size in new[] { -1, 0, 262145 })
        {
            using var input = new MemoryStream(BitConverter.GetBytes(size));
            try { await ChromeWire.ReadAsync(input, default); throw new Exception("Accepted invalid frame"); }
            catch (InvalidDataException) { /* Expected */ }
        }
        using var service = new ChromeBridge(new TestLogger());
        await service.StartAsync(default);
        ThreadPool.SetMinThreads(12, 12);
        var dispatcher = new OperationDispatcher(service.Definitions());
        var context = new OperationExecutionContext(Guid.NewGuid(), null);
        Console.WriteLine("ready");
        while (await Task.Run(Console.ReadLine) is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory,"test.log"),DateTime.Now.ToString("T")+" check "+doc.RootElement.GetProperty("name").GetString()+Environment.NewLine);
            if (!dispatcher.TryPrepare(doc.RootElement, out var operation, out _))
            { Console.WriteLine("""{"error":"INVALID_ARGUMENT"}"""); continue; }
            try { Console.WriteLine((await dispatcher.ExecuteAsync(operation, default, context))!.Value.GetRawText()); }
            catch (WindowReferenceException error)
            { Console.WriteLine(JsonSerializer.Serialize(new { error = error.Code.ToString() })); }
        }
        await service.StopAsync(default);
    }
    private sealed class TestLogger : ILogger<ChromeBridge>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState:notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> format)
            => File.AppendAllText(Path.Combine(AppContext.BaseDirectory,"test.log"),format(state,error)+Environment.NewLine);
    }
}
