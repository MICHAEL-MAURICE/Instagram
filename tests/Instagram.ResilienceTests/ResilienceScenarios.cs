using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Instagram.EndToEndTests;
using Instagram.LoadGenerator;

namespace Instagram.ResilienceTests;

/// <summary>
/// Failure-injection scenarios against the live compose stack. Every test restores the component it broke
/// in a finally block. They must not run concurrently with each other or with benchmarks.
/// </summary>
[Collection("stack")]
public sealed class ResilienceScenarios(Stack stack)
{
    private SeedManifest? Manifest()
    {
        var p = Path.Combine(stack.Repo, "benchmarks", "Results", "seed-manifest.json");
        return File.Exists(p) ? SeedManifest.Load(p) : null;
    }

    private async Task<RunResult?> LoadAsync(double rate, int seconds, string label, string scenario = "feed")
    {
        var m = Manifest();
        if (m is null) return null;
        var ctx = new LoadContext { Http = stack.Http, Minter = stack.Minter, Users = m.Users, SampleEvery = 5 };
        IScenario sc = scenario == "mixed" ? new MixedScenario(ctx) : new FeedScenario(ctx);
        if (scenario == "mixed") await new OpenModelRunner(new FeedScenario(ctx)).RunAsync([new Phase(50, TimeSpan.FromSeconds(2))], "prime", default);
        var r = await new OpenModelRunner(sc).RunAsync([new Phase(rate, TimeSpan.FromSeconds(seconds), label)], label, default);
        r.Extra["feedDiagnostics"] = ctx.Diagnostics.Snapshot();
        return r;
    }

    private static object Summ(RunResult? r) => r is null ? "no seed manifest: load phase skipped" : new
    {
        r.TargetRps, r.OkRps, r.ErrorRate, p50 = r.Latency.P50, p95 = r.Latency.P95, p99 = r.Latency.P99, r.StatusCodes, diag = r.Extra.GetValueOrDefault("feedDiagnostics")
    };

    // ------------------------------------------------------------------ S05

