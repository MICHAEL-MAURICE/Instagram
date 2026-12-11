using System.Security.Cryptography;
using System.Text;

namespace Instagram.BuildingBlocks.Storage;

/// <summary>
/// Deterministic object keys and CDN URLs.
///  * Keys are a pure function of (mediaId, variant): retries overwrite the same object, so
///    reprocessing can never create duplicate derivatives.
///  * Public URLs are immutable (content for a key never changes) and so can be cached "forever"
///    at the CDN; the cache key is the path only (no cookies, no query string).
///  * Private media uses expiring signed URLs compatible with nginx secure_link
///    (md5 of "expires + uri + secret", base64url) — the CloudFront equivalent is signed URLs/cookies.
/// </summary>
public static class MediaUrls
{
    public static string TempChunkKey(Guid sessionId, int chunk) => $"sessions/{sessionId:N}/chunks/{chunk:D6}";
    public static string TempPrefix(Guid sessionId) => $"sessions/{sessionId:N}/";
    public static string QuarantineKey(Guid mediaId) => $"originals/{mediaId:N}";
    public static string VariantKey(Guid mediaId, string variant, string ext) => $"m/{Shard(mediaId)}/{mediaId:N}/{variant}.{ext}";
    public static string MediaPrefix(Guid mediaId) => $"m/{Shard(mediaId)}/{mediaId:N}/";

    /// <summary>Two hex chars of the id spread keys over prefixes (S3 partitions request rate by prefix).</summary>
    public static string Shard(Guid mediaId) => mediaId.ToString("N")[^2..];

    public static string PublicUrl(string cdnBase, string key) => $"{cdnBase.TrimEnd('/')}/{key}";

    public static string SignedUrl(string cdnBase, string key, string secret, TimeSpan validFor, DateTimeOffset? now = null)
    {
        var expires = (now ?? DateTimeOffset.UtcNow).Add(validFor).ToUnixTimeSeconds();
        var uri = "/p/" + key;
        var token = Sign(expires, uri, secret);
        return $"{cdnBase.TrimEnd('/')}{uri}?md5={token}&expires={expires}";
    }

    public static string Sign(long expires, string uri, string secret)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes($"{expires}{uri} {secret}"));
        return Convert.ToBase64String(hash).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
