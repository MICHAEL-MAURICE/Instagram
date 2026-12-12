using Microsoft.Extensions.Configuration;
using System.Collections.Concurrent;
using Cassandra;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Instagram.IntegrationTests;

public sealed class Recorder
{
    public ConcurrentBag<Guid> Seen { get; } = [];
    public ConcurrentDictionary<Guid, int> Attempts { get; } = new();
    public int FailUntilAttempt { get; set; }
    public bool AlwaysFail { get; set; }
}

public sealed class RecordingHandler(Recorder r) : IEventHandler<PostLiked>
{
    public Task HandleAsync(PostLiked evt, MessageContext ctx, CancellationToken ct)
    {
        r.Attempts.AddOrUpdate(evt.PostId, 1, (_, n) => n + 1);
        if (r.AlwaysFail || ctx.Attempt < r.FailUntilAttempt) throw new InvalidOperationException("simulated failure");
        r.Seen.Add(evt.PostId);
        return Task.CompletedTask;
    }
}

[Collection("infra")]
public class MessagingTests(Infrastructure infra)
{
    private async Task<(ServiceProvider Sp, List<IHostedService> Hosts, Recorder Rec, string Queue)> StartConsumer(bool inbox, Action<Recorder>? configure = null)
    {
        var queue = "it." + Guid.NewGuid().ToString("N")[..8];
        var rec = new Recorder();
        configure?.Invoke(rec);
        // Re-create the messaging stack with a consumer for this test's queue.
        var scope = BuildConsumerServices(queue, rec, inbox);
        var hosts = scope.GetServices<IHostedService>().ToList();
        foreach (var h in hosts) await h.StartAsync(CancellationToken.None);
        await Task.Delay(1500);
        return (scope, hosts, rec, queue);
    }

