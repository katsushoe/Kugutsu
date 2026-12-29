using System.Text.Json;
using Kugutsu.Contracts;

namespace Kugutsu.App;

internal static class TargetLeaseTests
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    internal static async Task RunAsync()
    {
        var clock = new Clock();
        var first = new OperationExecutionContext(Guid.NewGuid(), null);
        var other = new OperationExecutionContext(Guid.NewGuid(), null);
        var tab = new { tabId = Guid.NewGuid() };
        var secondTab = new { tabId = Guid.NewGuid() };
        var calls = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OperationDefinition Stub(string name) => new(name, ArgumentSchema.Object([]), async (_, _) =>
        {
            ++calls;
            if (name == "mouse.scroll") { await waiting.Task; }
            if (name == "window.close") { throw new WindowReferenceException(ErrorCode.WINDOW_NOT_FOUND); }
            return null;
        });
        var dispatcher = new OperationDispatcher([
            Stub("keyboard.type_text"), Stub("mouse.click"), Stub("mouse.scroll"), Stub("window.close"),
            Stub("window.activate"), Stub("window.list"), Stub("control.invoke"), Stub("chrome.list"),
            new("chrome.read", ArgumentSchema.Object([new("tabId", ArgumentSchema.String(36, 36))]),
                (_, _) => ValueTask.FromResult<JsonElement?>(null))], clock: clock);

        async Task Call(OperationExecutionContext owner, string name, object? input = null, ErrorCode? expected = null)
        {
            var command = JsonSerializer.SerializeToElement(new { name, args = input ?? new { } });
            if (!dispatcher.TryPrepare(command, out var op, out _)) { throw new Exception(name); }
            try { await dispatcher.ExecuteAsync(op, default, owner); }
            catch (WindowReferenceException e) when (e.Code == expected) { return; }
            if (expected != null) { throw new Exception(name + " expected " + expected); }
        }
        const ErrorCode busy = ErrorCode.TARGET_BUSY;
        await Call(first, "window.close", expected: ErrorCode.WINDOW_NOT_FOUND);
        await Call(other, "keyboard.type_text");
        foreach (var name in new[] { "mouse.click", "keyboard.type_text", "window.activate", "control.invoke", "target.acquire" })
        { await Call(first, name, expected: busy); }
        if (calls != 2) { throw new Exception("Conflicting handler ran"); }
        await Call(first, "window.list");
        await Call(first, "chrome.read", tab);
        await Call(other, "chrome.list");
        await Call(other, "chrome.read", secondTab);
        await Call(other, "chrome.read", tab, busy);
        await Call(other, "target.release", tab, busy);
        await Call(other, "target.renew", tab, busy);
        await Call(other, "target.release");
        await Call(first, "target.acquire");
        clock.Seconds = 59;
        await Call(first, "target.renew", tab);
        await Call(first, "window.activate");
        clock.Seconds = 60;
        await Call(other, "mouse.click", expected: busy);
        await Call(other, "chrome.read", tab, busy);
        await Call(other, "target.renew", secondTab, ErrorCode.TARGET_NOT_OWNED);
        clock.Seconds = 119;
        await Call(other, "chrome.read", tab);
        await Call(first, "chrome.read", tab, busy);
        var running = Call(other, "mouse.scroll");
        clock.Seconds = 200;
        await Call(first, "mouse.click", expected: busy);
        waiting.SetResult();
        await running;
        await Call(first, "mouse.click", expected: busy);
        await Call(other, "target.release");
        await Call(first, "mouse.click");
        Console.Error.WriteLine("PASS target ownership, exclusion, renewal, expiry and release");
    }
}
