using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Kugutsu.Hosting;

namespace Kugutsu.ChromeHost;

internal static class Program
{
    private static void Report(Exception? error) =>
        Console.Error.WriteLine($"Kugutsu Chrome host: {error?.GetType().Name ?? "failure"}");

    private static async Task<int> Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Report(e.Exception); e.SetObserved(); };
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "kugutsu.chrome.json");
            using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
            var origin = manifest.RootElement.GetProperty("allowed_origins").EnumerateArray().Single().GetString();
            if (args.Length < 1 || args[0] != origin ||
                !System.Text.RegularExpressions.Regex.IsMatch(args[0], @"\Achrome-extension://[a-p]{32}/\z"))
            { throw new UnauthorizedAccessException(); }
            using var pipe = new NamedPipeClientStream(".", ChromeWire.Name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(5000);
            ChromeWire.VerifyPeer(pipe);
            var output = Console.OpenStandardOutput();
            // Chromeの標準入力の読み取りは同期ハンドルで待つため、別のワーカーに分ける。
            var fromChrome = Task.Run(() => RelayAsync(Console.OpenStandardInput(), pipe));
            var fromApp = RelayAsync(pipe, output);
            await await Task.WhenAny(fromChrome, fromApp);
            return 0;
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception e) { Report(e); return 1; }
    }

    private static async Task RelayAsync(Stream source, Stream target)
    {
        while (true)
        {
            var message = await ChromeWire.ReadAsync(source, default);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ChromeWire.WriteAsync(target, message, timeout.Token);
        }
    }
}
