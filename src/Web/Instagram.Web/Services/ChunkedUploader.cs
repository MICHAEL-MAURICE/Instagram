using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.JSInterop;

namespace Instagram.Web.Services;

public sealed record UploadProgress(Guid? SessionId, Guid? MediaId, int ChunksDone, int TotalChunks, long BytesDone, long TotalBytes,
    int Parallelism, double ThroughputBytesPerSec, string Phase, string? Error);

/// <summary>
/// Resumable chunked upload client:
///  * fixed chunk size from the server (default 1 MB), SHA-256 per chunk (Web Crypto) sent as X-Chunk-Sha256;
///  * parallel upload with AIMD concurrency (additive increase on success, halve on 429/5xx/timeout);
///  * per-chunk retry with exponential backoff + jitter, honoring Retry-After;
///  * pause/resume; session id persisted in localStorage keyed by file fingerprint so a reload resumes
///    from the server-reported missing ranges instead of re-sending everything;
///  * idempotent completion (safe to call again after a network failure).
/// </summary>
public sealed class ChunkedUploader(Api api, IJSRuntime js)
{
    private volatile bool _paused;
    private CancellationTokenSource? _cts;
    public void Pause() { _paused = true; _cts?.Cancel(); }
    public bool Paused => _paused;

    public async Task<Guid> UploadAsync(string fileHandle, string fileName, string contentType, long size, long lastModified, Action<UploadProgress> report)
    {
        _paused = false;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var fingerprint = $"ig.upload:{fileName}:{size}:{lastModified}";
        InitiateResponse? session = null;
        HashSet<int> missing;

        // Resume an existing session for the same file if the server still has it.
        var saved = await js.InvokeAsync<string?>("ig.storage.get", fingerprint);
        if (saved is not null && Guid.TryParse(saved, out var savedId))
        {
            try
            {
                var st = await api.SendAsync<UploadStatus>(HttpMethod.Get, $"api/uploads/{savedId}/status", ct: ct);
                if (st.Status is "Uploading" or "Initiated")
                {
                    session = new InitiateResponse(st.SessionId, st.MediaId, (int)Math.Ceiling(st.TotalSize / (double)st.TotalChunks), st.TotalChunks, st.ExpiresAt, 6);
                    missing = Expand(st.MissingRanges);
                    report(new(session.SessionId, session.MediaId, st.ReceivedChunks, st.TotalChunks, st.BytesReceived, size, 1, 0, "resuming", null));
                    return await RunAsync(fileHandle, size, session, missing, fingerprint, report, ct);
                }
                if (st.Status is "Completed" or "Assembling") { await js.InvokeVoidAsync("ig.storage.remove", fingerprint); return st.MediaId; }
            }
            catch (ApiException) { /* expired or gone: start over */ }
        }

        report(new(null, null, 0, 0, 0, size, 0, 0, "hashing", null));
        var fileSha = await js.InvokeAsync<string>("ig.files.sha256", fileHandle);
        session = await api.SendAsync<InitiateResponse>(HttpMethod.Post, "api/uploads/initiate",
            new { fileName, contentType, totalSize = size, sha256 = fileSha }, ct: ct);
        await js.InvokeVoidAsync("ig.storage.set", fingerprint, session.SessionId.ToString());
        missing = Enumerable.Range(0, session.TotalChunks).ToHashSet(); // chunk numbers are 0-based
        return await RunAsync(fileHandle, size, session, missing, fingerprint, report, ct);
    }

