using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Instagram.Maintenance.Worker;

public sealed class OpsOptions
{
    public string RabbitManagementUrl { get; set; } = "http://localhost:15672";
    public string? PrometheusUrl { get; set; }
}

/// <summary>Data for the engineering dashboard: queue depths, cache stats, live metrics, feed config, analytics.</summary>
public sealed class OpsService(IHttpClientFactory http, IOptions<OpsOptions> ops, IOptions<RabbitMqOptions> rabbit, RedisCircuit redis, FeedRuntimeConfig feedConfig, UserRepository users)
{
    public async Task<IReadOnlyList<object>> QueuesAsync(CancellationToken ct)
    {
        var client = http.CreateClient("rabbit-mgmt");
        var r = rabbit.Value;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{r.Username}:{r.Password}")));
        using var resp = await client.GetAsync($"{ops.Value.RabbitManagementUrl.TrimEnd('/')}/api/queues?columns=name,messages,messages_ready,messages_unacknowledged,consumers,message_stats", ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.EnumerateArray().Select(q => (object)new
        {
            name = q.GetProperty("name").GetString(),
            messages = q.TryGetProperty("messages", out var m) ? m.GetInt64() : 0,
            ready = q.TryGetProperty("messages_ready", out var rd) ? rd.GetInt64() : 0,
            unacked = q.TryGetProperty("messages_unacknowledged", out var u) ? u.GetInt64() : 0,
            consumers = q.TryGetProperty("consumers", out var c) ? c.GetInt32() : 0,
            publishRate = Rate(q, "publish_details"),
            deliverRate = Rate(q, "deliver_get_details"),
            ackRate = Rate(q, "ack_details")
        }).ToList();

        static double Rate(JsonElement q, string name) =>
            q.TryGetProperty("message_stats", out var s) && s.TryGetProperty(name, out var d) && d.TryGetProperty("rate", out var rate) ? Math.Round(rate.GetDouble(), 1) : 0;
    }

    public async Task<object> SummaryAsync(CancellationToken ct)
    {
        var queuesTask = Safe(() => QueuesAsync(ct));
        var (strategy, visibility, ranking) = await feedConfig.GetAsync();
        var redisInfo = await RedisStatsAsync();
        var celebs = await Safe(() => users.GetCelebritiesAsync());
        var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        var likes = await redis.TryAsync(db => db.StringGetAsync(Enumerable.Range(0, 10).Select(i => (StackExchange.Redis.RedisKey)$"analytics:likes:{minute - i}").ToArray()));
        var trending = await redis.TryAsync(db => db.SortedSetRangeByRankWithScoresAsync("analytics:trending", 0, 9, StackExchange.Redis.Order.Descending));
        return new
        {
            at = DateTimeOffset.UtcNow,
            feed = new { strategy = strategy.ToString(), visibility = visibility.ToString(), rankingEnabled = ranking },
            redis = redisInfo,
            celebrities = celebs?.Select(c => new { c.UserId, state = c.State.ToString(), c.Since }),
            queues = await queuesTask,
            likesPerMinute = likes?.Select(v => v.HasValue ? (long)v : 0).ToArray(),
            trending = trending?.Select(t => new { postId = t.Element.ToString(), likes = t.Score }),
            metrics = await PromAsync(ct)
        };
    }

    private async Task<object> RedisStatsAsync()
    {
        if (!redis.IsAvailable) return new { available = false, circuit = redis.State };
        try
        {
            var server = redis.Multiplexer.GetServers().First();
            var info = (await server.InfoAsync("stats")).SelectMany(g => g).ToDictionary(kv => kv.Key, kv => kv.Value);
            var mem = (await server.InfoAsync("memory")).SelectMany(g => g).ToDictionary(kv => kv.Key, kv => kv.Value);
            long hits = long.Parse(info.GetValueOrDefault("keyspace_hits", "0")), misses = long.Parse(info.GetValueOrDefault("keyspace_misses", "0"));
            return new { available = true, circuit = redis.State, hits, misses, hitRatio = hits + misses == 0 ? 0 : Math.Round((double)hits / (hits + misses), 4),
                usedMemory = mem.GetValueOrDefault("used_memory_human"), keys = await server.DatabaseSizeAsync() };
        }
        catch (Exception ex) { return new { available = false, error = ex.Message }; }
    }

    /// <summary>Live percentiles straight from Prometheus (when configured).</summary>
    private async Task<Dictionary<string, double?>?> PromAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ops.Value.PrometheusUrl)) return null;
        var queries = new Dictionary<string, string>
        {
            ["feedP50Ms"] = "histogram_quantile(0.50, sum(rate(ig_feed_latency_ms_milliseconds_bucket[5m])) by (le))",
            ["feedP95Ms"] = "histogram_quantile(0.95, sum(rate(ig_feed_latency_ms_milliseconds_bucket[5m])) by (le))",
            ["feedP99Ms"] = "histogram_quantile(0.99, sum(rate(ig_feed_latency_ms_milliseconds_bucket[5m])) by (le))",
            ["celebrityMergeP95Ms"] = "histogram_quantile(0.95, sum(rate(ig_feed_celebrity_merge_ms_milliseconds_bucket[5m])) by (le))",
            ["fanoutCompletionP95Ms"] = "histogram_quantile(0.95, sum(rate(ig_fanout_completion_ms_milliseconds_bucket[15m])) by (le))",
            ["cacheHitRatio"] = "sum(rate(ig_cache_hits_total[5m])) / (sum(rate(ig_cache_hits_total[5m])) + sum(rate(ig_cache_misses_total[5m])))",
            ["rankingFallbackPerSec"] = "sum(rate(ig_feed_ranking_fallback_total[5m]))",
            ["feedRps"] = "sum(rate(ig_feed_latency_ms_milliseconds_count[1m]))",
            ["uploadChunksPerSec"] = "sum(rate(ig_upload_chunks_confirmed_total[1m]))",
            ["mediaProcessingP95Ms"] = "histogram_quantile(0.95, sum(rate(ig_media_processing_ms_milliseconds_bucket[15m])) by (le))",
            ["feedRowsWrittenPerSec"] = "sum(rate(ig_fanout_feed_rows_total[1m]))"
        };
        var client = http.CreateClient("prometheus");
        var results = new Dictionary<string, double?>();
        foreach (var (name, q) in queries)
        {
            try
            {
                var json = await client.GetStringAsync($"{ops.Value.PrometheusUrl!.TrimEnd('/')}/api/v1/query?query={Uri.EscapeDataString(q)}", ct);
                using var doc = JsonDocument.Parse(json);
                var arr = doc.RootElement.GetProperty("data").GetProperty("result");
                results[name] = arr.GetArrayLength() > 0 && double.TryParse(arr[0].GetProperty("value")[1].GetString(), System.Globalization.CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? Math.Round(v, 3) : null;
            }
            catch { results[name] = null; }
        }
        return results;
    }

    private static async Task<T?> Safe<T>(Func<Task<T>> f) where T : class { try { return await f(); } catch { return null; } }
}

