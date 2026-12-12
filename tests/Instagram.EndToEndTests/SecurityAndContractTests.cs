using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Instagram.LoadGenerator;

namespace Instagram.EndToEndTests;

[Collection("stack")]
public sealed class SecurityTests(Stack stack)
{
    private async Task<HttpStatusCode> WithToken(string token, string path = "api/feed")
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var r = await stack.Http.SendAsync(req);
        return r.StatusCode;
    }

    [SkippableFact(DisplayName = "JWT: missing, tampered, wrongly signed and expired tokens are rejected")]
    public async Task JwtValidation()
    {
        stack.RequireStack();
        var u = await stack.UserAsync("bob");
        Assert.Equal(HttpStatusCode.OK, await WithToken(u.Api.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, await HttpAssert.StatusAsync(stack.Http.GetAsync("api/feed")));
        var parts = u.Api.Token.Split('.');
        var payload = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(Pad(parts[1]))))!;
        payload["sub"] = Guid.NewGuid().ToString();
        var forged = parts[0] + "." + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_') + "." + parts[2];
        Assert.Equal(HttpStatusCode.Unauthorized, await WithToken(forged));
        Assert.Equal(HttpStatusCode.Unauthorized, await WithToken(new TokenMinter("a-completely-different-signing-key-0123456789abcdef").Mint(u.Id, u.Username)));
        Assert.Equal(HttpStatusCode.Unauthorized, await WithToken(stack.Minter.Mint(u.Id, u.Username, lifetime: TimeSpan.FromMinutes(-10))));
        Assert.Equal(HttpStatusCode.Unauthorized, await WithToken(parts[0] + "." + parts[1] + "."));   // stripped signature ("alg":"none"-style)
    }

    private static string Pad(string b64) { b64 = b64.Replace('-', '+').Replace('_', '/'); return b64 + new string('=', (4 - b64.Length % 4) % 4); }

    [SkippableFact(DisplayName = "Authorization: admin endpoints require the admin role; X-User-Id spoofing is stripped")]
    public async Task AdminAndHeaderSpoofing()
    {
        stack.RequireStack();
        var u = await stack.UserAsync("bob");
        Assert.Equal(HttpStatusCode.Forbidden, await WithToken(u.Api.Token, "api/feed/admin/config"));
        Assert.Equal(HttpStatusCode.Forbidden, await WithToken(u.Api.Token, "api/ops/summary"));
        Assert.Equal(HttpStatusCode.OK, await WithToken(stack.Admin.Token, "api/feed/admin/config"));
        var victim = await stack.UserAsync("carol");
        using var r = await u.Api.SendAsync(HttpMethod.Get, "api/users/me", configure: req => req.Headers.Add("X-User-Id", victim.Id.ToString()));
        var me = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        Assert.Equal(u.Id, me["userId"]!.GetValue<Guid>());
    }

    [SkippableFact(DisplayName = "Gateway: per-user token bucket returns 429 with Retry-After; security headers present")]
    public async Task RateLimitAndHeaders()
    {
        stack.RequireStack();
        // A throwaway identity so other tests' buckets are untouched (limit 50 rps, burst 100).
        var token = stack.Minter.Mint(Guid.NewGuid(), "ratelimit-probe");
        var statuses = await Task.WhenAll(Enumerable.Range(0, 250).Select(_ => WithToken(token, "api/notifications")));
        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        var req = new HttpRequestMessage(HttpMethod.Get, "api/notifications");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var r = await stack.Http.SendAsync(req);
        if (r.StatusCode == HttpStatusCode.TooManyRequests) Assert.NotNull(r.Headers.RetryAfter);
        using var h = await stack.Http.GetAsync("api/feed");
        Assert.Equal("nosniff", h.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.True(h.Headers.Contains("X-Frame-Options") || h.Headers.Contains("Content-Security-Policy"));
    }

    [SkippableFact(DisplayName = "Request size limits: oversized JSON -> 413; oversized chunk -> 413")]
    public async Task BodyLimits()
    {
        stack.RequireStack();
        var u = await stack.UserAsync("bob");
        using var big = await u.Api.SendAsync(HttpMethod.Post, "api/posts", new { mediaIds = Array.Empty<Guid>(), caption = new string('x', 2 * 1024 * 1024) });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        var (_, s) = await u.Api.InitiateAsync("big.jpg", "image/jpeg", 20 * 1024 * 1024, null, chunkSize: 16 * 1024 * 1024);
        using var chunk = await u.Api.PutChunkAsync(s!.SessionId, 0, new byte[9 * 1024 * 1024]);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunk.StatusCode);
    }

    [SkippableFact(DisplayName = "Content validation: a Windows executable named .jpg is rejected, never published")]
    public async Task DisguisedExecutableRejected()
    {
        stack.RequireStack();
        var u = await stack.UserAsync("mallory");
        var exe = new byte[64 * 1024];
        exe[0] = (byte)'M'; exe[1] = (byte)'Z';
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(exe));
        var (_, s) = await u.Api.InitiateAsync("cat.jpg", "image/jpeg", exe.Length, sha);
        using var put = await u.Api.PutChunkAsync(s!.SessionId, 0, exe);
        using var c = await u.Api.CompleteAsync(s.SessionId);
        // Rejected on the first chunk (content signature 415 -> session failed -> complete 410), at assembly,
        // or in the media worker: in every case it must never become Ready.
        if (put.StatusCode == HttpStatusCode.UnsupportedMediaType) Assert.Equal(HttpStatusCode.Gone, c.StatusCode);
        else if (c.IsSuccessStatusCode)
        {
            var m = await u.Api.WaitMediaAsync(s.MediaId, TimeSpan.FromMinutes(2));
            Assert.NotEqual("Ready", m["status"]!.GetValue<string>());
        }
        else Assert.True((int)c.StatusCode is 415 or 422, $"unexpected {(int)c.StatusCode}");
    }

    [SkippableFact(DisplayName = "Concurrency: 8 simultaneous registrations of one username -> exactly one account")]
    public async Task ConcurrentRegistration()
    {
        stack.RequireStack();
        var name = $"race{stack.RunId}{Random.Shared.Next(1000, 9999)}";
        var codes = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            using var r = await stack.Http.PostAsJsonAsync("api/auth/register", new { username = name, email = $"{name}{i}@example.invalid", password = "E2e-Passw0rd!x" });
            return (int)r.StatusCode;
        }));
        Assert.Equal(1, codes.Count(c => c is >= 200 and < 300));
        Assert.All(codes.Where(c => c is < 200 or >= 300), c => Assert.True(c is 400 or 409 or 429, $"unexpected {c}"));
    }
}

