using System.Collections.Frozen;
using Instagram.BuildingBlocks.Caching;
using Instagram.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Instagram.Social.Data;

/// <summary>
/// In-memory map of accounts served by pull (Promoting / Celebrity / Demoting). Celebrities are a
/// tiny fraction of accounts, so every feed instance can hold the full set; it is refreshed from
/// Cassandra periodically and immediately on a Redis "celebrity:changed" notification. The
/// two-phase transition states make the refresh lag safe.
/// </summary>
public sealed class CelebrityDirectory(UserRepository users, RedisCircuit redis, ILogger<CelebrityDirectory> logger) : BackgroundService
{
    public const string ChangedChannel = "celebrity:changed";
    private volatile FrozenDictionary<Guid, CelebrityState> _states = FrozenDictionary<Guid, CelebrityState>.Empty;
    private readonly SemaphoreSlim _refreshSignal = new(0);
    public DateTimeOffset LastRefresh { get; private set; }
    public int Count => _states.Count;

    public CelebrityState StateOf(Guid userId) => _states.TryGetValue(userId, out var s) ? s : CelebrityState.Regular;
    public bool IsPulled(Guid userId) => StateOf(userId).IsPulled();
    public IReadOnlyDictionary<Guid, CelebrityState> Snapshot => _states;

    public async Task RefreshAsync()
    {
        var list = await users.GetCelebritiesAsync();
        _states = list.ToFrozenDictionary(x => x.UserId, x => x.State);
        LastRefresh = DateTimeOffset.UtcNow;
    }

    public static Task NotifyChangedAsync(RedisCircuit redis, Guid userId) =>
        redis.TryAsync(async db => await redis.Multiplexer.GetSubscriber().PublishAsync(RedisChannel.Literal(ChangedChannel), userId.ToString()));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { redis.Multiplexer.GetSubscriber().Subscribe(RedisChannel.Literal(ChangedChannel), (_, _) => _refreshSignal.Release()); }
        catch (Exception ex) { logger.LogWarning(ex, "celebrity:changed subscription failed; relying on periodic refresh"); }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RefreshAsync(); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(ex, "Celebrity directory refresh failed; keeping previous snapshot"); }
            try { await _refreshSignal.WaitAsync(TimeSpan.FromSeconds(10), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
