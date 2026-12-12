using System.Text;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Resilience;
using Instagram.BuildingBlocks.Storage;
using Instagram.Contracts;
using Instagram.Maintenance.Worker;

namespace Instagram.UnitTests;

public class BucketTests
{
    [Fact]
    public void TimeUuidsSortByTimeAndRoundTripTimestamp()
    {
        var t = new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
        var a = Buckets.NewTimeUuid(t);
        var b = Buckets.NewTimeUuid(t.AddMilliseconds(5));
        Assert.True(Buckets.CompareTimeUuid(a, b) < 0);
        Assert.Equal(t, Buckets.TimeOf(a));
        Assert.True(Buckets.CompareTimeUuid(Buckets.MinTimeUuid(t), a) <= 0);
        Assert.True(Buckets.CompareTimeUuid(Buckets.MaxTimeUuid(t), a) >= 0);
    }

    [Fact]
    public void HashBucketsAreStableAndRoughlyUniform()
    {
        var ids = Enumerable.Range(0, 64_000).Select(_ => Guid.NewGuid()).ToList();
        var counts = new int[64];
        foreach (var id in ids) counts[Buckets.Hash(id, 64)]++;
        Assert.All(counts, c => Assert.InRange(c, 800, 1200));
        Assert.Equal(Buckets.Hash(ids[0], 64), Buckets.Hash(ids[0], 64));
    }

    [Fact]
    public void DoublingBucketsOnlySplitsExistingBuckets()
    {
        // Follower buckets only ever double: an id in bucket b of N lands in b or b+N of 2N,
        // which is what lets a re-bucketing migration move rows in place.
        foreach (var id in Enumerable.Range(0, 5_000).Select(_ => Guid.NewGuid()))
        {
            var b = Buckets.Hash(id, 8);
            Assert.Contains(Buckets.Hash(id, 16), new[] { b, b + 8 });
        }
    }

    [Fact]
    public void TimeBucketsGroupDays() =>
        Assert.Equal(Buckets.Time(new DateTimeOffset(2026, 1, 1, 0, 0, 1, TimeSpan.Zero), 7), Buckets.Time(new DateTimeOffset(2026, 1, 1, 23, 0, 0, TimeSpan.Zero), 7));
}

public class MediaUrlTests
{
    [Fact]
    public void KeysAreDeterministicAndShardedByIdSuffix()
    {
        var id = Guid.Parse("0123456789abcdef0123456789abcdef");
        Assert.Equal("m/ef/0123456789abcdef0123456789abcdef/w1080.webp", MediaUrls.VariantKey(id, "w1080", "webp"));
        Assert.Equal(MediaUrls.VariantKey(id, "w1080", "webp"), MediaUrls.VariantKey(id, "w1080", "webp"));
        Assert.StartsWith(MediaUrls.MediaPrefix(id), MediaUrls.VariantKey(id, "thumb", "webp"));
    }

    [Fact]
    public void SignedUrlMatchesNginxSecureLinkAlgorithm()
    {
        // nginx: secure_link_md5 "$secure_link_expires$uri $secret" -> base64url(md5) without padding.
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var url = MediaUrls.SignedUrl("https://cdn.example", "m/ab/x/w1080.webp", "s3cr3t", TimeSpan.FromMinutes(10), now);
        var expires = 1_800_000_600L;
        var expected = Convert.ToBase64String(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes($"{expires}/p/m/ab/x/w1080.webp s3cr3t")))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        Assert.Equal($"https://cdn.example/p/m/ab/x/w1080.webp?md5={expected}&expires={expires}", url);
    }

    [Fact]
    public void SignatureChangesWithSecretPathAndExpiry()
    {
        var a = MediaUrls.Sign(100, "/p/a", "k1");
        Assert.NotEqual(a, MediaUrls.Sign(100, "/p/a", "k2"));
        Assert.NotEqual(a, MediaUrls.Sign(100, "/p/b", "k1"));
        Assert.NotEqual(a, MediaUrls.Sign(101, "/p/a", "k1"));
    }

    [Fact]
    public void NginxCachePathFollowsLevels12Layout()
    {
        // md5("/m/x") = known value; layout levels=1:2 -> last char / two chars before / md5
        var md5 = Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes("/m/x")));
        Assert.Equal(Path.Combine("/c", md5[^1..], md5[^3..^1], md5), NginxCacheInvalidator.CacheFilePath("/c", "/m/x"));
    }
}