    [SkippableFact(DisplayName = "S05 upload-api restarted mid-upload: confirmed progress survives, upload completes")]
    public Task UploadServiceRestart() => Scenario.RunAsync(stack, "S05", "Restart the upload service during an active upload", async s =>
    {
        var user = await stack.UserAsync("restartee");
        var file = stack.SampleImage().Concat(System.Security.Cryptography.RandomNumberGenerator.GetBytes(30 * 1024 * 1024)).ToArray();
        // JPEG header + padding: a valid JPEG prefix; trailing bytes after EOI are ignored by decoders.
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file));
        var (_, session) = await user.Api.InitiateAsync("restart.jpg", "image/jpeg", file.Length, sha);
        var n = session!.TotalChunks;
        var confirmedBeforeRestart = 0;
        var retriesDuringOutage = 0;
        Task? restart = null;
        var restartWatch = new Stopwatch();
        for (var i = 0; i < n; i++)
        {
            if (i == n / 3)
            {
                confirmedBeforeRestart = (await user.Api.UploadStatusAsync(session.SessionId))!["receivedChunks"]!.GetValue<int>();
                restartWatch.Start();
                restart = Stack.Docker("restart instagram-upload-api-1");
            }
            var slice = file.AsMemory(i * session.ChunkSize, Math.Min(session.ChunkSize, file.Length - i * session.ChunkSize));
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var r = await user.Api.PutChunkAsync(session.SessionId, i, slice);
                    if (r.IsSuccessStatusCode) break;
                    if ((int)r.StatusCode < 500 && r.StatusCode != HttpStatusCode.TooManyRequests) throw new Exception($"chunk {i}: {(int)r.StatusCode}");
                }
                catch (HttpRequestException) { }
                retriesDuringOutage++;
                if (attempt > 120) throw new TimeoutException("upload-api did not come back");
                await Task.Delay(500);
            }
        }
        await restart!;
        var statusAfter = (await user.Api.UploadStatusAsync(session.SessionId))!;
        Assert.Equal(n, statusAfter["receivedChunks"]!.GetValue<int>());
        using (var c = await ApiClient.RetryAsync(() => user.Api.CompleteAsync(session.SessionId), default)) Assert.Equal(HttpStatusCode.Accepted, c.StatusCode);
        var media = await user.Api.WaitMediaAsync(session.MediaId, TimeSpan.FromMinutes(3));
        s.Measure("totalChunks", n); s.Measure("confirmedBeforeRestart", confirmedBeforeRestart);
        s.Measure("chunkAttemptsRetriedDuringRestart", retriesDuringOutage); s.Measure("mediaStatus", media["status"]!.GetValue<string>());
        s.Note("Upload sessions and chunk records live in PostgreSQL and chunk bytes in object storage, so no state is held in the upload-api process.");
        Assert.Equal("Ready", media["status"]!.GetValue<string>());
    });

    // ------------------------------------------------------------------ S06

    [SkippableFact(DisplayName = "S06 media worker crashes right after the thumbnail step; job is redelivered and resumes from checkpoints")]
    public Task MediaWorkerCrashAfterThumbnail() => Scenario.RunAsync(stack, "S06", "Crash a media worker after generating a thumbnail", async s =>
    {
        var compose = $"compose --project-directory {stack.Repo} -f {stack.Repo}/docker-compose.yml -f {stack.Repo}/docker-compose.chaos.yml";
        try
        {
            await Stack.Docker($"{compose} up -d --no-deps media-worker");
            var env = await Stack.Docker("inspect -f \"{{range .Config.Env}}{{println .}}{{end}}\" instagram-media-worker-1");
            Assert.Contains("Media__CrashAfterStep=thumb", env);
            await Stack.WaitHealthyAsync("instagram-media-worker-1", TimeSpan.FromMinutes(2));
            // A named volume created before the image pre-created the mount point is root-owned: fix it up.
            await Stack.Docker("exec -u root instagram-media-worker-1 chown app:app /var/media-work");
            await Stack.Docker("exec instagram-media-worker-1 rm -f /var/media-work/.crashed-thumb");
            var restartsBefore = int.Parse((await Stack.Docker("inspect -f {{.RestartCount}} instagram-media-worker-1")).Trim());
            var user = await stack.UserAsync("crashee");
            var mediaId = await user.Api.UploadAsync(stack.SampleImage(), "crash.jpg", "image/jpeg");
            var media = await user.Api.WaitMediaAsync(mediaId, TimeSpan.FromMinutes(4));
            var restartsAfter = int.Parse((await Stack.Docker("inspect -f {{.RestartCount}} instagram-media-worker-1")).Trim());
            var logs = await Stack.Docker("logs --since 10m instagram-media-worker-1");
            var skipped = await stack.MetricAsync("media-worker", "ig_media_steps_skipped_total");
            s.Measure("mediaStatus", media["status"]!.GetValue<string>()); s.Measure("attempts", media["attempts"]?.GetValue<int>());
            s.Measure("containerRestarts", restartsAfter - restartsBefore); s.Measure("stepsSkippedAfterRestart", skipped);
            s.Measure("faultInjectionLogged", logs.Contains("FAULT INJECTION")); s.Measure("variants", media["urls"]!.AsObject().Count);
            Assert.True(restartsAfter > restartsBefore, "worker did not crash");
            Assert.Equal("Ready", media["status"]!.GetValue<string>());
            Assert.True(skipped > 0, "the retry should skip checkpointed steps");
        }
        finally
        {
            await Stack.Docker($"compose --project-directory {stack.Repo} -f {stack.Repo}/docker-compose.yml up -d --no-deps media-worker");
            await Stack.WaitHealthyAsync("instagram-media-worker-1", TimeSpan.FromMinutes(2));
        }
    });

    // ------------------------------------------------------------------ S07

    private async Task PublishRawAsync(string routingKey, Guid messageId, object envelope)
    {
        using var h = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:15672/") };
        h.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{stack.Env["RABBITMQ_USER"]}:{stack.Env["RABBITMQ_PASSWORD"]}")));
        var body = new
        {
            properties = new { delivery_mode = 2, content_type = "application/json", message_id = messageId.ToString(), headers = new Dictionary<string, object> { ["x-attempt"] = 1 } },
            routing_key = routingKey, payload = JsonSerializer.Serialize(envelope), payload_encoding = "string"
        };
        using var r = await h.PostAsJsonAsync("api/exchanges/%2F/instagram.events/publish", body);
        var j = JsonNode.Parse(await r.Content.ReadAsStringAsync());
        Assert.True(j?["routed"]?.GetValue<bool>() == true, $"publish not routed: {j}");
    }

    private static object Envelope(Guid messageId, string type, object payload) => new
    {
        messageId, type, version = 1, occurredAt = DateTimeOffset.UtcNow, correlationId = "e2e-duplicate-" + messageId.ToString("N")[..8],
        producer = "e2e-tests", payload = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))
    };

    [SkippableFact(DisplayName = "S07 the same processing event delivered 5x (same and new message ids): no duplicate derivatives, posts or feed rows")]
    public Task DuplicateProcessingEvents() => Scenario.RunAsync(stack, "S07", "Deliver the same processing event multiple times", async s =>
    {
        var author = await stack.UserAsync("dupauthor");
        var follower = await stack.UserAsync("bob");
        await stack.FollowAsync(follower, author);
        var file = stack.SampleImage();
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file));
        var mediaId = await author.Api.UploadAsync(file, "dup.jpg", "image/jpeg");
        var before = await author.Api.WaitMediaAsync(mediaId, TimeSpan.FromMinutes(2));
        var postId = await author.Api.CreatePostAsync([mediaId], "duplicate events");
        await Stack.Eventually(() => stack.FeedContainsAsync(follower, postId), TimeSpan.FromSeconds(60), "post delivered");
        var dupBefore = await stack.MetricAsync("media-worker", "ig_messages_duplicate_total");
        var consumedBefore = await stack.MetricAsync("media-worker", "ig_messages_consumed_total");
        var rowsBefore = await stack.MetricAsync("fanout-worker", "ig_fanout_feed_rows_total");

        var payload = new
        {
            mediaId, ownerId = author.Id, kind = "Image", contentType = "image/jpeg", quarantineKey = $"originals/{mediaId:N}",
            sizeBytes = file.Length, sha256 = sha, fileName = "dup.jpg", attempt = 1
        };
        var sameId = Guid.CreateVersion7();
        for (var i = 0; i < 3; i++) await PublishRawAsync("media.processing-requested", sameId, Envelope(sameId, "media.processing-requested", payload));   // broker redelivery / publisher retry
        for (var i = 0; i < 2; i++) { var id = Guid.CreateVersion7(); await PublishRawAsync("media.processing-requested", id, Envelope(id, "media.processing-requested", payload)); } // a second producer re-requests
        // And a duplicate post.published for the already fanned-out post.
        var postPayload = new { postId, authorId = author.Id, createdAt = DateTimeOffset.UtcNow, authorState = "Regular", authorIsPrivate = false };
        var pid = Guid.CreateVersion7(); await PublishRawAsync("post.published", pid, Envelope(pid, "post.published", postPayload));

        await Stack.Eventually(async () => await stack.MetricAsync("media-worker", "ig_messages_consumed_total") - consumedBefore >= 3, TimeSpan.FromSeconds(60), "duplicates consumed");
        await Task.Delay(5000);
        var after = await author.Api.WaitMediaAsync(mediaId, TimeSpan.FromSeconds(30));
        var feed = await follower.Api.FeedAsync(limit: 50);
        var occurrences = ApiClient.PostIds(feed).Count(p => p == postId);
        var posts = (await author.Api.GetJsonAsync($"api/users/{author.Id}/posts"))!;
        s.Measure("mediaStatusAfter", after["status"]!.GetValue<string>());
        s.Measure("variantsBefore", before["urls"]!.AsObject().Count); s.Measure("variantsAfter", after["urls"]!.AsObject().Count);
        s.Measure("inboxDuplicatesDropped", await stack.MetricAsync("media-worker", "ig_messages_duplicate_total") - dupBefore);
        s.Measure("messagesConsumed", await stack.MetricAsync("media-worker", "ig_messages_consumed_total") - consumedBefore);
        s.Measure("feedOccurrencesOfPost", occurrences);
        s.Measure("extraFeedRowsWrittenByDuplicatePostEvent", await stack.MetricAsync("fanout-worker", "ig_fanout_feed_rows_total") - rowsBefore);
        s.Measure("authorPostCount", posts["items"]?.AsArray().Count ?? posts.AsArray().Count);
        Assert.Equal("Ready", after["status"]!.GetValue<string>());
        Assert.Equal(before["urls"]!.AsObject().Count, after["urls"]!.AsObject().Count);
        Assert.Equal(1, occurrences);
        s.Note("Feed rows are upserts keyed by (viewer, bucket, post_id): a re-fan-out rewrites the same rows (counted as writes) but cannot create a duplicate entry.");
    });

    // ------------------------------------------------------------------ S11

    [SkippableFact(DisplayName = "S11 Redis paused: feed, posting and engagement keep working from Cassandra; cache recovers")]
    public Task RedisOutage() => Scenario.RunAsync(stack, "S11", "Disable Redis and measure system behavior", async s =>
    {
        var author = await stack.UserAsync("author");
        var bob = await stack.UserAsync("bob");
        await stack.FollowAsync(bob, author);
        var media = await author.Api.UploadAsync(stack.SampleImage(), "redis.jpg", "image/jpeg");
        await author.Api.WaitMediaAsync(media, TimeSpan.FromMinutes(2));
        s.Measure("baseline", Summ(await LoadAsync(200, 20, "redis-up")));
        await Stack.Docker("pause instagram-redis-1");
        try
        {
            await Task.Delay(2000);
            var during = await LoadAsync(200, 30, "redis-down");
            s.Measure("redisPaused", Summ(during));
            var postId = await author.Api.CreatePostAsync([media], "posted while redis is down");
            using (var like = await bob.Api.SendAsync(HttpMethod.Post, $"api/posts/{postId}/likes")) s.Measure("likeWhileRedisDown", (int)like.StatusCode);
            var feed = await bob.Api.FeedAsync(limit: 50);
            s.Measure("degradedNotes", feed["diagnostics"]!["notes"]);
            var cfg = (await stack.Admin.GetJsonAsync("api/feed/admin/config"))!;
            s.Measure("redisCircuitDuringOutage", cfg["redisCircuit"]!.GetValue<string>());
            if (during is not null) Assert.True(during.ErrorRate < 0.01, $"error rate during Redis outage {during.ErrorRate:P2}");
            var visible = await Stack.TimeUntil(() => stack.FeedContainsAsync(bob, postId), TimeSpan.FromSeconds(60), "post visible without Redis");
            s.Measure("secondsUntilNewPostVisibleWithoutRedis", visible);
        }
        finally { await Stack.Docker("unpause instagram-redis-1"); }
        var recover = await Stack.TimeUntil(async () => (await stack.Admin.GetJsonAsync("api/feed/admin/config"))!["redisCircuit"]!.GetValue<string>() == "closed",
            TimeSpan.FromSeconds(90), "redis circuit closed");
        s.Measure("secondsUntilCircuitClosedAfterUnpause", recover);
        s.Measure("afterRecovery", Summ(await LoadAsync(200, 20, "redis-recovered")));
    });

    // ------------------------------------------------------------------ S12b

    [SkippableFact(DisplayName = "S12b ranking service stopped: feed stays available in chronological order and recovers")]
    public Task RankingServiceDown() => Scenario.RunAsync(stack, "S12b", "Disable ranking (service down) and verify chronological fallback", async s =>
    {
        var bob = await stack.UserAsync("bob");
        await Stack.Docker("stop instagram-ranking-grpc-1");
        try
        {
            var during = await LoadAsync(200, 20, "ranking-down");
            s.Measure("rankingDown", Summ(during));
            await Task.Delay(16_000);
            var feed = await bob.Api.FeedAsync(limit: 20);
            var d = feed["diagnostics"]!;
            s.Measure("rankingReported", d["ranking"]!.GetValue<string>()); s.Measure("fallback", d["rankingFallback"]!.GetValue<bool>()); s.Measure("notes", d["notes"]);
            Assert.Equal("chronological", d["ranking"]!.GetValue<string>());
            var times = feed["items"]!.AsArray().Select(i => i!["post"]!["createdAt"]!.GetValue<DateTimeOffset>()).ToList();
            Assert.Equal(times.OrderByDescending(t => t), times);
            if (during is not null) Assert.True(during.ErrorRate < 0.01, $"errors while ranking down: {during.ErrorRate:P2}");
        }
        finally { await Stack.Docker("start instagram-ranking-grpc-1"); }
        await Stack.WaitHealthyAsync("instagram-ranking-grpc-1", TimeSpan.FromMinutes(2));
        var back = await Stack.TimeUntil(async () =>
        {
            var f = await (await stack.UserAsync("bob")).Api.FeedAsync(limit: 20, cursor: null);
            return f["diagnostics"]!["ranking"]!.GetValue<string>() != "chronological" || f["items"]!.AsArray().Count < 2;
        }, TimeSpan.FromSeconds(90), "ranked feed again");
        s.Measure("secondsUntilRankedAgainAfterRestart", back);
    });

    // ------------------------------------------------------------------ S13

    [SkippableFact(DisplayName = "S13 RabbitMQ stopped for 30 s: writes are accepted (outbox), events flow after recovery")]
    public Task RabbitMqInterruption() => Scenario.RunAsync(stack, "S13", "Interrupt RabbitMQ connectivity and verify recovery", async s =>
    {
        var author = await stack.UserAsync("author");
        var bob = await stack.UserAsync("bob");
        await stack.FollowAsync(bob, author);
        var media = await author.Api.UploadAsync(stack.SampleImage(), "mq.jpg", "image/jpeg");
        await author.Api.WaitMediaAsync(media, TimeSpan.FromMinutes(2));
        await Stack.Docker("stop instagram-rabbitmq-1");
        var stoppedAt = Stopwatch.StartNew();
        Guid postId;
        try
        {
            await Task.Delay(3000);
            postId = await author.Api.CreatePostAsync([media], "posted while the broker is down");
            using (var like = await bob.Api.SendAsync(HttpMethod.Post, $"api/posts/{postId}/likes")) s.Measure("likeDuringOutage", (int)like.StatusCode);
            using (var feed = await bob.Api.SendAsync(HttpMethod.Get, "api/feed")) s.Measure("feedDuringOutage", (int)feed.StatusCode);
            s.Measure("postAcceptedDuringOutage", true);
            Assert.False(await stack.FeedContainsAsync(bob, postId));   // push fan-out cannot happen yet
            while (stoppedAt.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(500);
        }
        finally { await Stack.Docker("start instagram-rabbitmq-1"); }
        var restarted = Stopwatch.StartNew();
        await Stack.WaitHealthyAsync("instagram-rabbitmq-1", TimeSpan.FromMinutes(3));
        s.Measure("brokerSecondsToHealthy", Math.Round(restarted.Elapsed.TotalSeconds, 1));
        var delivered = await Stack.TimeUntil(() => stack.FeedContainsAsync(bob, postId), TimeSpan.FromMinutes(3), "post fanned out after broker recovery");
        s.Measure("secondsFromBrokerStartUntilFollowerSeesPost", Math.Round(restarted.Elapsed.TotalSeconds, 1));
        var notified = await Stack.TimeUntil(async () => (await author.Api.GetJsonAsync("api/notifications"))!.ToJsonString().Contains(postId.ToString()), TimeSpan.FromMinutes(2), "like notification delivered");
        s.Measure("likeNotificationDeliveredAfterRecovery", true);
        s.Measure("dlqDepthsAfter", (await stack.Admin.GetJsonAsync("api/ops/queues"))?.ToJsonString() is { } q && q.Length < 4000 ? JsonNode.Parse(q) : "n/a");
    });

    // ------------------------------------------------------------------ S15

    [SkippableFact(DisplayName = "S15 object-storage origin down: CDN serves cached media, uncached fails over / fails fast, uploads rejected cleanly")]
    public Task OriginFailure() => Scenario.RunAsync(stack, "S15", "Simulate a regional object-storage origin failure", async s =>
    {
        var author = await stack.UserAsync("author");
        var postId = await stack.PublishImageAsync(author, "origin failure");
        var post = (await author.Api.GetJsonAsync($"api/posts/{postId}"))!;
        var urls = post["media"]![0]!["urls"]!.AsObject().Select(kv => kv.Value!.GetValue<string>()).ToList();
        var cached = urls[0]; var uncached = urls[^1];
        using (var w = await stack.Plain.GetAsync(cached)) Assert.Equal(HttpStatusCode.OK, w.StatusCode);
        var replicaRunning = (await Stack.Docker("ps --filter name=instagram-objectstore-replica-1 --format {{.Names}}")).Trim().Length > 0;
        s.Measure("replicaOriginRunning", replicaRunning);
        await Stack.Docker("stop instagram-objectstore-1");
        try
        {
            using (var c = await stack.Plain.GetAsync(cached)) { s.Measure("cachedObject", $"{(int)c.StatusCode} {c.Headers.GetValues("X-Cache-Status").FirstOrDefault()}"); Assert.Equal(HttpStatusCode.OK, c.StatusCode); }
            var t = Stopwatch.StartNew();
            using (var u = await stack.Plain.GetAsync(uncached))
            {
                s.Measure("uncachedObject", $"{(int)u.StatusCode} {u.Headers.GetValues("X-Cache-Status").FirstOrDefault()} in {t.ElapsedMilliseconds} ms");
                if (replicaRunning) Assert.Equal(HttpStatusCode.OK, u.StatusCode);
                else Assert.True(t.Elapsed < TimeSpan.FromSeconds(10), "edge must fail fast when no origin is reachable");
            }
            var (init, _) = await author.Api.InitiateAsync("x.jpg", "image/jpeg", 100_000, null);
            s.Measure("initiateUploadDuringOutage", (int)init.StatusCode);
            using (var feed = await author.Api.SendAsync(HttpMethod.Get, "api/feed")) { s.Measure("feedDuringOutage", (int)feed.StatusCode); Assert.Equal(HttpStatusCode.OK, feed.StatusCode); }
        }
        finally { await Stack.Docker("start instagram-objectstore-1"); }
        var back = await Stack.TimeUntil(async () => { using var r = await stack.Plain.GetAsync(uncached); return r.StatusCode == HttpStatusCode.OK; }, TimeSpan.FromSeconds(60), "origin back");
        s.Measure("secondsUntilOriginServesAgain", back);
        if (!replicaRunning) s.Note("Secondary-origin failover is configured (nginx backup upstream + replication worker) but the replica origin was not running in this run (compose profile `full`).");
    });

    // ------------------------------------------------------------------ S20

    [SkippableFact(DisplayName = "S20 simultaneous uploads, feed reads and engagement")]
    public Task MixedTraffic() => Scenario.RunAsync(stack, "S20", "Generate simultaneous upload, feed, and engagement traffic", async s =>
    {
        var m = Manifest();
        Skip.If(m is null, "needs a seeded graph: benchmarks/run-benchmarks.sh seed");
        var ctx = new LoadContext { Http = stack.Http, Minter = stack.Minter, Users = m!.Users, SampleEvery = 5 };
        await new OpenModelRunner(new FeedScenario(ctx)).RunAsync([new Phase(50, TimeSpan.FromSeconds(3))], "prime", default);
        var mixedTask = new OpenModelRunner(new MixedScenario(ctx, feed: 0.75, like: 0.15, comment: 0.05, profile: 0.03)).RunAsync([new Phase(250, TimeSpan.FromSeconds(60), "mixed")], "mixed", default);
        var uploadTask = new OpenModelRunner(new UploadScenario(ctx, stack.SampleImage(), "image/jpeg", 4)).RunAsync([new Phase(2, TimeSpan.FromSeconds(60), "uploads")], "uploads", default);
        var mediaBefore = await stack.MetricAsync("media-worker", "ig_media_outcomes_total");
        var (mixed, uploads) = (await mixedTask, await uploadTask);
        await Task.Delay(15_000);
        var processed = await stack.MetricAsync("media-worker", "ig_media_outcomes_total") - mediaBefore;
        s.Measure("mixed", new { mixed.OkRps, mixed.ErrorRate, p50 = mixed.Latency.P50, p99 = mixed.Latency.P99, perOp = mixed.PerOperation, mixed.StatusCodes });
        s.Measure("uploads", new { uploads.Ok, uploads.Errors, p50 = uploads.Latency.P50, p99 = uploads.Latency.P99, uploads.StatusCodes });
        s.Measure("mediaProcessedWithin15sAfter", processed);
        Assert.True(mixed.ErrorRate < 0.01, $"mixed error rate {mixed.ErrorRate:P2}");
        Assert.True(uploads.ErrorRate < 0.05, $"upload error rate {uploads.ErrorRate:P2}");
    });
}
