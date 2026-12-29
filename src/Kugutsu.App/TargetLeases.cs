using System.Text.Json;
using Kugutsu.Contracts;

namespace Kugutsu.App;

/// <summary>操作キューの実行時に認証済みの所有者を照合する。空のGUIDはデスクトップ専用。</summary>
internal sealed class TargetLeases(TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private sealed record Entry(Guid Owner, long CompletedAt, bool Running);
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly object _gate = new();

    internal IEnumerable<OperationDefinition> Definitions()
    {
        yield return Command("acquire", ArgumentSchema.Object([]));
        var args = ArgumentSchema.Object([new("tabId", ArgumentSchema.String(36, 36), false)]);
        yield return Command("renew", args);
        yield return Command("release", args);
    }

    private OperationDefinition Command(string action, ArgumentSchema schema) =>
        new("target." + action, schema, (_, _) => throw new WindowReferenceException(ErrorCode.ACCESS_DENIED),
            args => !args.TryGetProperty("tabId", out var id) ||
                Guid.TryParseExact(id.GetString(), "D", out var tab) && tab != Guid.Empty,
            (args, context, _) => ValueTask.FromResult<JsonElement?>(Change(action,
                args.TryGetProperty("tabId", out var id) ? id.GetGuid() : Guid.Empty, context.OwnerId)));

    private JsonElement Change(string action, Guid key, Guid owner)
    {
        lock (_gate)
        {
            var current = Find(key, owner);
            if (current is null && action != "acquire")
            { throw new WindowReferenceException(ErrorCode.TARGET_NOT_OWNED); }
            if (action == "release")
            {
                _entries.Remove(key);
                return JsonSerializer.SerializeToElement(new { released = true });
            }
            _entries[key] = new(owner, clock.GetTimestamp(), false);
            return JsonSerializer.SerializeToElement(new { leaseSeconds = (int)Lifetime.TotalSeconds });
        }
    }

    private Entry? Find(Guid key, Guid owner)
    {
        if (owner == Guid.Empty) { throw new WindowReferenceException(ErrorCode.ACCESS_DENIED); }
        var now = clock.GetTimestamp();
        foreach (var (id, entry) in _entries)
        {
            if (!entry.Running && clock.GetElapsedTime(entry.CompletedAt, now) >= Lifetime)
            { _entries.Remove(id); }
        }
        if (!_entries.TryGetValue(key, out var current)) { return null; }
        if (current.Running || current.Owner != owner) { throw new WindowReferenceException(ErrorCode.TARGET_BUSY); }
        return current;
    }

    private static Guid? Target(PreparedOperation operation) => operation.Name switch
    {
        "chrome.read" or "chrome.fill" or "chrome.click" => operation.Arguments.GetProperty("tabId").GetGuid(),
        "window.list" or "window.get" or "control.find" or "control.get_state" or "control.get_value"
            or "grid.get_cell" or "browser.get_default" or "browser.list_installed" => null,
        _ => operation.Name.Split('.')[0] switch
        {
            "mouse" or "keyboard" or "window" or "control" or "grid" or "terminal" or "powershell"
                or "app" or "browser" or "dom" => Guid.Empty,
            _ => null
        }
    };

    internal async ValueTask<JsonElement?> ExecuteAsync(PreparedOperation operation, Guid owner,
        Func<ValueTask<JsonElement?>> execute)
    {
        if (Target(operation) is not { } key) { return await execute(); }
        Entry? prior;
        lock (_gate)
        {
            prior = Find(key, owner);
            _entries[key] = new(owner, 0, true);
        }
        var succeeded = false;
        try
        {
            var result = await execute();
            succeeded = true;
            return result;
        }
        finally
        {
            lock (_gate)
            {
                if (succeeded) { _entries[key] = new(owner, clock.GetTimestamp(), false); }
                else if (prior is not null) { _entries[key] = prior; }
                else { _entries.Remove(key); }
            }
        }
    }
}
