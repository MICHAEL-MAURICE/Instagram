using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Instagram.Media.Processing;

public enum ScanVerdict { Clean, Infected, Error }
public sealed record ScanResult(ScanVerdict Verdict, string Engine, string? Signature = null);

public interface IMalwareScanner
{
    string Name { get; }
    Task<ScanResult> ScanAsync(string filePath, CancellationToken ct);
}

/// <summary>
/// Production-grade path: streams the file to a ClamAV daemon using the clamd INSTREAM protocol
/// (zINSTREAM, 4-byte big-endian length-prefixed chunks, zero-length terminator).
/// </summary>
public sealed class ClamAvScanner(string host, int port) : IMalwareScanner
{
    public string Name => "clamav";

    public async Task<ScanResult> ScanAsync(string filePath, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, ct);
        await using var net = client.GetStream();
        await net.WriteAsync("zINSTREAM\0"u8.ToArray(), ct);
        await using var file = File.OpenRead(filePath);
        var buf = new byte[64 * 1024];
        var len = new byte[4];
        int n;
        while ((n = await file.ReadAsync(buf, ct)) > 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)n);
            await net.WriteAsync(len, ct);
            await net.WriteAsync(buf.AsMemory(0, n), ct);
        }
        BinaryPrimitives.WriteUInt32BigEndian(len, 0);
        await net.WriteAsync(len, ct);
        using var reader = new StreamReader(net, Encoding.ASCII);
        var reply = (await reader.ReadToEndAsync(ct)).TrimEnd('\0', '\n');
        if (reply.EndsWith("OK", StringComparison.Ordinal)) return new ScanResult(ScanVerdict.Clean, Name);
        if (reply.EndsWith("FOUND", StringComparison.Ordinal)) return new ScanResult(ScanVerdict.Infected, Name, reply.Replace("stream:", "").Replace("FOUND", "").Trim());
        return new ScanResult(ScanVerdict.Error, Name, reply);
    }
}

/// <summary>
/// LOCAL DEMONSTRATION SCANNER — NOT malware protection. Detects the EICAR test signature and a
/// few structural red flags in media files (embedded PE executables, script/HTML polyglots in the
/// header). It exists so the quarantine -> scan -> reject path can be exercised end-to-end without
/// a ClamAV signature download. Configure Media:ClamAv for real scanning.
/// </summary>
public sealed class DemoSignatureScanner : IMalwareScanner
{
    private static readonly byte[] Eicar = Encoding.ASCII.GetBytes(@"X5O!P%@AP[4\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!");
    private static readonly byte[][] HeaderRedFlags = [Encoding.ASCII.GetBytes("<script"), Encoding.ASCII.GetBytes("<?php"), Encoding.ASCII.GetBytes("<html")];
    public string Name => "demo-signature (not production)";

    public async Task<ScanResult> ScanAsync(string filePath, CancellationToken ct)
    {
        await using var f = File.OpenRead(filePath);
        var buf = new byte[1024 * 1024];
        var carry = Array.Empty<byte>();
        var first = true;
        int n;
        while ((n = await f.ReadAsync(buf, ct)) > 0)
        {
            var window = carry.Concat(buf.Take(n)).ToArray();
            if (window.AsSpan().IndexOf(Eicar) >= 0) return new ScanResult(ScanVerdict.Infected, Name, "EICAR-Test-Signature");
            if (first)
            {
                var head = window.AsSpan(0, Math.Min(window.Length, 4096));
                foreach (var flag in HeaderRedFlags)
                    if (IndexOfIgnoreCase(head, flag) >= 0) return new ScanResult(ScanVerdict.Infected, Name, "Polyglot-Script-Header");
                first = false;
            }
            // Check every "MZ" in the window (a decoy earlier in the file must not hide a real header).
            for (var from = 0; from < window.Length;)
            {
                var rel = window.AsSpan(from).IndexOf("MZ"u8);
                if (rel < 0) break;
                var mz = from + rel;
                if (mz + 0x40 < window.Length)
                {
                    var peOffset = BitConverter.ToInt32(window, mz + 0x3C);
                    if (peOffset > 0 && peOffset < 0x10000 && mz + peOffset + 4 <= window.Length && window.AsSpan(mz + peOffset, 4).SequenceEqual("PE\0\0"u8))
                        return new ScanResult(ScanVerdict.Infected, Name, "Embedded-PE-Executable");
                }
                from = mz + 2;
            }
            carry = window.Length > 128 ? window[^128..] : window;
        }
        return new ScanResult(ScanVerdict.Clean, Name);
    }

    private static int IndexOfIgnoreCase(ReadOnlySpan<byte> hay, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= hay.Length; i++)
        {
            var ok = true;
            for (var j = 0; j < needle.Length && ok; j++) ok = char.ToLowerInvariant((char)hay[i + j]) == (char)needle[j];
            if (ok) return i;
        }
        return -1;
    }
}

public enum ModerationAction { Allow, Review, Block }
public sealed record ModerationResult(ModerationAction Action, double Score, string Provider, string Reason);

/// <summary>Pluggable content moderation (e.g. AWS Rekognition DetectModerationLabels, Azure AI Content Safety).</summary>
public interface IModerationProvider
{
    string Name { get; }
    Task<ModerationResult> ModerateAsync(byte[] thumbnailJpegOrWebp, string fileName, CancellationToken ct);
}

/// <summary>
/// LOCAL DEMONSTRATION PROVIDER — NOT content moderation. Routes media to human review when the
/// file name contains a configured keyword, so the Flagged / PendingReview / Approved / Rejected
/// workflow can be demonstrated and tested. It never inspects pixels.
/// </summary>
public sealed class DemoKeywordModerationProvider(IReadOnlyList<string> reviewKeywords, IReadOnlyList<string> blockKeywords) : IModerationProvider
{
    public string Name => "demo-keyword (not production)";

    public Task<ModerationResult> ModerateAsync(byte[] thumbnail, string fileName, CancellationToken ct)
    {
        var name = fileName.ToLowerInvariant();
        if (blockKeywords.FirstOrDefault(k => name.Contains(k, StringComparison.Ordinal)) is { } b)
            return Task.FromResult(new ModerationResult(ModerationAction.Block, 0.99, Name, $"filename matched block keyword '{b}'"));
        if (reviewKeywords.FirstOrDefault(k => name.Contains(k, StringComparison.Ordinal)) is { } r)
            return Task.FromResult(new ModerationResult(ModerationAction.Review, 0.6, Name, $"filename matched review keyword '{r}'"));
        return Task.FromResult(new ModerationResult(ModerationAction.Allow, 0.0, Name, "no rule matched"));
    }
}
