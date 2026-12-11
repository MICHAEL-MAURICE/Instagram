using Instagram.BuildingBlocks.Caching;
using StackExchange.Redis;

namespace Instagram.FanOut.Worker;

/// <summary>
/// Tracks per-post fan-out completion in Redis (expected vs completed batches) to measure
/// end-to-end fan-out latency. Observability only: correctness never depends on it.
/// </summary>
public sealed class FanOutTracker(RedisCircuit redis)
{
    private static RedisKey Key(Guid postId) => $"fanout:{postId:N}";

    // completed batches and total; whoever observes completed == total (after coordinator finished) reports once.
    private static readonly LuaScript Done = LuaScript.Prepare("""
        local c = redis.call('HINCRBY', @key, 'completed', tonumber(@inc))
        local t = redis.call('HGET', @key, 'total')
        redis.call('EXPIRE', @key, 86400)
        if t and tonumber(t) <= c and redis.call('HSETNX', @key, 'reported', '1') == 1 then return 1 end
        return 0
        """);

    public Task<bool> BatchCompletedAsync(Guid postId) => Check(postId, 1);
    public async Task<bool> CoordinatorFinishedAsync(Guid postId, int totalBatches)
    {
        await redis.TryAsync(db => db.HashSetAsync(Key(postId), "total", totalBatches));
        return await Check(postId, 0);
    }

    private async Task<bool> Check(Guid postId, int inc) =>
        await redis.TryAsync(async db => (int)await Done.EvaluateAsync(db, new { key = Key(postId), inc }) == 1);
}
