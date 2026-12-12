using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Instagram.LoadGenerator;

/// <summary>Thin typed client over the public gateway API, shared by the load generator and the E2E/resilience suite.</summary>
public sealed class ApiClient(HttpClient http, string token)
{
    public HttpClient Http => http;
    public string Token => token;

    public static HttpClient CreateHttp(string baseUrl, int maxConnections = 1024, TimeSpan? timeout = null) =>
        new(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = maxConnections,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = DecompressionMethods.None,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        }) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = timeout ?? TimeSpan.FromSeconds(30) };

    public HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, path.TrimStart('/')) { Content = content };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    public Task<HttpResponseMessage> SendAsync(HttpMethod m, string path, object? json = null, CancellationToken ct = default, Action<HttpRequestMessage>? configure = null)
    {
        var req = Request(m, path, json is null ? null : JsonContent.Create(json, options: LgJson.Options));
        configure?.Invoke(req);
        return http.SendAsync(req, ct);
    }

    public async Task<JsonNode?> GetJsonAsync(string path, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Get, path, ct: ct);
        r.EnsureSuccessStatusCode();
        return JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
    }

    public static async Task<JsonNode?> ReadJsonAsync(HttpResponseMessage r, CancellationToken ct = default)
    {
        var s = await r.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(s) ? null : JsonNode.Parse(s);
    }

    // ------------------------------------------------------------------ uploads

    public sealed record Session(Guid SessionId, Guid MediaId, int ChunkSize, int TotalChunks, int MaxParallelChunks);

    public async Task<(HttpResponseMessage Response, Session? Session)> InitiateAsync(string fileName, string contentType, long size, string? sha256, int? chunkSize = null, CancellationToken ct = default)
    {
        var r = await SendAsync(HttpMethod.Post, "api/uploads/initiate", new { fileName, contentType, totalSize = size, sha256, chunkSize }, ct);
        if (!r.IsSuccessStatusCode) return (r, null);
        var j = (await ReadJsonAsync(r, ct))!;
        return (r, new Session(j["sessionId"]!.GetValue<Guid>(), j["mediaId"]!.GetValue<Guid>(), j["chunkSize"]!.GetValue<int>(), j["totalChunks"]!.GetValue<int>(), j["maxParallelChunks"]!.GetValue<int>()));
    }

    public Task<HttpResponseMessage> PutChunkAsync(Guid sessionId, int chunk, ReadOnlyMemory<byte> data, string? sha = null, CancellationToken ct = default)
    {
        var content = new ReadOnlyMemoryContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var req = Request(HttpMethod.Put, $"api/uploads/{sessionId}/chunks/{chunk}", content);
        req.Headers.Add("X-Chunk-Sha256", sha ?? Convert.ToHexStringLower(SHA256.HashData(data.Span)));
        return http.SendAsync(req, ct);
    }

    public Task<HttpResponseMessage> CompleteAsync(Guid sessionId, CancellationToken ct = default) => SendAsync(HttpMethod.Post, $"api/uploads/{sessionId}/complete", ct: ct);

    public Task<JsonNode?> UploadStatusAsync(Guid sessionId, CancellationToken ct = default) => GetJsonAsync($"api/uploads/{sessionId}/status", ct);

    /// <summary>Full upload: initiate, PUT every chunk (bounded parallelism, retry on 5xx/429), complete. Returns the media id.</summary>
    public async Task<Guid> UploadAsync(byte[] file, string fileName, string contentType, int parallelism = 4, CancellationToken ct = default)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(file));
        var (resp, s) = await InitiateAsync(fileName, contentType, file.Length, sha, ct: ct);
        if (s is null) throw new HttpRequestException($"initiate failed: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync(ct)}");
        await Parallel.ForEachAsync(Enumerable.Range(0, s.TotalChunks), new ParallelOptions { MaxDegreeOfParallelism = Math.Min(parallelism, s.MaxParallelChunks), CancellationToken = ct }, async (i, c) =>
        {
            var slice = file.AsMemory(i * s.ChunkSize, Math.Min(s.ChunkSize, file.Length - i * s.ChunkSize));
            await RetryAsync(() => PutChunkAsync(s.SessionId, i, slice, ct: c), c);
        });
        await RetryAsync(() => CompleteAsync(s.SessionId, ct), ct);
        return s.MediaId;
    }

    public static async Task<HttpResponseMessage> RetryAsync(Func<Task<HttpResponseMessage>> send, CancellationToken ct, int attempts = 6)
    {
        for (var a = 1; ; a++)
        {
            HttpResponseMessage? r = null;
            try { r = await send(); }
            catch (HttpRequestException) when (a < attempts) { }
            catch (TaskCanceledException) when (a < attempts && !ct.IsCancellationRequested) { }
            if (r is not null && ((int)r.StatusCode < 500 && r.StatusCode != HttpStatusCode.TooManyRequests || a >= attempts))
            {
                if (!r.IsSuccessStatusCode) throw new HttpRequestException($"{r.RequestMessage?.Method} {r.RequestMessage?.RequestUri?.AbsolutePath} -> {(int)r.StatusCode} {await r.Content.ReadAsStringAsync(ct)}", null, r.StatusCode);
                return r;
            }
            var delay = r?.Headers.RetryAfter?.Delta ?? TimeSpan.FromMilliseconds(200 * Math.Pow(2, a));
            r?.Dispose();
            await Task.Delay(delay, ct);
        }
    }

    public async Task<JsonNode> WaitMediaAsync(Guid mediaId, TimeSpan timeout, CancellationToken ct = default, Func<JsonNode, bool>? until = null)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        JsonNode? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var r = await SendAsync(HttpMethod.Get, $"api/media/{mediaId}", ct: ct);
            if (r.IsSuccessStatusCode)
            {
                last = await ReadJsonAsync(r, ct);
                var status = last?["status"]?.GetValue<string>();
                if (until is not null ? until(last!) : status is "Ready" or "Failed" or "Rejected") return last!;
            }
            await Task.Delay(500, ct);
        }
        throw new TimeoutException($"media {mediaId} not done after {timeout}: {last?.ToJsonString()}");
    }

    // ------------------------------------------------------------------ social

    public async Task<Guid> CreatePostAsync(IReadOnlyList<Guid> media, string caption, string? idempotencyKey = null, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Post, "api/posts", new { mediaIds = media, caption }, ct,
            req => req.Headers.Add("Idempotency-Key", idempotencyKey ?? Guid.NewGuid().ToString("N")));
        var body = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"create post -> {(int)r.StatusCode} {body}", null, r.StatusCode);
        return JsonNode.Parse(body)!["postId"]!.GetValue<Guid>();
    }

    public async Task<JsonNode> FeedAsync(string? cursor = null, int limit = 20, CancellationToken ct = default) =>
        (await GetJsonAsync($"api/feed?limit={limit}" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct))!;

    public static IEnumerable<Guid> PostIds(JsonNode feed) =>
        feed["items"]!.AsArray().Select(i => i!["post"]!["postId"]!.GetValue<Guid>());

    public async Task SetFeedConfigAsync(string? strategy = null, string? visibility = null, bool? ranking = null, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Put, "api/feed/admin/config", new { strategy, visibility, rankingEnabled = ranking }, ct);
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"feed config -> {(int)r.StatusCode} {await r.Content.ReadAsStringAsync(ct)}");
    }
}

/// <summary>Reads a Prometheus text exposition and sums all series of a metric (optionally filtered by a label substring).</summary>
public static class PromScrape
{
    public static async Task<double> SumAsync(HttpClient http, string url, string metric, string? labelContains = null, CancellationToken ct = default)
    {
        var text = await http.GetStringAsync(url, ct);
        double sum = 0;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith('#') || !line.StartsWith(metric, StringComparison.Ordinal)) continue;
            var rest = line[metric.Length..];
            if (rest.Length > 0 && rest[0] != '{' && rest[0] != ' ') continue;   // a longer metric name sharing the prefix
            if (labelContains is not null && !line.Contains(labelContains, StringComparison.Ordinal)) continue;
            var after = (rest.StartsWith('{') ? rest[(rest.IndexOf('}') + 1)..] : rest).Trim();   // "value [timestamp]"
            if (double.TryParse(after.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture, out var v)) sum += v;
        }
        return sum;
    }
}