public class ContentSnifferTests
{
    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0 }, "image/jpeg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 }, "image/png")]
    public void DetectsByMagicBytes(byte[] header, string expected) => Assert.Equal(expected, ContentSniffer.Detect(header)?.ContentType);

    [Fact]
    public void DetectsMp4ByFtypBox()
    {
        var h = new byte[16];
        "ftypisom"u8.CopyTo(h.AsSpan(4));
        Assert.Equal(MediaKind.Video, ContentSniffer.Detect(h)?.Kind);
    }

    [Fact]
    public void RejectsUnknownAndScriptContent()
    {
        Assert.Null(ContentSniffer.Detect("<svg onload=alert(1)>"u8.ToArray()));
        Assert.Null(ContentSniffer.Detect("MZ\x90\0\x03\0\0\0\x04\0\0\0"u8.ToArray()));
        Assert.Null(ContentSniffer.Detect([]));
    }

    [Fact]
    public void DeclaredTypeMustMatchDetectedKind()
    {
        var jpeg = ContentSniffer.Detect([0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0])!;
        Assert.True(ContentSniffer.IsConsistent("image/jpeg", jpeg));
        Assert.False(ContentSniffer.IsConsistent("video/mp4", jpeg));
    }
}

public class EventSerializerTests
{
    [Fact]
    public void EnvelopeRoundTripsWithTypeVersionAndCorrelation()
    {
        var evt = new PostLiked(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var env = EventSerializer.Wrap(evt, "test", correlationId: "corr-1");
        Assert.Equal("corr-1", env.CorrelationId);
        Assert.Equal(EventTypes.Of<PostLiked>().Name, env.Type);
        var back = EventSerializer.DeserializeEnvelope(EventSerializer.SerializeEnvelope(env));
        Assert.Equal(evt, EventSerializer.DeserializePayload(back));
        Assert.Equal(env.MessageId, back.MessageId);
    }

    [Fact]
    public void UnknownTypeOrVersionIsRejectedNotSilentlyDropped()
    {
        var env = EventSerializer.Wrap(new PostLiked(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow), "test") with { Version = 99 };
        Assert.Throws<UnknownEventTypeException>(() => EventSerializer.DeserializePayload(env));
    }

    [Fact]
    public void ToleratesAdditiveFieldsFromNewerProducers()
    {
        var env = EventSerializer.Wrap(new UserFollowed(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow), "test");
        var json = System.Text.Json.JsonSerializer.Serialize(env, EventSerializer.Options).Replace("\"followerId\"", "\"someNewField\":42,\"followerId\"");
        var parsed = EventSerializer.DeserializeEnvelope(Encoding.UTF8.GetBytes(json));
        Assert.IsType<UserFollowed>(EventSerializer.DeserializePayload(parsed));
    }

    [Fact]
    public void EveryEventTypeHasUniqueNameAndVersion()
    {
        var types = typeof(IIntegrationEvent).Assembly.GetTypes().Where(t => typeof(IIntegrationEvent).IsAssignableFrom(t) && !t.IsInterface).ToList();
        Assert.True(types.Count >= 20);
        var names = types.Select(t => EventTypes.Of(t)).Select(a => $"{a.Name}.v{a.Version}").ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
    }
}

public class CachingPrimitiveTests
{
    [Fact]
    public async Task SingleFlightCoalescesConcurrentMisses()
    {
        var sf = new SingleFlight();
        var calls = 0; var coalesced = 0;
        var gate = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 100).Select(_ => sf.RunAsync("k", async () => { Interlocked.Increment(ref calls); await gate.Task; return 42; }, () => Interlocked.Increment(ref coalesced))).ToList();
        await Task.Delay(50);
        gate.SetResult();
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal(42, r));
        Assert.Equal(1, calls);
        Assert.Equal(99, coalesced);
    }

    [Fact]
    public async Task SingleFlightDoesNotCacheFailures()
    {
        var sf = new SingleFlight();
        await Assert.ThrowsAsync<InvalidOperationException>(() => sf.RunAsync<int>("k", () => throw new InvalidOperationException()));
        Assert.Equal(7, await sf.RunAsync("k", () => Task.FromResult(7)));
    }

    [Fact]
    public void TtlJitterStaysWithinBoundsAndVaries()
    {
        var ttl = TimeSpan.FromSeconds(100);
        var values = Enumerable.Range(0, 1000).Select(_ => Ttl.WithJitter(ttl, 0.1)).ToList();
        Assert.All(values, v => Assert.InRange(v.TotalSeconds, 90, 110));
        Assert.True(values.Distinct().Count() > 100);
    }

    [Fact]
    public void BackoffGrowsAndIsCapped()
    {
        var d1 = Backoff.Exponential(1, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
        var d10 = Backoff.Exponential(10, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
        Assert.True(d1 <= TimeSpan.FromMilliseconds(250));
        Assert.True(d10 <= TimeSpan.FromSeconds(5));
    }
}

public class UploadProtocolTests
{
    [Fact]
    public void MissingRangesAreCompactAndInclusive()
    {
        var r = Instagram.Upload.Api.UploadService.MissingRanges(new HashSet<int> { 0, 1, 4, 5, 9 }, 12);
        Assert.Equal([[2, 3], [6, 8], [10, 11]], r.Select(x => x.ToArray()).ToArray());
    }

    [Fact]
    public void NoMissingRangesWhenComplete() =>
        Assert.Empty(Instagram.Upload.Api.UploadService.MissingRanges(Enumerable.Range(0, 100).ToHashSet(), 100));

    [Fact]
    public void EverythingMissingIsOneRange() =>
        Assert.Equal([0, 99], Instagram.Upload.Api.UploadService.MissingRanges(new HashSet<int>(), 100).Single());
}

public class RedisCircuitTests
{
    /// <summary>Minimal IConnectionMultiplexer stand-in: connected, every other member unused by these tests.</summary>
    public class FakeMultiplexer : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args) => m?.Name switch
        {
            "get_IsConnected" => true,
            "GetDatabase" => null,
            _ => throw new NotSupportedException(m?.Name),
        };
    }

    private static RedisCircuit NewCircuit() => new(
        System.Reflection.DispatchProxy.Create<StackExchange.Redis.IConnectionMultiplexer, FakeMultiplexer>(),
        Microsoft.Extensions.Options.Options.Create(new RedisOptions { FailureThreshold = 3, OpenSeconds = 5 }),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<RedisCircuit>.Instance);

    public static TheoryData<Exception> ConnectionTeardownExceptions() => new()
    {
        new TaskCanceledException(),                                                          // queued commands cancelled
        new InvalidOperationException("Reading is not allowed after reader was completed."),  // pipe reader completed
        new TimeoutException(),
    };

    [Theory]
    [MemberData(nameof(ConnectionTeardownExceptions))]
    public async Task ConnectionTeardownExceptionsFallBackInsteadOfFailingTheRequest(Exception thrown)
    {
        var circuit = NewCircuit();
        var r = await circuit.TryAsync<string>(_ => Task.FromException<string>(thrown), "fallback");
        Assert.Equal("fallback", r);
    }

    [Fact]
    public async Task ThreeFailuresOpenTheCircuitAndCallsAreSkipped()
    {
        var circuit = NewCircuit();
        for (var i = 0; i < 3; i++)
            await circuit.TryAsync<int>(_ => Task.FromException<int>(new TimeoutException()), -1);
        Assert.Equal("open", circuit.State);
        var called = false;
        var r = await circuit.TryAsync(_ => { called = true; return Task.FromResult(1); }, -1);
        Assert.False(called);
        Assert.Equal(-1, r);
    }
}