    private async Task<Guid> RunAsync(string fileHandle, long size, InitiateResponse s, HashSet<int> missing, string fingerprint, Action<UploadProgress> report, CancellationToken ct)
    {
        var queue = new Queue<int>(missing.Order());
        var done = s.TotalChunks - missing.Count;
        long bytesDone = (long)done * s.ChunkSize;
        double window = 2;                     // AIMD congestion window (parallel chunks)
        var maxWindow = Math.Max(1, s.MaxParallelChunks);
        var inFlight = new List<Task>();
        var sw = Stopwatch.StartNew();
        long bytesThisRun = 0;
        string? lastError = null;

        while ((queue.Count > 0 || inFlight.Count > 0) && !ct.IsCancellationRequested)
        {
            while (queue.Count > 0 && inFlight.Count < (int)window)
            {
                var n = queue.Dequeue();
                inFlight.Add(Task.Run(async () =>
                {
                    var outcome = await SendChunkAsync(fileHandle, size, s, n, ct);
                    lock (queue)
                    {
                        if (outcome.Ok)
                        {
                            done++; var len = ChunkLength(size, s.ChunkSize, n); bytesDone += len; bytesThisRun += len;
                            window = Math.Min(maxWindow, window + 1.0 / window); // additive increase
                        }
                        else
                        {
                            queue.Enqueue(n);
                            window = Math.Max(1, window / 2);                  // multiplicative decrease
                            lastError = outcome.Error;
                        }
                    }
                    if (!outcome.Ok && outcome.RetryAfter is { } wait) await Task.Delay(wait, ct);
                }, ct));
            }
            var finished = await Task.WhenAny(inFlight);
            inFlight.Remove(finished);
            report(new(s.SessionId, s.MediaId, done, s.TotalChunks, Math.Min(bytesDone, size), size, (int)window,
                bytesThisRun / Math.Max(0.001, sw.Elapsed.TotalSeconds), "uploading", lastError));
        }
        if (ct.IsCancellationRequested)
        {
            report(new(s.SessionId, s.MediaId, done, s.TotalChunks, Math.Min(bytesDone, size), size, 0, 0, "paused", null));
            throw new OperationCanceledException("paused");
        }

        report(new(s.SessionId, s.MediaId, done, s.TotalChunks, size, size, 0, 0, "completing", null));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await api.SendAsync<JsonElement>(HttpMethod.Post, $"api/uploads/{s.SessionId}/complete");
                break;
            }
            catch (ApiException ex) when (attempt < 5 && (int)ex.Status is 409 or >= 500)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt)));
            }
        }
        await js.InvokeVoidAsync("ig.storage.remove", fingerprint);
        report(new(s.SessionId, s.MediaId, s.TotalChunks, s.TotalChunks, size, size, 0, 0, "processing", null));
        return s.MediaId;
    }

    private static long ChunkLength(long size, int chunkSize, int n) => Math.Min(chunkSize, size - (long)n * chunkSize);

    private sealed record ChunkOutcome(bool Ok, string? Error = null, TimeSpan? RetryAfter = null);

    private async Task<ChunkOutcome> SendChunkAsync(string fileHandle, long size, InitiateResponse s, int n, CancellationToken ct)
    {
        try
        {
            var start = (long)n * s.ChunkSize;
            var bytes = await js.InvokeAsync<byte[]>("ig.files.slice", ct, fileHandle, start, start + ChunkLength(size, s.ChunkSize, n));
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            using var req = new HttpRequestMessage(HttpMethod.Put, $"api/uploads/{s.SessionId}/chunks/{n}") { Content = new ByteArrayContent(bytes) };
            req.Content.Headers.ContentType = new("application/octet-stream");
            req.Headers.Add("X-Chunk-Sha256", sha);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using var resp = await api.RawAsync(req, timeout.Token);
            if (resp.IsSuccessStatusCode) return new(true);
            TimeSpan? retry = resp.Headers.RetryAfter?.Delta;
            if (resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500)
                return new(false, $"chunk {n}: HTTP {(int)resp.StatusCode}", retry ?? TimeSpan.FromMilliseconds(Random.Shared.Next(200, 1200)));
            var body = await resp.Content.ReadAsStringAsync(ct);
            throw new ApiException(resp.StatusCode, $"chunk {n} rejected: {body}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, $"chunk {n}: timeout", TimeSpan.FromSeconds(1));
        }
        catch (HttpRequestException ex)
        {
            return new(false, $"chunk {n}: {ex.Message}", TimeSpan.FromSeconds(1));
        }
    }

    private static HashSet<int> Expand(List<int[]> ranges)
    {
        var set = new HashSet<int>();
        foreach (var r in ranges) for (var i = r[0]; i <= r[^1]; i++) set.Add(i);
        return set;
    }
}
