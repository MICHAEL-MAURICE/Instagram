using System.Security.Cryptography;
using System.Text;
using Amazon.CloudFront;
using Amazon.CloudFront.Model;

namespace Instagram.Maintenance.Worker;

public interface ICdnInvalidator
{
    string Name { get; }
    Task InvalidateAsync(IReadOnlyList<string> paths, CancellationToken ct);
}

/// <summary>
/// Local CDN (nginx proxy_cache) purge. nginx OSS has no purge API, but its cache layout is
/// deterministic: file = md5(cache key) stored under levels=1:2 -> {last char}/{2 chars before}/{md5}.
/// The cache key is the request URI, so deleting that file is an exact purge of one object.
/// </summary>
public sealed class NginxCacheInvalidator(string cacheDirectory, ILogger<NginxCacheInvalidator> logger) : ICdnInvalidator
{
    public string Name => "nginx-local";

    public static string CacheFilePath(string root, string uri)
    {
        var md5 = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(uri)));
        return Path.Combine(root, md5[^1..], md5[^3..^1], md5);
    }

    public Task InvalidateAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var removed = 0;
        foreach (var p in paths)
        {
            foreach (var uri in new[] { p, "private" + p }) // public and signed-private cache keys (see cdn.conf.template)
            {
                var file = CacheFilePath(cacheDirectory, uri);
                if (File.Exists(file)) { File.Delete(file); removed++; }
            }
        }
        logger.LogInformation("CDN purge (nginx): {Removed} cached objects removed for {Count} paths", removed, paths.Count);
        return Task.CompletedTask;
    }
}

/// <summary>Production invalidation through the CloudFront API (batched, wildcard per media prefix).</summary>
public sealed class CloudFrontInvalidator(IAmazonCloudFront client, string distributionId) : ICdnInvalidator
{
    public string Name => "cloudfront";

    public Task InvalidateAsync(IReadOnlyList<string> paths, CancellationToken ct) =>
        client.CreateInvalidationAsync(new CreateInvalidationRequest
        {
            DistributionId = distributionId,
            InvalidationBatch = new InvalidationBatch(new Paths { Items = paths.ToList(), Quantity = paths.Count }, Guid.NewGuid().ToString("N"))
        }, ct);
}
