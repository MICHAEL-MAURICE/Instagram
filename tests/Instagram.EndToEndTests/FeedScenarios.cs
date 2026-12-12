using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Instagram.LoadGenerator;

namespace Instagram.EndToEndTests;

[Collection("stack")]
public sealed class FeedScenarios(Stack stack)
{
    private static string? SourceOf(JsonNode feed, Guid postId) =>
        feed["items"]!.AsArray().FirstOrDefault(i => i!["post"]!["postId"]!.GetValue<Guid>() == postId)?["source"]?.GetValue<string>();

    private SeedManifest? Manifest()
    {
        var p = Path.Combine(stack.Repo, "benchmarks", "Results", "seed-manifest.json");
        return File.Exists(p) ? SeedManifest.Load(p) : null;
    }

    [SkippableFact(DisplayName = "S08 regular author: durable post, follower fan-out, followers see it via push")]
    public Task RegularPublishing() => Scenario.RunAsync(stack, "S08", "Simulate regular-user publishing", async s =>
    {
        await stack.Admin.SetFeedConfigAsync(strategy: "Hybrid", visibility: "Strict", ranking: true);
        var author = await stack.UserAsync("author");
        var followers = new[] { await stack.UserAsync("bob"), await stack.UserAsync("carol") };
        foreach (var f in followers) await stack.FollowAsync(f, author);
        var rowsBefore = await stack.MetricAsync("fanout-worker", "ig_fanout_feed_rows_total");
        var sw = Stopwatch.StartNew();
        var postId = await stack.PublishImageAsync(author, "regular post");
        var publishMs = sw.Elapsed.TotalMilliseconds;
        var visible = new List<double>();
        foreach (var f in followers)
            visible.Add(await Stack.TimeUntil(() => stack.FeedContainsAsync(f, postId), TimeSpan.FromSeconds(60), $"{f.Name} sees post"));
        var feed = await followers[0].Api.FeedAsync(limit: 50);
        var rowsDelta = await stack.MetricAsync("fanout-worker", "ig_fanout_feed_rows_total") - rowsBefore;
        s.Measure("uploadProcessAndCreateMs", Math.Round(publishMs)); s.Measure("secondsUntilVisiblePerFollower", visible);
        s.Measure("fanoutRowsWritten", rowsDelta); s.Measure("source", SourceOf(feed, postId));
        Assert.Equal("Push", SourceOf(feed, postId));
        Assert.True(rowsDelta >= followers.Length, $"expected >= {followers.Length} push rows, got {rowsDelta}");
        // Idempotent post creation: replaying the request with the same Idempotency-Key returns the same post.
        var media = await author.Api.UploadAsync(stack.SampleImage(), "idem.jpg", "image/jpeg");
        await author.Api.WaitMediaAsync(media, TimeSpan.FromMinutes(2));
        var key = Guid.NewGuid().ToString("N");
        var p1 = await author.Api.CreatePostAsync([media], "idempotent", key);
        var p2 = await author.Api.CreatePostAsync([media], "idempotent", key);
        Assert.Equal(p1, p2);
        s.Measure("idempotencyKeyReplaySamePost", p1 == p2);
    });

