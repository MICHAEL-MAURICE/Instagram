using System.Buffers.Text;

namespace Instagram.Feed.Core;

/// <summary>
/// Opaque, stable cursor: "everything strictly older than post X". Because the feed is paged in
/// chronological windows (and ranking reorders only within a window), new posts arriving at the
/// top never shift later pages, and no item is returned twice or skipped.
/// Format: version byte + 16-byte timeuuid, base64url.
/// </summary>
public readonly record struct FeedCursor(Guid BeforePostId)
{
    private const byte Version = 1;

    public string Encode()
    {
        Span<byte> buf = stackalloc byte[17];
        buf[0] = Version;
        BeforePostId.TryWriteBytes(buf[1..]);
        return Base64Url.EncodeToString(buf);
    }

    public static bool TryDecode(string? value, out FeedCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64) return false;
        Span<byte> buf = stackalloc byte[24];
        // Untrusted client input: invalid characters must be a clean "bad cursor", never an exception (500).
        if (!Base64Url.IsValid(value)) return false;
        if (!Base64Url.TryDecodeFromChars(value, buf, out var n) || n != 17 || buf[0] != Version) return false;
        cursor = new FeedCursor(new Guid(buf.Slice(1, 16)));
        return true;
    }
}