[Collection("stack")]
public sealed class ContractTests(Stack stack)
{
    [SkippableFact(DisplayName = "Contract: feed page shape, cursor paging, invalid cursor -> 400 (not 500)")]
    public async Task FeedContract()
    {
        stack.RequireStack();
        var u = await stack.UserAsync("bob");
        var page = await u.Api.FeedAsync(limit: 2);
        Assert.NotNull(page["items"]);
        var d = page["diagnostics"]!;
        foreach (var f in new[] { "strategy", "ranking", "rankingFallback", "pushCandidates", "pullCandidates", "totalMs", "cacheHit", "degraded", "notes" })
            Assert.NotNull(d[f]);
        foreach (var item in page["items"]!.AsArray())
        {
            var p = item!["post"]!;
            foreach (var f in new[] { "postId", "authorId", "authorUsername", "createdAt", "media", "likeCount", "commentCount", "likedByViewer", "status" }) Assert.NotNull(p[f]);
            Assert.All(p["media"]!.AsArray(), m => Assert.All(m!["urls"]!.AsObject(), kv => Assert.StartsWith("http", kv.Value!.GetValue<string>())));   // references, never bytes
            Assert.Contains(item["source"]!.GetValue<string>(), new[] { "Push", "Pull", "Celebrity" });
        }
        if (page["nextCursor"]?.GetValue<string>() is { } cursor)
        {
            var next = await u.Api.FeedAsync(cursor, 2);
            Assert.Empty(ApiClient.PostIds(next).Intersect(ApiClient.PostIds(page)));   // stable, non-overlapping pages
        }
        Assert.Equal(HttpStatusCode.BadRequest, await HttpAssert.StatusAsync(u.Api.SendAsync(HttpMethod.Get, "api/feed?cursor=not-a-cursor")));
        Assert.Equal(HttpStatusCode.BadRequest, await HttpAssert.StatusAsync(u.Api.SendAsync(HttpMethod.Get, "api/feed?cursor=%25%25%25")));
    }

    [SkippableFact(DisplayName = "Contract: upload initiate/status shapes; validation errors are RFC 7807 problem details")]
    public async Task UploadContract()
    {
        stack.RequireStack();
        var u = await stack.UserAsync("bob");
        var (r, s) = await u.Api.InitiateAsync("a.jpg", "image/jpeg", 3_000_000, null);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        Assert.True(s!.ChunkSize > 0 && s.TotalChunks == (int)Math.Ceiling(3_000_000.0 / s.ChunkSize));
        var status = (await u.Api.UploadStatusAsync(s.SessionId))!;
        foreach (var f in new[] { "sessionId", "mediaId", "status", "totalChunks", "receivedChunks", "bytesReceived", "missingRanges", "expiresAt" }) Assert.NotNull(status[f]);
        using var bad = await u.Api.SendAsync(HttpMethod.Post, "api/uploads/initiate", new { fileName = "", contentType = "application/x-msdownload", totalSize = -1 });
        Assert.True((int)bad.StatusCode is 400 or 413 or 415);
        Assert.StartsWith("application/problem+json", bad.Content.Headers.ContentType?.MediaType ?? "");
        using var _ = await u.Api.SendAsync(HttpMethod.Delete, $"api/uploads/{s.SessionId}");
    }
}
