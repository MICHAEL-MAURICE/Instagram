using System.Collections.Concurrent;

namespace Instagram.BuildingBlocks.Caching;

/// <summary>
/// Request coalescing: concurrent callers asking for the same key share one in-flight factory call.
/// This is the cache-stampede defence — when a hot key expires, only one request per instance goes to
/// the database instead of thousands.
/// </summary>
public sealed class SingleFlight
{
    private readonly ConcurrentDictionary<string, Lazy<Task<object?>>> _inflight = new();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> factory, Action? onCoalesced = null)
    {
        var created = false;
        var lazy = _inflight.GetOrAdd(key, _ =>
        {
            created = true;
            return new Lazy<Task<object?>>(async () => await factory(), LazyThreadSafetyMode.ExecutionAndPublication);
        });
        if (!created) onCoalesced?.Invoke();
        try { return (T)(await lazy.Value)!; }
        finally
        {
            if (created) _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<object?>>>(key, lazy));
        }
    }

    public int InFlight => _inflight.Count;
}
