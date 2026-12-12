using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Instagram.LoadGenerator;

namespace Instagram.EndToEndTests;

[Collection("stack")]
public sealed class UploadScenarios(Stack stack)
{
    /// <summary>Content whose body stream fails after <paramref name="cutAfter"/> bytes: the TCP request is aborted mid-body,
    /// exactly what the server sees when a phone loses connectivity during a chunk.</summary>
    private sealed class InterruptedContent(ReadOnlyMemory<byte> data, int cutAfter) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync(data[..cutAfter]);
            await stream.FlushAsync();
            throw new IOException("simulated connection loss");
        }
        protected override bool TryComputeLength(out long length) { length = data.Length; return true; }
    }

    private static async Task<string> MakeVideoAsync(string dir, int targetMb)
    {
        var path = Path.Combine(dir, $"e2e-{targetMb}mb.mp4");
        if (File.Exists(path) && new FileInfo(path).Length >= targetMb * 1_000_000L) return path;
        Directory.CreateDirectory(dir);
        // Constant-bitrate H.264 (filler NALs) so the file really is ~targetMb: 60 s x 14 Mbit/s ~ 105 MB.
        var kbps = targetMb * 8 * 1024 / 60 + 200;
        await Sys.RunAsync("ffmpeg", $"-loglevel error -y -f lavfi -i testsrc2=size=1280x720:rate=30 -t 60 -c:v libx264 -preset ultrafast -pix_fmt yuv420p " +
            $"-b:v {kbps}k -minrate {kbps}k -maxrate {kbps}k -bufsize {kbps / 4}k -x264-params nal-hrd=cbr:force-cfr=1 {path}", 600_000);
        return path;
    }

    [SkippableFact(DisplayName = "S01+S02 100 MB video, connection interrupted 4x, resumed without retransmitting confirmed chunks")]
    public Task HundredMegabyteVideoWithInterruptions() => Scenario.RunAsync(stack, "S01-S02", "100 MB video upload with repeated interruptions; resume without retransmission", async s =>
    {
        var user = await stack.UserAsync("uploader");
        var file = await File.ReadAllBytesAsync(await MakeVideoAsync(Path.Combine(stack.Repo, "artifacts", "media"), 100));
        Assert.True(file.Length >= 100_000_000, $"generated video is only {file.Length} bytes");   // 100 MB (decimal)
        var sha = Convert.ToHexStringLower(SHA256.HashData(file));
        var (_, session) = await user.Api.InitiateAsync("big.mp4", "video/mp4", file.Length, sha);
        Assert.NotNull(session);
        var n = session!.TotalChunks;
        s.Measure("fileBytes", file.Length); s.Measure("chunkSize", session.ChunkSize); s.Measure("totalChunks", n);

        var interruptAt = new HashSet<int> { 7, n / 4, n / 2, 3 * n / 4 };
        var confirmed = new HashSet<int>();
        long bytesSent = 0, wastedBytes = 0;
        int interruptions = 0, resumes = 0, retransmittedConfirmed = 0;
        var todo = Enumerable.Range(0, n).ToList();
        while (todo.Count > 0)
        {
            var interrupted = false;
            foreach (var i in todo)
            {
                var slice = file.AsMemory(i * session.ChunkSize, (int)Math.Min(session.ChunkSize, file.Length - (long)i * session.ChunkSize));
                if (confirmed.Contains(i)) retransmittedConfirmed++;
                if (interruptAt.Remove(i))
                {
                    var req = user.Api.Request(HttpMethod.Put, $"api/uploads/{session.SessionId}/chunks/{i}", new InterruptedContent(slice, slice.Length / 2));
                    req.Content!.Headers.ContentType = new("application/octet-stream");
                    req.Headers.Add("X-Chunk-Sha256", Convert.ToHexStringLower(SHA256.HashData(slice.Span)));
                    await Assert.ThrowsAnyAsync<Exception>(() => user.Api.Http.SendAsync(req));
                    bytesSent += slice.Length / 2; wastedBytes += slice.Length / 2;
                    interruptions++; interrupted = true;
                    break;   // the "app" lost its connection: start over from the server's view of the session
                }
                using var r = await ApiClient.RetryAsync(() => user.Api.PutChunkAsync(session.SessionId, i, slice), default);
                bytesSent += slice.Length;
                confirmed.Add(i);
            }
            if (!interrupted) break;
            // Resume: the server is the source of truth for what was confirmed.
            resumes++;
            var status = (await user.Api.UploadStatusAsync(session.SessionId))!;
            var missing = MissingFrom(status);
            Assert.DoesNotContain(missing, m => confirmed.Contains(m));                 // nothing confirmed is reported missing
            Assert.Equal(confirmed.Count, status["receivedChunks"]!.GetValue<int>());    // the interrupted chunk was NOT recorded
            todo = missing;
        }
        Assert.Equal(0, retransmittedConfirmed);
        var final = (await user.Api.UploadStatusAsync(session.SessionId))!;
        Assert.Empty(MissingFrom(final));
        using (var c = await user.Api.CompleteAsync(session.SessionId)) Assert.Equal(HttpStatusCode.Accepted, c.StatusCode);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var media = await user.Api.WaitMediaAsync(session.MediaId, TimeSpan.FromMinutes(15));
        Assert.Equal("Ready", media["status"]!.GetValue<string>());
        var urls = media["urls"]!.AsObject().Select(kv => kv.Key).ToList();
        Assert.Contains(urls, u => u.Contains("hls", StringComparison.OrdinalIgnoreCase));
        s.Measure("interruptions", interruptions); s.Measure("resumes", resumes); s.Measure("confirmedChunksRetransmitted", retransmittedConfirmed);
        s.Measure("bytesSent", bytesSent); s.Measure("bytesWastedOnInterruptedChunks", wastedBytes);
        s.Measure("transferOverheadPct", Math.Round(100.0 * (bytesSent - file.Length) / file.Length, 2));
        s.Measure("processingSecondsAfterComplete", Math.Round(sw.Elapsed.TotalSeconds, 1));
        s.Measure("variants", urls);
        s.Measure("durationMs", media["durationMs"]?.GetValue<int?>());
    });

    internal static List<int> MissingFrom(JsonNode status) =>
        status["missingRanges"]!.AsArray().SelectMany(r => { var a = r!.AsArray(); return Enumerable.Range(a[0]!.GetValue<int>(), a[1]!.GetValue<int>() - a[0]!.GetValue<int>() + 1); }).ToList();

    [SkippableFact(DisplayName = "S03 same chunk retried concurrently (16 parallel PUTs)")]
    public Task ConcurrentDuplicateChunk() => Scenario.RunAsync(stack, "S03", "Retry the same chunk concurrently", async s =>
    {
        var user = await stack.UserAsync("uploader");
        // A real JPEG prefix: the first chunk's content signature is validated on arrival (random bytes -> 415).
        var file = stack.SampleImage().Concat(RandomNumberGenerator.GetBytes(3 * 1024 * 1024)).ToArray();
        var (_, session) = await user.Api.InitiateAsync("dup.jpg", "image/jpeg", file.Length, null);
        var slice = file.AsMemory(0, session!.ChunkSize);
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(async _ =>
        {
            using var r = await user.Api.PutChunkAsync(session.SessionId, 0, slice);
            var j = r.IsSuccessStatusCode ? await ApiClient.ReadJsonAsync(r) : null;
            return ((int)r.StatusCode, j?["duplicate"]?.GetValue<bool>());
        }));
        var status = (await user.Api.UploadStatusAsync(session.SessionId))!;
        s.Measure("statusCodes", results.GroupBy(r => r.Item1).ToDictionary(g => g.Key.ToString(), g => g.Count()));
        s.Measure("firstWrites", results.Count(r => r.Item2 == false));
        s.Measure("duplicateAcks", results.Count(r => r.Item2 == true));
        s.Measure("receivedChunksAfter", status["receivedChunks"]!.GetValue<int>());
        Assert.All(results, r => Assert.True(r.Item1 is 200 or 429, $"unexpected {r.Item1}"));
        Assert.Equal(1, status["receivedChunks"]!.GetValue<int>());
        Assert.Equal(session.ChunkSize, status["bytesReceived"]!.GetValue<long>());
        using var d = await user.Api.SendAsync(HttpMethod.Delete, $"api/uploads/{session.SessionId}");
    });

    [SkippableFact(DisplayName = "S04 complete with missing chunks is refused and reports the gaps")]
    public Task CompleteWithMissingChunks() => Scenario.RunAsync(stack, "S04", "Attempt to complete an upload with missing chunks", async s =>
    {
        var user = await stack.UserAsync("uploader");
        var file = stack.SampleImage().Concat(RandomNumberGenerator.GetBytes(2 * 1024 * 1024)).ToArray();
        var (_, session) = await user.Api.InitiateAsync("gaps.jpg", "image/jpeg", file.Length, null, chunkSize: 256 * 1024);
        foreach (var i in new[] { 0, 1, 4, 5 })
            using (await ApiClient.RetryAsync(() => user.Api.PutChunkAsync(session!.SessionId, i, file.AsMemory(i * session.ChunkSize, Math.Min(session.ChunkSize, file.Length - i * session.ChunkSize))), default)) { }
        using var c = await user.Api.CompleteAsync(session!.SessionId);
        var body = await c.Content.ReadAsStringAsync();
        s.Measure("completeStatus", (int)c.StatusCode); s.Measure("completeBody", body.Length > 400 ? body[..400] : body);
        Assert.Equal(HttpStatusCode.Conflict, c.StatusCode);
        var status = (await user.Api.UploadStatusAsync(session.SessionId))!;
        var missing = MissingFrom(status);
        s.Measure("missingChunks", missing);
        Assert.Equal(Enumerable.Range(0, session.TotalChunks).Except([0, 1, 4, 5]), missing);
        Assert.NotEqual("Completed", status["status"]!.GetValue<string>());
        using var d = await user.Api.SendAsync(HttpMethod.Delete, $"api/uploads/{session.SessionId}");
        s.Measure("cancelStatus", (int)d.StatusCode);
    });

    [SkippableFact(DisplayName = "S18 another user cannot read, write, complete or cancel an upload session")]
    public Task CrossUserSessionAccess() => Scenario.RunAsync(stack, "S18", "Attempt to access another user's upload session", async s =>
    {
        var owner = await stack.UserAsync("uploader");
        var attacker = await stack.UserAsync("mallory");
        var file = stack.SampleImage();
        var (_, session) = await owner.Api.InitiateAsync("mine.jpg", "image/jpeg", file.Length, null);
        var chunk = file.AsMemory(0, Math.Min(session!.ChunkSize, file.Length));
        var codes = new Dictionary<string, int>
        {
            ["status"] = (int)await HttpAssert.StatusAsync(attacker.Api.SendAsync(HttpMethod.Get, $"api/uploads/{session.SessionId}/status")),
            ["putChunk"] = (int)await HttpAssert.StatusAsync(attacker.Api.PutChunkAsync(session.SessionId, 0, chunk)),
            ["complete"] = (int)await HttpAssert.StatusAsync(attacker.Api.CompleteAsync(session.SessionId)),
            ["cancel"] = (int)await HttpAssert.StatusAsync(attacker.Api.SendAsync(HttpMethod.Delete, $"api/uploads/{session.SessionId}")),
            ["anonymousStatus"] = (int)await HttpAssert.StatusAsync(stack.Http.GetAsync($"api/uploads/{session.SessionId}/status")),
            ["mediaStatus"] = (int)await HttpAssert.StatusAsync(attacker.Api.SendAsync(HttpMethod.Get, $"api/media/{session.MediaId}"))
        };
        s.Measure("attackerStatusCodes", codes);
        Assert.All(codes.Where(kv => kv.Key != "anonymousStatus"), kv => Assert.Equal(404, kv.Value));   // 404, not 403: existence is not revealed
        Assert.Equal(401, codes["anonymousStatus"]);
        var status = (await owner.Api.UploadStatusAsync(session.SessionId))!;
        Assert.Equal(0, status["receivedChunks"]!.GetValue<int>());   // attacker's chunk was not stored
        // The owner can still finish the upload normally.
        foreach (var i in Enumerable.Range(0, session.TotalChunks))
            using (await ApiClient.RetryAsync(() => owner.Api.PutChunkAsync(session.SessionId, i, file.AsMemory(i * session.ChunkSize, Math.Min(session.ChunkSize, file.Length - i * session.ChunkSize))), default)) { }
        using var c = await owner.Api.CompleteAsync(session.SessionId);
        Assert.Equal(HttpStatusCode.Accepted, c.StatusCode);
    });
}