    [SkippableFact(DisplayName = "S09 celebrity author (50k logical followers): no write fan-out, followers see it via merge-on-read")]
    public Task CelebrityPublishing() => Scenario.RunAsync(stack, "S09", "Simulate celebrity publishing with a large logical follower count", async s =>
    {
        var m = Manifest();
        Skip.If(m is null, "needs a seeded graph: benchmarks/run-benchmarks.sh seed");
        await stack.Admin.SetFeedConfigAsync(strategy: "Hybrid");
        await Task.Delay(3000);
        var celeb = m!.Users.First(u => u.Id == m.Celebrities[0]);
        var api = new ApiClient(stack.Http, stack.Minter.Mint(celeb.Id, celeb.Username));
        var profile = (await api.GetJsonAsync($"api/users/{celeb.Id}"))!;
        s.Measure("logicalFollowers", profile["followers"]!.GetValue<long>()); s.Measure("celebrityState", profile["celebrityState"]!.GetValue<string>());
        Assert.Equal("Celebrity", profile["celebrityState"]!.GetValue<string>());
        var media = await api.UploadAsync(stack.SampleImage(), "celeb.jpg", "image/jpeg");
        await api.WaitMediaAsync(media, TimeSpan.FromMinutes(2));
        var rowsBefore = await stack.MetricAsync("fanout-worker", "ig_fanout_feed_rows_total");
        var skippedBefore = await stack.MetricAsync("fanout-worker", "ig_fanout_skipped_celebrity_total");
        var sw = Stopwatch.StartNew();
        var postId = await api.CreatePostAsync([media], "celebrity post");
        s.Measure("createPostMs", Math.Round(sw.Elapsed.TotalMilliseconds, 1));
        var follower = m.Users.First(u => u.Id == m.FollowerSamples[celeb.Id][0]);
        var fApi = new ApiClient(stack.Http, stack.Minter.Mint(follower.Id, follower.Username));
        var seconds = await Stack.TimeUntil(async () => ApiClient.PostIds(await fApi.FeedAsync(limit: 50)).Contains(postId), TimeSpan.FromSeconds(60), "follower sees celebrity post");
        await Stack.Eventually(async () => await stack.MetricAsync("fanout-worker", "ig_fanout_skipped_celebrity_total") > skippedBefore, TimeSpan.FromSeconds(30), "fan-out skip recorded");
        await Task.Delay(5000);
        var rowsDelta = await stack.MetricAsync("fanout-worker", "ig_fanout_feed_rows_total") - rowsBefore;
        var feed = await fApi.FeedAsync(limit: 50);
        s.Measure("secondsUntilFollowerSeesPost", seconds); s.Measure("fanoutRowsWritten", rowsDelta); s.Measure("source", SourceOf(feed, postId));
        s.Measure("feedDiagnostics", feed["diagnostics"]);
        Assert.Equal("Celebrity", SourceOf(feed, postId));
        Assert.Equal(0, rowsDelta);   // concurrent unrelated fan-out would make this flaky; the suite runs sequentially
        s.Note("Write amplification for the same author under pure push is measured by `loadgen fanout` (benchmarks/Results/*fanout-comparison*.json).");
    });

    [SkippableFact(DisplayName = "S10 push, pull and hybrid strategies all serve a correct feed (latency comparison in benchmarks)")]
    public Task StrategiesAreInterchangeable() => Scenario.RunAsync(stack, "S10", "Compare pure push, pure pull, and hybrid feed strategies", async s =>
    {
        var author = await stack.UserAsync("author");
        var bob = await stack.UserAsync("bob");
        await stack.FollowAsync(bob, author);
        var postId = await stack.PublishImageAsync(author, "strategy comparison");
        await Stack.Eventually(() => stack.FeedContainsAsync(bob, postId), TimeSpan.FromSeconds(60), "push delivery");
        var results = new Dictionary<string, object>();
        try
        {
            foreach (var strategy in new[] { "Push", "Pull", "Hybrid" })
            {
                await stack.Admin.SetFeedConfigAsync(strategy: strategy);
                await Task.Delay(3000);
                var lat = new List<double>();
                JsonNode? feed = null;
                for (var i = 0; i < 40; i++)
                {
                    var t = Stopwatch.StartNew();
                    feed = await bob.Api.FeedAsync(limit: 20);
                    lat.Add(t.Elapsed.TotalMilliseconds);
                }
                lat.Sort();
                var d = feed!["diagnostics"]!;
                results[strategy] = new
                {
                    containsPost = ApiClient.PostIds(feed).Contains(postId), source = SourceOf(feed, postId),
                    p50Ms = Math.Round(lat[lat.Count / 2], 1), p95Ms = Math.Round(lat[(int)(lat.Count * 0.95)], 1),
                    strategyReported = d["strategy"]!.GetValue<string>(), push = d["pushCandidates"]!.GetValue<int>(), pull = d["pullCandidates"]!.GetValue<int>()
                };
                Assert.Equal(strategy, d["strategy"]!.GetValue<string>());
                Assert.True(ApiClient.PostIds(feed).Contains(postId), $"{strategy} feed is missing the post");
            }
        }
        finally { await stack.Admin.SetFeedConfigAsync(strategy: "Hybrid"); }
        s.Measure("perStrategy", results);
        s.Note("Sequential single-viewer latencies only; open-model throughput comparison is in benchmarks/Results (strategy-*).");
    });

