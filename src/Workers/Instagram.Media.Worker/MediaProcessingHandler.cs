using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Storage;
using Instagram.Contracts;
using Instagram.Media.Processing;
using Instagram.Social.Data;
using Microsoft.Extensions.Options;

namespace Instagram.Media.Worker;

/// <summary>
/// Uploaded -> Queued -> Processing -> Ready | Failed | Flagged.
/// Idempotency/crash-safety:
///  * every derivative has a deterministic key (media id + variant), so reprocessing overwrites rather than duplicates;
///  * each completed step is checkpointed (media_processing_steps); after a crash the retry skips finished steps;
///  * the terminal state is written before the completion event; if publishing fails the redelivered message
///    sees the terminal state and simply re-publishes (no outbox needed for a pure consumer).
/// </summary>
public sealed class MediaProcessingHandler(
    MediaRepository media, IObjectStorage storage, IOptions<StorageOptions> storageOptions, IEventPublisher publisher,
    ImagePipeline images, VideoPipeline videos, IMalwareScanner scanner, IModerationProvider moderation,
    IOptions<MediaWorkerOptions> options, IOptions<VideoOptions> videoOptions, ILogger<MediaProcessingHandler> logger) : IEventHandler<MediaProcessingRequested>
{
    private static readonly Histogram<double> StepMs = Telemetry.Meter.CreateHistogram<double>("ig_media_step_ms", "ms");
    private static readonly Histogram<double> TotalMs = Telemetry.Meter.CreateHistogram<double>("ig_media_processing_ms", "ms");
    private static readonly Counter<long> Outcomes = Telemetry.Meter.CreateCounter<long>("ig_media_outcomes_total");
    private static readonly Counter<long> StepsSkipped = Telemetry.Meter.CreateCounter<long>("ig_media_steps_skipped_total");

    private StorageOptions S => storageOptions.Value;

    public async Task HandleAsync(MediaProcessingRequested evt, MessageContext ctx, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        // Creates the Queued row if the social service has not yet (IF NOT EXISTS, never overwrites).
        await media.CreateQueuedAsync(evt.MediaId, evt.OwnerId, evt.Kind, evt.ContentType, evt.SizeBytes, evt.Sha256);
        var current = await media.GetAsync(evt.MediaId);
        if (current is null) throw new InvalidOperationException("media row missing after create");
        switch (current.Status)
        {
            case MediaStatus.Ready when current.Variants.Count > 0:
                logger.LogInformation("Media {MediaId} already Ready; re-publishing completion (duplicate delivery)", evt.MediaId);
                await publisher.PublishAsync(new MediaProcessingCompleted(evt.MediaId, evt.OwnerId, evt.Kind, current.Variants, current.Width, current.Height, current.DurationMs), ct);
                return;
            case MediaStatus.Flagged:
            case MediaStatus.Deleted:
                logger.LogInformation("Media {MediaId} is {Status}; skipping", evt.MediaId, current.Status);
                return;
            case MediaStatus.Failed when current.FailureReason?.StartsWith("permanent:") == true:
                return;
        }

        await media.SetProcessingAsync(evt.MediaId, ctx.Attempt);
        var work = Path.Combine(options.Value.WorkDirectory, $"{evt.MediaId:N}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            var original = Path.Combine(work, "original");
            await Step("download", async () =>
            {
                await using var src = await storage.OpenReadAsync(S.QuarantineBucket, evt.QuarantineKey, ct);
                await using var dst = File.Create(original);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buf = new byte[81920];
                int n;
                long total = 0;
                while ((n = await src.ReadAsync(buf, ct)) > 0) { sha.AppendData(buf, 0, n); await dst.WriteAsync(buf.AsMemory(0, n), ct); total += n; }
                var hex = Convert.ToHexStringLower(sha.GetHashAndReset());
                // End-to-end integrity: the object we process is byte-identical to what the upload service verified.
                if (total != evt.SizeBytes || hex != evt.Sha256) throw new PermanentMediaException($"integrity mismatch (size {total}/{evt.SizeBytes})");
            });

            await Step("validate", async () =>
            {
                var head = new byte[64];
                await using var f = File.OpenRead(original);
                var n = await f.ReadAsync(head, ct);
                var detected = ContentSniffer.Detect(head.AsSpan(0, n));
                if (detected is null || detected.Kind != evt.Kind) throw new PermanentMediaException("content signature does not match media kind");
            });

            await Step("scan", async () =>
            {
                var result = await scanner.ScanAsync(original, ct);
                if (result.Verdict == ScanVerdict.Infected)
                {
                    await storage.DeleteAsync(S.QuarantineBucket, evt.QuarantineKey, ct);
                    throw new PermanentMediaException($"malware detected by {result.Engine}: {result.Signature}");
                }
                if (result.Verdict == ScanVerdict.Error) throw new InvalidOperationException($"scanner error: {result.Signature}"); // transient -> retry
            });

            var done = await media.GetStepsAsync(evt.MediaId);
            var output = evt.Kind == MediaKind.Image
                ? await ProcessImageAsync(evt, original, done, ct)
                : await ProcessVideoAsync(evt, original, work, done, ct);

            var thumbBytes = output.ThumbnailForModeration;
            var verdict = await moderation.ModerateAsync(thumbBytes, evt.FileName, ct);
            if (verdict.Action != ModerationAction.Allow)
            {
                await media.SetReadyAsync(evt.MediaId, output.Width, output.Height, output.DurationMs, output.Variants, "PendingReview");
                await media.SetFlaggedAsync(evt.MediaId, evt.OwnerId, verdict.Reason, verdict.Score);
                await publisher.PublishAsync(new MediaFlagged(evt.MediaId, evt.OwnerId, verdict.Provider, verdict.Reason, verdict.Score), ct);
                Outcomes.Add(1, new KeyValuePair<string, object?>("outcome", "flagged"));
                logger.LogWarning("Media {MediaId} flagged by {Provider}: {Reason}", evt.MediaId, verdict.Provider, verdict.Reason);
                return;
            }

            await media.SetReadyAsync(evt.MediaId, output.Width, output.Height, output.DurationMs, output.Variants, "Approved");
            await publisher.PublishAsync(new MediaProcessingCompleted(evt.MediaId, evt.OwnerId, evt.Kind, output.Variants, output.Width, output.Height, output.DurationMs), ct);
            Outcomes.Add(1, new KeyValuePair<string, object?>("outcome", "ready"));
            TotalMs.Record(Telemetry.ElapsedMs(started), new KeyValuePair<string, object?>("kind", evt.Kind.ToString()));
            logger.LogInformation("Media {MediaId} ready: {Count} variants in {Ms:F0} ms", evt.MediaId, output.Variants.Count, Telemetry.ElapsedMs(started));
        }
        catch (Exception ex) when (ex is PermanentMediaException or InvalidMediaException)
        {
            await media.SetFailedAsync(evt.MediaId, "permanent: " + ex.Message);
            await publisher.PublishAsync(new MediaProcessingFailed(evt.MediaId, evt.OwnerId, ex.Message, Permanent: true), ct);
            Outcomes.Add(1, new KeyValuePair<string, object?>("outcome", "failed"));
            logger.LogWarning("Media {MediaId} permanently failed: {Reason}", evt.MediaId, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ctx.Attempt > 4)
        {
            // Final attempt: record failure state before the message is dead-lettered.
            await media.SetFailedAsync(evt.MediaId, "transient (exhausted): " + ex.Message);
            await publisher.PublishAsync(new MediaProcessingFailed(evt.MediaId, evt.OwnerId, ex.Message, Permanent: false), ct);
            throw;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }

        async Task Step(string name, Func<Task> action)
        {
            var t = Stopwatch.GetTimestamp();
            using var activity = Telemetry.Source.StartActivity($"media.{name}");
            await action();
            StepMs.Record(Telemetry.ElapsedMs(t), new KeyValuePair<string, object?>("step", name));
        }
    }

    private sealed record ProcessOutput(int Width, int Height, int? DurationMs, List<MediaVariant> Variants, byte[] ThumbnailForModeration);

    private async Task<ProcessOutput> ProcessImageAsync(MediaProcessingRequested evt, string original, IReadOnlyDictionary<string, string> done, CancellationToken ct)
    {
        ImageInfo info;
        await using (var f = File.OpenRead(original)) info = images.Probe(f);
        var specs = images.VariantsFor(info.Width, info.Height).ToList();
        var variants = new List<MediaVariant>();
        byte[]? thumb = null;
        SkiaSharp.SKBitmap? bitmap = null;
        try
        {
            var i = 0;
            foreach (var spec in specs)
            {
                i++;
                var ext = spec.Format == "jpeg" ? "jpg" : "webp";
                var key = MediaUrls.VariantKey(evt.MediaId, spec.Name, ext);
                if (done.ContainsKey("variant:" + spec.Name) && await storage.HeadAsync(S.MediaBucket, key, ct) is { } existing)
                {
                    // Checkpointed in a previous (crashed) attempt: reuse, do not regenerate.
                    StepsSkipped.Add(1);
                    var meta = existing.Metadata;
                    variants.Add(new MediaVariant(spec.Name, key, ext == "jpg" ? "image/jpeg" : "image/webp",
                        int.TryParse(meta.GetValueOrDefault("width"), out var w) ? w : 0, int.TryParse(meta.GetValueOrDefault("height"), out var h) ? h : 0, existing.Size));
                    if (spec.Name == "thumb-jpg" || (thumb is null && spec.Name == "thumb"))
                    {
                        await using var s = await storage.OpenReadAsync(S.MediaBucket, key, ct);
                        using var ms = new MemoryStream(); await s.CopyToAsync(ms, ct); thumb = ms.ToArray();
                    }
                    continue;
                }
                if (bitmap is null) { await using var f = File.OpenRead(original); bitmap = images.DecodeUpright(f); }
                var t = Stopwatch.GetTimestamp();
                var encoded = images.Render(bitmap, spec);
                StepMs.Record(Telemetry.ElapsedMs(t), new KeyValuePair<string, object?>("step", "resize"));
                await PutVariantAsync(key, encoded.Bytes, encoded.ContentType, encoded.Width, encoded.Height, ct);
                await media.MarkStepAsync(evt.MediaId, "variant:" + spec.Name, key);
                variants.Add(new MediaVariant(spec.Name, key, encoded.ContentType, encoded.Width, encoded.Height, encoded.Bytes.Length));
                if (spec.Name == "thumb-jpg" || (thumb is null && spec.Name == "thumb")) thumb = encoded.Bytes;
                await media.SetProgressAsync(evt.MediaId, 10 + 80 * i / specs.Count);
                MaybeCrash(spec.Name);
            }
        }
        finally { bitmap?.Dispose(); }
        return new ProcessOutput(info.Width, info.Height, null, variants, thumb ?? []);
    }

    private async Task<ProcessOutput> ProcessVideoAsync(MediaProcessingRequested evt, string original, string work, IReadOnlyDictionary<string, string> done, CancellationToken ct)
    {
        var probe = await videos.ProbeAsync(original, ct);
        var variants = new List<MediaVariant>();

        // Poster frame -> image derivatives (thumbnail/poster in WebP + JPEG)
        var poster = await videos.PosterAsync(original, probe, work, ct);
        using (var posterStream = File.OpenRead(poster))
        using (var bmp = images.DecodeUpright(posterStream))
        {
            foreach (var spec in new[] { new ImageVariantSpec("poster", 720, "webp", 78), new ImageVariantSpec("thumb", 150, "webp", 70, true), new ImageVariantSpec("thumb-jpg", 150, "jpeg", 75, true) })
            {
                var enc = images.Render(bmp, spec);
                var key = MediaUrls.VariantKey(evt.MediaId, spec.Name, enc.Extension);
                await PutVariantAsync(key, enc.Bytes, enc.ContentType, enc.Width, enc.Height, ct);
                variants.Add(new MediaVariant(spec.Name, key, enc.ContentType, enc.Width, enc.Height, enc.Bytes.Length));
            }
        }
        MaybeCrash("thumb");

        var renditions = videos.RenditionsFor(probe).ToList();
        var hls = new List<(string, int, int, int)>();
        var n = 0;
        foreach (var r in renditions)
        {
            n++;
            var key = MediaUrls.VariantKey(evt.MediaId, r.Name, "mp4");
            VideoOutput output;
            if (done.ContainsKey("rendition:" + r.Name) && await storage.HeadAsync(S.MediaBucket, key, ct) is { } existing)
            {
                StepsSkipped.Add(1);
                var meta = existing.Metadata;
                output = new VideoOutput(r.Name, "", "video/mp4", int.TryParse(meta.GetValueOrDefault("width"), out var w) ? w : 0, int.TryParse(meta.GetValueOrDefault("height"), out var h) ? h : 0);
                variants.Add(new MediaVariant(r.Name, key, "video/mp4", output.Width, output.Height, existing.Size));
                if (videoOptions.Value.GenerateHls && done.ContainsKey("hls:" + r.Name)) hls.Add((r.Name, output.Width, output.Height, r.VideoKbps + r.AudioKbps));
                continue;
            }
            var baseProgress = 10 + 80 * (n - 1) / renditions.Count;
            var progress = new Progress<double>(p => _ = media.SetProgressAsync(evt.MediaId, baseProgress + (int)(80.0 / renditions.Count * p)));
            output = await videos.TranscodeAsync(original, probe, r, work, progress, ct);
            await using (var fs = File.OpenRead(output.LocalPath))
                await storage.PutAsync(S.MediaBucket, key, fs, "video/mp4", fs.Length, Meta(output.Width, output.Height), "public, max-age=31536000, immutable", ct);
            variants.Add(new MediaVariant(r.Name, key, "video/mp4", output.Width, output.Height, new FileInfo(output.LocalPath).Length));
            await media.MarkStepAsync(evt.MediaId, "rendition:" + r.Name, key);

            if (videoOptions.Value.GenerateHls)
            {
                var files = await videos.SegmentHlsAsync(output.LocalPath, r.Name, work, ct);
                foreach (var file in files)
                {
                    var name = Path.GetFileName(file);
                    var hlsKey = $"{MediaUrls.MediaPrefix(evt.MediaId)}hls/{r.Name}/{name}";
                    await using var fs = File.OpenRead(file);
                    await storage.PutAsync(S.MediaBucket, hlsKey, fs, name.EndsWith(".m3u8") ? "application/vnd.apple.mpegurl" : "video/mp2t", fs.Length, cacheControl: "public, max-age=31536000, immutable", ct: ct);
                }
                await media.MarkStepAsync(evt.MediaId, "hls:" + r.Name, r.Name);
                hls.Add((r.Name, output.Width, output.Height, r.VideoKbps + r.AudioKbps));
            }
            MaybeCrash(r.Name);
        }

        if (hls.Count > 0)
        {
            var master = System.Text.Encoding.UTF8.GetBytes(VideoPipeline.MasterPlaylist(hls));
            var key = $"{MediaUrls.MediaPrefix(evt.MediaId)}hls/master.m3u8";
            using var ms = new MemoryStream(master);
            await storage.PutAsync(S.MediaBucket, key, ms, "application/vnd.apple.mpegurl", master.Length, cacheControl: "public, max-age=31536000, immutable", ct: ct);
            variants.Add(new MediaVariant("hls", key, "application/vnd.apple.mpegurl", probe.Width, probe.Height, master.Length));
        }
        var thumbVariant = variants.First(v => v.Name == "thumb-jpg");
        await using var ts = await storage.OpenReadAsync(S.MediaBucket, thumbVariant.Key, ct);
        using var tms = new MemoryStream();
        await ts.CopyToAsync(tms, ct);
        return new ProcessOutput(probe.Width, probe.Height, probe.DurationMs, variants, tms.ToArray());
    }

    private async Task PutVariantAsync(string key, byte[] bytes, string contentType, int width, int height, CancellationToken ct)
    {
        using var ms = new MemoryStream(bytes, false);
        // Immutable, deterministic keys -> long CDN/browser cache lifetime is safe.
        await storage.PutAsync(S.MediaBucket, key, ms, contentType, bytes.Length, Meta(width, height), "public, max-age=31536000, immutable", ct);
    }

    private static Dictionary<string, string> Meta(int w, int h) => new() { ["width"] = w.ToString(), ["height"] = h.ToString() };

    private void MaybeCrash(string step)
    {
        if (string.Equals(options.Value.CrashAfterStep, step, StringComparison.OrdinalIgnoreCase)
            && !File.Exists(Path.Combine(options.Value.WorkDirectory, ".crashed-" + step)))
        {
            // Mark so the restarted process does not crash again (the marker lives on the worker's volume).
            File.WriteAllText(Path.Combine(options.Value.WorkDirectory, ".crashed-" + step), DateTimeOffset.UtcNow.ToString("O"));
            logger.LogCritical("FAULT INJECTION: crashing after step {Step}", step);
            Environment.FailFast($"fault injection after {step}");
        }
    }
}

public sealed class PermanentMediaException(string message) : Exception(message);
