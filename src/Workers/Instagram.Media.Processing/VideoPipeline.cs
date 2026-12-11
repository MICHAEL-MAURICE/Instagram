using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Instagram.Media.Processing;

public sealed record VideoRendition(string Name, int Height, int VideoKbps, int AudioKbps);

public sealed class VideoOptions
{
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
    public List<VideoRendition> Renditions { get; set; } = [new("720p", 720, 2500, 128), new("480p", 480, 1200, 96), new("360p", 360, 700, 64)];
    public int MaxDurationSeconds { get; set; } = 600;
    public int Threads { get; set; } = 2;
    public string Preset { get; set; } = "veryfast";
    public int TimeoutSeconds { get; set; } = 900;
    public bool GenerateHls { get; set; } = true;
    public int HlsSegmentSeconds { get; set; } = 4;
}

public sealed record VideoProbe(int Width, int Height, int DurationMs, string VideoCodec, string? AudioCodec, bool HasAudio);

public sealed record VideoOutput(string Name, string LocalPath, string ContentType, int Width, int Height);

/// <summary>
/// Orchestrates FFmpeg as an external process. Hardening for untrusted input:
///  * -protocol_whitelist file,pipe: playlists/concat files cannot make the worker fetch URLs (SSRF);
///  * -map_metadata -1 / -map_chapters -1: GPS and device metadata are not copied;
///  * thread caps + wall-clock timeout + the container's CPU/memory limits bound resource use.
/// </summary>
public sealed class VideoPipeline(VideoOptions options)
{
    public async Task<VideoProbe> ProbeAsync(string input, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunAsync(options.FfprobePath,
            ["-v", "error", "-protocol_whitelist", "file,pipe", "-print_format", "json", "-show_format", "-show_streams", input], ct, TimeSpan.FromSeconds(60));
        if (code != 0) throw new InvalidMediaException("ffprobe rejected file: " + Truncate(stderr));
        using var doc = JsonDocument.Parse(stdout);
        var streams = doc.RootElement.GetProperty("streams").EnumerateArray().ToList();
        var video = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == "video");
        if (video.ValueKind == JsonValueKind.Undefined) throw new InvalidMediaException("no video stream");
        var audio = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == "audio");
        var durationStr = doc.RootElement.GetProperty("format").TryGetProperty("duration", out var d) ? d.GetString() : null;
        var duration = double.TryParse(durationStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) ? secs : 0;
        if (duration <= 0) throw new InvalidMediaException("unknown duration");
        if (duration > options.MaxDurationSeconds) throw new InvalidMediaException($"video longer than {options.MaxDurationSeconds}s");
        var w = video.GetProperty("width").GetInt32();
        var h = video.GetProperty("height").GetInt32();
        // Respect rotation metadata (phones record portrait as rotated landscape).
        if (video.TryGetProperty("side_data_list", out var sd) && sd.EnumerateArray().Any(x => x.TryGetProperty("rotation", out var r) && Math.Abs(r.GetInt32()) % 180 == 90))
            (w, h) = (h, w);
        return new VideoProbe(w, h, (int)(duration * 1000), video.GetProperty("codec_name").GetString() ?? "?",
            audio.ValueKind == JsonValueKind.Undefined ? null : audio.GetProperty("codec_name").GetString(), audio.ValueKind != JsonValueKind.Undefined);
    }

    public IEnumerable<VideoRendition> RenditionsFor(VideoProbe probe)
    {
        var shortEdge = Math.Min(probe.Width, probe.Height);
        var list = options.Renditions.Where(r => r.Height <= shortEdge).ToList();
        if (list.Count == 0) list.Add(options.Renditions.MinBy(r => r.Height)! with { Height = shortEdge - shortEdge % 2 });
        return list;
    }

    /// <summary>H.264/AAC MP4 with faststart (progressive playback) at the given short-edge size.</summary>
    public async Task<VideoOutput> TranscodeAsync(string input, VideoProbe probe, VideoRendition r, string workDir, IProgress<double>? progress, CancellationToken ct)
    {
        var output = Path.Combine(workDir, $"{r.Name}.mp4");
        var portrait = probe.Height > probe.Width;
        var scale = portrait ? $"scale={r.Height}:-2" : $"scale=-2:{r.Height}";
        var args = new List<string>
        {
            "-nostdin", "-y", "-v", "error", "-protocol_whitelist", "file,pipe", "-i", input,
            "-map", "0:v:0", "-map", "0:a:0?", "-map_metadata", "-1", "-map_chapters", "-1",
            "-vf", scale + ",format=yuv420p", "-c:v", "libx264", "-preset", options.Preset, "-profile:v", "main",
            "-b:v", $"{r.VideoKbps}k", "-maxrate", $"{r.VideoKbps * 3 / 2}k", "-bufsize", $"{r.VideoKbps * 2}k",
            "-g", "48", "-keyint_min", "48", "-sc_threshold", "0",
            "-c:a", "aac", "-b:a", $"{r.AudioKbps}k", "-ac", "2",
            "-threads", options.Threads.ToString(CultureInfo.InvariantCulture), "-movflags", "+faststart",
            "-progress", "pipe:1", output
        };
        var (code, _, stderr) = await RunAsync(options.FfmpegPath, args, ct, TimeSpan.FromSeconds(options.TimeoutSeconds), line =>
        {
            if (progress is not null && line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line[12..], out var us) && probe.DurationMs > 0)
                progress.Report(Math.Clamp(us / 1000.0 / probe.DurationMs, 0, 1));
        });
        if (code != 0) throw new InvalidMediaException($"transcode {r.Name} failed: {Truncate(stderr)}");
        var (w, h) = portrait ? (r.Height, (int)Math.Round(r.Height * (double)probe.Height / probe.Width / 2) * 2) : ((int)Math.Round(r.Height * (double)probe.Width / probe.Height / 2) * 2, r.Height);
        return new VideoOutput(r.Name, output, "video/mp4", w, h);
    }

    /// <summary>Remux (no re-encode) an MP4 rendition into an HLS VOD playlist with MPEG-TS segments.</summary>
    public async Task<IReadOnlyList<string>> SegmentHlsAsync(string mp4, string rendition, string workDir, CancellationToken ct)
    {
        var dir = Path.Combine(workDir, "hls", rendition);
        Directory.CreateDirectory(dir);
        var (code, _, stderr) = await RunAsync(options.FfmpegPath,
        [
            "-nostdin", "-y", "-v", "error", "-protocol_whitelist", "file,pipe", "-i", mp4, "-c", "copy", "-map", "0",
            "-f", "hls", "-hls_time", options.HlsSegmentSeconds.ToString(CultureInfo.InvariantCulture), "-hls_playlist_type", "vod",
            "-hls_segment_filename", Path.Combine(dir, "seg_%04d.ts"), Path.Combine(dir, "index.m3u8")
        ], ct, TimeSpan.FromSeconds(options.TimeoutSeconds));
        if (code != 0) throw new InvalidMediaException($"hls {rendition} failed: {Truncate(stderr)}");
        return Directory.GetFiles(dir).OrderBy(f => f, StringComparer.Ordinal).ToList();
    }

    public static string MasterPlaylist(IEnumerable<(string Name, int Width, int Height, int Kbps)> renditions)
    {
        var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
        foreach (var r in renditions.OrderByDescending(r => r.Kbps))
            sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-STREAM-INF:BANDWIDTH={r.Kbps * 1000},RESOLUTION={r.Width}x{r.Height}\n{r.Name}/index.m3u8\n");
        return sb.ToString();
    }

    /// <summary>Extract a poster frame (JPEG) at ~1s (or the first frame for very short clips).</summary>
    public async Task<string> PosterAsync(string input, VideoProbe probe, string workDir, CancellationToken ct)
    {
        var output = Path.Combine(workDir, "poster.jpg");
        var at = probe.DurationMs > 2000 ? "1" : "0";
        var (code, _, stderr) = await RunAsync(options.FfmpegPath,
            ["-nostdin", "-y", "-v", "error", "-protocol_whitelist", "file,pipe", "-ss", at, "-i", input, "-frames:v", "1", "-map_metadata", "-1", "-q:v", "3", output],
            ct, TimeSpan.FromSeconds(60));
        if (code != 0 || !File.Exists(output)) throw new InvalidMediaException($"poster extraction failed: {Truncate(stderr)}");
        return output;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct, TimeSpan timeout, Action<string>? onStdoutLine = null)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data is null) return; if (onStdoutLine is null) stdout.AppendLine(e.Data); else onStdoutLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null && stderr.Length < 16_384) stderr.AppendLine(e.Data); };
        if (!p.Start()) throw new InvalidOperationException($"could not start {exe}");
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already exited */ }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"{Path.GetFileName(exe)} exceeded {timeout.TotalSeconds}s");
        }
        return (p.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static string Truncate(string s) => s.Length > 400 ? s[..400] : s.Trim();
}