    [SkippableFact(DisplayName = "S12a ranking disabled by configuration -> chronological order")]
    public Task RankingDisabledByConfig() => Scenario.RunAsync(stack, "S12a", "Disable ranking and verify chronological fallback (configuration)", async s =>
    {
        var bob = await stack.UserAsync("bob");
        var author = await stack.UserAsync("author");
        await stack.FollowAsync(bob, author);
        await stack.PublishImageAsync(author, "ranking-a");
        await stack.PublishImageAsync(author, "ranking-b");
        try
        {
            await stack.Admin.SetFeedConfigAsync(ranking: false);
            await Task.Delay(3000);
            await Task.Delay(16_000);   // let the first-page cache (15 s) expire so the page is recomputed
            var feed = await bob.Api.FeedAsync(limit: 20);
            var times = feed["items"]!.AsArray().Select(i => i!["post"]!["createdAt"]!.GetValue<DateTimeOffset>()).ToList();
            s.Measure("rankingReported", feed["diagnostics"]!["ranking"]!.GetValue<string>()); s.Measure("items", times.Count);
            Assert.Equal("chronological", feed["diagnostics"]!["ranking"]!.GetValue<string>());
            Assert.Equal(times.OrderByDescending(t => t), times);
        }
        finally { await stack.Admin.SetFeedConfigAsync(ranking: true); }
    });

    [SkippableFact(DisplayName = "S17 delete post: gone from feeds, API, CDN and origin storage")]
    public Task DeletePost() => Scenario.RunAsync(stack, "S17", "Delete a post and verify visibility, cache, and storage cleanup", async s =>
    {
        await stack.Admin.SetFeedConfigAsync(strategy: "Hybrid", visibility: "Strict");
        var author = await stack.UserAsync("deleter");
        var bob = await stack.UserAsync("bob");
        await stack.FollowAsync(bob, author);
        var postId = await stack.PublishImageAsync(author, "to be deleted");
        await Stack.Eventually(() => stack.FeedContainsAsync(bob, postId), TimeSpan.FromSeconds(60), "follower sees post");
        var post = (await bob.Api.GetJsonAsync($"api/posts/{postId}"))!;
        var mediaId = post["media"]![0]!["mediaId"]!.GetValue<Guid>();
        var urls = post["media"]![0]!["urls"]!.AsObject().Select(kv => kv.Value!.GetValue<string>()).ToList();
        // Warm the CDN so deletion has to purge real cache entries.
        var cacheBefore = new List<string>();
        foreach (var u in urls.Take(3))
        {
            using var r1 = await stack.Plain.GetAsync(u); using var r2 = await stack.Plain.GetAsync(u);
            cacheBefore.Add($"{(int)r2.StatusCode}:{r2.Headers.GetValues("X-Cache-Status").FirstOrDefault()}");
        }
        s.Measure("cdnBeforeDelete", cacheBefore);
        var sw = Stopwatch.StartNew();
        using (var d = await author.Api.SendAsync(HttpMethod.Delete, $"api/posts/{postId}")) Assert.Equal(HttpStatusCode.NoContent, d.StatusCode);
        // Visibility is immediate: Strict mode re-reads status for every page, including first-page cache hits.
        Assert.False(await stack.FeedContainsAsync(bob, postId));
        Assert.Equal(HttpStatusCode.NotFound, await HttpAssert.StatusAsync(bob.Api.SendAsync(HttpMethod.Get, $"api/posts/{postId}")));
        s.Measure("hiddenFromFeedAndApiImmediately", true);
        var cdnGone = await Stack.TimeUntil(async () =>
        {
            foreach (var u in urls) { using var r = await stack.Plain.GetAsync(u); if (r.StatusCode != HttpStatusCode.NotFound) return false; }
            return true;
        }, TimeSpan.FromSeconds(120), "CDN returns 404 for every variant");
        s.Measure("secondsUntilAllVariantsGoneFromCdn", cdnGone);
        var job = (await stack.Admin.GetJsonAsync($"api/ops/deletions/{mediaId}"))!;
        s.Measure("deletionJob", job);
        // Origin: the object itself is gone (not merely hidden by the edge).
        var origin = $"http://127.0.0.1:9000/ig-media{new Uri(urls[0]).AbsolutePath}";
        using (var o = await stack.Plain.GetAsync(origin)) { s.Measure("originStatusForDeletedObject", (int)o.StatusCode); Assert.True(o.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden); }
        s.Measure("totalSecondsToFullCleanup", Math.Round(sw.Elapsed.TotalSeconds, 1));
    });