/// <summary>Moves messages from a queue's DLQ back to the queue (after the cause was fixed). Message replay.</summary>
public sealed class DlqReplayer(RabbitMqConnection connection, ILogger<DlqReplayer> logger)
{
    public async Task<int> ReplayAsync(string queue, int max, CancellationToken ct)
    {
        if (!queue.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_')) throw new ArgumentException("invalid queue name");
        var conn = await connection.GetAsync(ct);
        await using var ch = await conn.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        var moved = 0;
        while (moved < max)
        {
            var msg = await ch.BasicGetAsync(TopologyDeclarer.DeadLetterQueue(queue), autoAck: false, ct);
            if (msg is null) break;
            var headers = msg.BasicProperties.Headers is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(msg.BasicProperties.Headers);
            headers["x-attempt"] = 1;
            headers["x-replayed-at"] = DateTimeOffset.UtcNow.ToString("O");
            var props = new BasicProperties { Persistent = true, MessageId = msg.BasicProperties.MessageId, CorrelationId = msg.BasicProperties.CorrelationId, Type = msg.BasicProperties.Type, ContentType = msg.BasicProperties.ContentType, Headers = headers };
            await ch.BasicPublishAsync("", queue, mandatory: true, basicProperties: props, body: msg.Body, cancellationToken: ct);
            await ch.BasicAckAsync(msg.DeliveryTag, false, ct);
            moved++;
        }
        logger.LogInformation("audit: replayed {Count} messages from {Queue}.dlq", moved, queue);
        return moved;
    }
}
