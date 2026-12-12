using Instagram.Contracts;

namespace Instagram.BuildingBlocks.Storage;

/// <summary>
/// Magic-byte detection. The declared Content-Type is never trusted on its own: the first chunk is
/// sniffed at upload time and the media worker re-validates by fully decoding/probing the file.
/// </summary>
public static class ContentSniffer
{
    public sealed record Detected(string ContentType, MediaKind Kind, string Extension);

    public static readonly IReadOnlyDictionary<string, MediaKind> Allowed = new Dictionary<string, MediaKind>(StringComparer.OrdinalIgnoreCase)
    {
        ["image/jpeg"] = MediaKind.Image, ["image/png"] = MediaKind.Image, ["image/webp"] = MediaKind.Image, ["image/gif"] = MediaKind.Image,
        ["video/mp4"] = MediaKind.Video, ["video/quicktime"] = MediaKind.Video, ["video/webm"] = MediaKind.Video
    };

    public static Detected? Detect(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return new("image/jpeg", MediaKind.Image, "jpg");
        if (h.Length >= 8 && h[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return new("image/png", MediaKind.Image, "png");
        if (h.Length >= 12 && h[..4].SequenceEqual("RIFF"u8) && h.Slice(8, 4).SequenceEqual("WEBP"u8)) return new("image/webp", MediaKind.Image, "webp");
        if (h.Length >= 6 && (h[..6].SequenceEqual("GIF87a"u8) || h[..6].SequenceEqual("GIF89a"u8))) return new("image/gif", MediaKind.Image, "gif");
        if (h.Length >= 12 && h.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = h.Slice(8, 4);
            return brand.SequenceEqual("qt  "u8) ? new("video/quicktime", MediaKind.Video, "mov") : new("video/mp4", MediaKind.Video, "mp4");
        }
        if (h.Length >= 4 && h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3) return new("video/webm", MediaKind.Video, "webm");
        return null;
    }

    /// <summary>Declared and detected types must be the same media kind (a "PNG" that is really an executable is rejected).</summary>
    public static bool IsConsistent(string declared, Detected detected) =>
        Allowed.TryGetValue(declared, out var kind) && kind == detected.Kind;
}