    [SkippableFact(DisplayName = "S19 private and deleted content vs stale first-page / post / CDN caches")]
    public Task PrivateAndDeletedVsStaleCaches() => Scenario.RunAsync(stack, "S19", "Test private or deleted content against stale feed and media caches", async s =>
    {
        var author = await stack.UserAsync("private");
        var follower = await stack.UserAsync("bob");
        var stranger = await stack.UserAsync("stranger");
        await stack.FollowAsync(follower, author);
        foreach (var mode in new[] { "Strict", "Cached" })
        {
            await stack.Admin.SetFeedConfigAsync(visibility: mode);
            await Task.Delay(3000);
            var postId = await stack.PublishImageAsync(author, $"stale-{mode}");
            await Stack.Eventually(() => stack.FeedContainsAsync(follower, postId), TimeSpan.FromSeconds(60), "follower sees post");
            _ = await follower.Api.FeedAsync(limit: 50);                            // first page now cached (15 s TTL) with the post in it
            _ = await follower.Api.GetJsonAsync($"api/posts/{postId}");              // post body now in L1/L2
            using (var d = await author.Api.SendAsync(HttpMethod.Delete, $"api/posts/{postId}")) Assert.Equal(HttpStatusCode.NoContent, d.StatusCode);
            var hidden = await Stack.TimeUntil(async () => !await stack.FeedContainsAsync(follower, postId), TimeSpan.FromSeconds(30), $"{mode}: deleted post hidden");
            s.Measure($"{mode}.secondsUntilDeletedPostHiddenFromFeed", hidden);
            if (mode == "Strict") Assert.True(hidden < 1.0, "Strict mode must hide a deleted post on the next read");
        }
        await stack.Admin.SetFeedConfigAsync(visibility: "Strict");

        // Public -> private: a stranger who could see the post must lose access immediately.
        var postPublic = await stack.PublishImageAsync(author, "becomes private");
        Assert.Equal(HttpStatusCode.OK, await HttpAssert.StatusAsync(stranger.Api.SendAsync(HttpMethod.Get, $"api/posts/{postPublic}")));
        var oldPublicUrls = (await stranger.Api.GetJsonAsync($"api/posts/{postPublic}"))!["media"]![0]!["urls"]!.AsObject().Select(kv => kv.Value!.GetValue<string>()).ToList();
        using (var u = await author.Api.SendAsync(HttpMethod.Put, "api/users/me", new { isPrivate = true })) Assert.True(u.IsSuccessStatusCode);
        try
        {
            var strangerPost = await HttpAssert.StatusAsync(stranger.Api.SendAsync(HttpMethod.Get, $"api/posts/{postPublic}"));
            var strangerList = await stranger.Api.SendAsync(HttpMethod.Get, $"api/users/{author.Id}/posts");
            var listBody = await strangerList.Content.ReadAsStringAsync();
            s.Measure("strangerPostStatusAfterPrivate", (int)strangerPost); s.Measure("strangerProfilePostsStatus", (int)strangerList.StatusCode);
            Assert.True(strangerPost is HttpStatusCode.NotFound or HttpStatusCode.Forbidden, $"stranger still sees post: {strangerPost}");
            Assert.DoesNotContain(postPublic.ToString(), listBody);
            // The follower still sees it, with SIGNED private URLs.
            var forFollower = (await follower.Api.GetJsonAsync($"api/posts/{postPublic}"))!;
            var privUrl = forFollower["media"]![0]!["urls"]!.AsObject().First().Value!.GetValue<string>();
            s.Measure("followerUrlIsSigned", privUrl.Contains("/p/") && privUrl.Contains("md5="));
            Assert.Contains("/p/", privUrl);
            using (var ok = await stack.Plain.GetAsync(privUrl)) s.Measure("signedUrlStatus", (int)ok.StatusCode);
            var unsigned = privUrl.Split('?')[0];
            using (var bad = await stack.Plain.GetAsync(unsigned)) { s.Measure("unsignedPrivateUrlStatus", (int)bad.StatusCode); Assert.Equal(HttpStatusCode.Forbidden, bad.StatusCode); }
            var tampered = privUrl.Replace("expires=", "expires=9");
            using (var bad2 = await stack.Plain.GetAsync(tampered)) { s.Measure("tamperedSignedUrlStatus", (int)bad2.StatusCode); Assert.NotEqual(HttpStatusCode.OK, bad2.StatusCode); }
            // Known limitation, measured rather than asserted: the public /m/ URL handed out while the account was public.
            using (var old = await stack.Plain.GetAsync(oldPublicUrls[0]))
            {
                s.Measure("previouslyIssuedPublicUrlStatusAfterGoingPrivate", (int)old.StatusCode);
                if (old.StatusCode == HttpStatusCode.OK)
                    s.Note("LIMITATION: a /m/ URL issued while the account was public keeps working after it goes private (the object key is unguessable but not revoked). Production fix: move objects to a private prefix / rotate keys on visibility change.");
            }
        }
        finally { using var _ = await author.Api.SendAsync(HttpMethod.Put, "api/users/me", new { isPrivate = false }); }
    });