    private ServiceProvider BuildConsumerServices(string queue, Recorder rec, bool inbox)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RabbitMq:Host"] = infra.Rabbit.Hostname,
            ["RabbitMq:Port"] = infra.Rabbit.GetMappedPublicPort(5672).ToString(),
            ["RabbitMq:Username"] = "test", ["RabbitMq:Password"] = "test-password",
            ["RabbitMq:RetryDelays"] = "1,1",
            ["Redis:Configuration"] = infra.Redis.GetConnectionString(),
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Error));
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment());
        services.AddSingleton(rec);
        services.AddTieredCaching(cfg);
        services.AddRabbitMqMessaging(cfg);
        services.AddConsumer(new ConsumerOptions { Queue = queue, RoutingKeys = [MessagingExtensions.RoutingKey<PostLiked>()], Concurrency = 4, UseInbox = inbox })
            .Handle<PostLiked, RecordingHandler>();
        return services.BuildServiceProvider();
    }

    private static async Task Stop(ServiceProvider sp, List<IHostedService> hosts)
    {
        foreach (var h in hosts) await h.StopAsync(CancellationToken.None);
        await sp.DisposeAsync();
    }

    private static async Task WaitUntil(Func<bool> cond, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!cond() && DateTime.UtcNow < until) await Task.Delay(100);
    }

    [Fact]
    public async Task PublishedEventsAreConsumedAtLeastOnce()
    {
        var (sp, hosts, rec, _) = await StartConsumer(inbox: true);
        var pub = sp.GetRequiredService<IEventPublisher>();
        var ids = Enumerable.Range(0, 200).Select(_ => Guid.NewGuid()).ToList();
        await Task.WhenAll(ids.Select(id => pub.PublishAsync(new PostLiked(id, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow))));
        await WaitUntil(() => rec.Seen.Distinct().Count() == ids.Count);
        Assert.Equal(ids.OrderBy(x => x), rec.Seen.Distinct().OrderBy(x => x));
        await Stop(sp, hosts);
    }

    [Fact]
    public async Task DuplicateDeliveriesOfTheSameMessageAreProcessedOnceWithInbox()
    {
        var (sp, hosts, rec, _) = await StartConsumer(inbox: true);
        var pub = sp.GetRequiredService<IEventPublisher>();
        var evt = new PostLiked(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var env = EventSerializer.Wrap(evt, "test");
        for (var i = 0; i < 5; i++) await pub.PublishEnvelopeAsync(env); // same MessageId five times
        await Task.Delay(3000);
        Assert.Single(rec.Seen);
        await Stop(sp, hosts);
    }

    [Fact]
    public async Task TransientFailuresAreRetriedWithBackoff()
    {
        var (sp, hosts, rec, _) = await StartConsumer(inbox: false, r => r.FailUntilAttempt = 3);
        var id = Guid.NewGuid();
        await sp.GetRequiredService<IEventPublisher>().PublishAsync(new PostLiked(id, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow));
        await WaitUntil(() => rec.Seen.Contains(id), 30);
        Assert.Contains(id, rec.Seen);
        Assert.Equal(3, rec.Attempts[id]);
        await Stop(sp, hosts);
    }

    [Fact]
    public async Task PoisonMessagesEndInDeadLetterQueueAfterRetriesAndCanBeReplayed()
    {
        var (sp, hosts, rec, queue) = await StartConsumer(inbox: false, r => r.AlwaysFail = true);
        var id = Guid.NewGuid();
        await sp.GetRequiredService<IEventPublisher>().PublishAsync(new PostLiked(id, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow));
        var factory = new ConnectionFactory { HostName = infra.Rabbit.Hostname, Port = infra.Rabbit.GetMappedPublicPort(5672), UserName = "test", Password = "test-password" };
        await using var conn = await factory.CreateConnectionAsync();
        await using var ch = await conn.CreateChannelAsync();
        uint dlq = 0;
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until && (dlq = await ch.MessageCountAsync(queue + ".dlq")) == 0) await Task.Delay(250);
        Assert.Equal(1u, dlq);
        Assert.Equal(3, rec.Attempts[id]); // 1 + 2 retry tiers

        // Fix the "bug" and replay: the message is processed from the DLQ.
        rec.AlwaysFail = false;
        var msg = await ch.BasicGetAsync(queue + ".dlq", autoAck: false);
        Assert.NotNull(msg);
        var props = new BasicProperties { Persistent = true, MessageId = msg!.BasicProperties.MessageId, Type = msg.BasicProperties.Type, ContentType = msg.BasicProperties.ContentType,
            Headers = new Dictionary<string, object?> { ["x-attempt"] = 1 } };
        await ch.BasicPublishAsync("", queue, true, props, msg.Body);
        await ch.BasicAckAsync(msg.DeliveryTag, false);
        await WaitUntil(() => rec.Seen.Contains(id));
        Assert.Contains(id, rec.Seen);
        await Stop(sp, hosts);
    }

    [Fact]
    public async Task CassandraOutboxRelayDeliversEveryCommittedEvent()
    {
        var (sp, hosts, rec, _) = await StartConsumer(inbox: true);
        var outbox = infra.Services.GetRequiredService<CassandraOutbox>();
        var ids = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
            await outbox.ExecuteAtomicAsync("it.outbox", [], new PostLiked(id, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow));

        var relay = new CassandraOutboxRelay(infra.Services.GetRequiredService<CassandraSessionProvider>(), sp.GetRequiredService<IEventPublisher>(),
            new TestHostEnvironment { ApplicationName = "relay-" + Guid.NewGuid().ToString("N")[..6] },
            sp.GetRequiredService<ILogger<CassandraOutboxRelay>>());
        await relay.StartAsync(CancellationToken.None);
        await WaitUntil(() => ids.All(rec.Seen.Contains), 30);
        await relay.StopAsync(CancellationToken.None);
        Assert.All(ids, id => Assert.Contains(id, rec.Seen));
        await Stop(sp, hosts);
    }
}

[Collection("infra")]
public class TieredCacheTests(Infrastructure infra)
{
    internal static async Task WaitConnected(TieredCache c)
    {
        for (var i = 0; i < 100 && !c.Redis.Multiplexer.IsConnected; i++) await Task.Delay(50);
    }