    [SkippableFact(DisplayName = "S16 cold (old) media becomes popular: one origin fetch, then edge hits")]
    public Task OldMediaPopularAgain() => Scenario.RunAsync(stack, "S16", "Make old media popular again and evaluate cache behavior", async s =>
    {
        var author = await stack.UserAsync("author");
        var postId = await stack.PublishImageAsync(author, "old media");
        var post = (await author.Api.GetJsonAsync($"api/posts/{postId}"))!;
        // A variant nobody has requested yet == an object that is only at the origin ("old, cold" content).
        var url = post["media"]![0]!["urls"]!.AsObject().Select(kv => kv.Value!.GetValue<string>()).First(u => u.Contains("w320") || u.Contains("thumb"));
        var statuses = new System.Collections.Concurrent.ConcurrentBag<(string Cache, double Ms)>();
        await Task.WhenAll(Enumerable.Range(0, 50).Select(async _ =>
        {
            var t = Stopwatch.StartNew();
            using var r = await stack.Plain.GetAsync(url);
            await r.Content.ReadAsByteArrayAsync();
            statuses.Add((r.Headers.TryGetValues("X-Cache-Status", out var v) ? v.First() : "?", t.Elapsed.TotalMilliseconds));
        }));
        var byStatus = statuses.GroupBy(x => x.Cache).ToDictionary(g => g.Key, g => g.Count());
        s.Measure("burst50ByCacheStatus", byStatus);
        var after = new List<double>();
        for (var i = 0; i < 20; i++) { var t = Stopwatch.StartNew(); using var r = await stack.Plain.GetAsync(url); await r.Content.ReadAsByteArrayAsync(); after.Add(t.Elapsed.TotalMilliseconds); }
        after.Sort();
        s.Measure("originFetches(MISS)", byStatus.GetValueOrDefault("MISS")); s.Measure("hitP50MsAfterwards", Math.Round(after[10], 2));
        s.Measure("missLatencyMs", Math.Round(statuses.Where(x => x.Cache == "MISS").Select(x => x.Ms).DefaultIfEmpty(0).Max(), 1));
        Assert.Equal(1, byStatus.GetValueOrDefault("MISS"));   // proxy_cache_lock coalesces the burst into one origin request
        s.Note("Storage-class tiering (hot->cold->archive lifecycle) is configured on the bucket but RustFS does not execute transitions locally; restore-from-archive latency is not measured.");
    });
}