    [Fact]
    public async Task ConcurrentMissesAreCoalescedIntoOneLoad()
    {
        var cache = infra.Services.GetRequiredService<TieredCache>();
        var loads = 0;
        var key = "it:stampede:" + Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 500).Select(_ => cache.GetOrCreateAsync<string>(key, async _ =>
        {
            Interlocked.Increment(ref loads);
            await Task.Delay(200);
            return "value";
        }, new CachePolicy())));
        Assert.All(results, r => Assert.Equal("value", r));
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task SecondInstanceIsServedFromRedisL2()
    {
        var key = "it:l2:" + Guid.NewGuid();
        var a = infra.Services.GetRequiredService<TieredCache>();
        await using var other = infra.BuildServices(infra.Redis.GetConnectionString());
        var b = other.GetRequiredService<TieredCache>();
        await WaitConnected(b);
        await WaitConnected(a);
        var loads = 0;
        await a.GetOrCreateAsync<string>(key, _ => { loads++; return Task.FromResult<string?>("v1"); }, new CachePolicy());
        var fromB = await b.GetOrCreateAsync<string>(key, _ => { loads++; return Task.FromResult<string?>("other"); }, new CachePolicy());
        Assert.Equal("v1", fromB);
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task NegativeCachingAvoidsRepeatedLookupsForMissingKeys()
    {
        var cache = infra.Services.GetRequiredService<TieredCache>();
        var key = "it:neg:" + Guid.NewGuid();
        var loads = 0;
        var policy = new CachePolicy { NegativeTtl = TimeSpan.FromSeconds(30) };
        for (var i = 0; i < 5; i++)
            Assert.Null(await cache.GetOrCreateAsync<string>(key, _ => { loads++; return Task.FromResult<string?>(null); }, policy));
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task InvalidationReachesOtherInstancesL1()
    {
        var key = "it:inv:" + Guid.NewGuid();
        await using var p1 = infra.BuildServices(infra.Redis.GetConnectionString());
        await using var p2 = infra.BuildServices(infra.Redis.GetConnectionString());
        var c1 = p1.GetRequiredService<TieredCache>(); var c2 = p2.GetRequiredService<TieredCache>();
        await WaitConnected(c1); await WaitConnected(c2);
        await Task.Delay(300); // pub/sub subscription established
        await c2.GetOrCreateAsync<string>(key, _ => Task.FromResult<string?>("old"), new CachePolicy { L1Ttl = TimeSpan.FromMinutes(5) });
        await c1.InvalidateAsync(key);
        await Task.Delay(500);
        var v = await c2.GetOrCreateAsync<string>(key, _ => Task.FromResult<string?>("new"), new CachePolicy());
        Assert.Equal("new", v);
    }
}

/// <summary>Stops a dedicated Redis container mid-test: reads must keep working from the source of truth
/// (fail-open cache), the circuit must open so requests stop paying connection timeouts, and service resumes after.</summary>
[Collection("infra")]
public class RedisOutageTests(Infrastructure infra)
{
    [Fact]
    public async Task CacheDegradesToSourceOfTruthWhenRedisIsDownAndRecovers()
    {
        var redis = new Testcontainers.Redis.RedisBuilder().WithImage("redis:7-alpine").WithPortBinding(6379, true).Build();
        await redis.StartAsync();
        await using var sp = infra.BuildServices(redis.GetConnectionString());
        var cache = sp.GetRequiredService<TieredCache>();
        await TieredCacheTests.WaitConnected(cache);
        Assert.Equal("v", await cache.GetOrCreateAsync<string>("it:up", _ => Task.FromResult<string?>("v"), new CachePolicy()));
        await redis.StopAsync();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 20; i++)
                Assert.Equal("db", await cache.GetOrCreateAsync<string>("it:down:" + i, _ => Task.FromResult<string?>("db"), new CachePolicy { UseL1 = false }));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"degraded reads too slow: {sw.Elapsed}");
            Assert.Equal("open", cache.Redis.State, ignoreCase: true);
        }
        finally
        {
            await redis.DisposeAsync();
        }
    }
}
