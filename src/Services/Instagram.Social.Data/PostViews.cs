using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Storage;
using Instagram.Contracts;
using Microsoft.Extensions.Options;

namespace Instagram.Social.Data;

/// <summary>
/// Builds media references for API responses. APIs never proxy media bytes: they return CDN URLs.
/// Public media -> immutable CDN URL (cache key = path). Private media -> short-lived signed URL
/// validated at the edge (nginx secure_link locally; CloudFront signed URLs in production).
/// </summary>
public sealed class MediaUrlBuilder(IOptions<StorageOptions> options)
{
    public MediaRefDto Build(StoredMedia m, bool privateMedia)
    {
        var o = options.Value;
        var urls = new Dictionary<string, string>();
        foreach (var v in m.Variants)
        {
            if (v.Name == "hls" && privateMedia) continue; // segment URLs would each need signing; private video uses MP4 renditions
            urls[v.Name] = privateMedia && !string.IsNullOrEmpty(o.UrlSigningSecret)
                ? MediaUrls.SignedUrl(o.CdnBaseUrl, v.Key, o.UrlSigningSecret, TimeSpan.FromMinutes(o.SignedUrlMinutes))
                : MediaUrls.PublicUrl(o.CdnBaseUrl, v.Key);
        }
        return new MediaRefDto(m.MediaId, m.Kind, m.Width, m.Height, m.DurationMs, urls);
    }

    public static StoredMedia FromRecord(MediaRecord r) => new(r.MediaId, r.Kind, r.Width, r.Height, r.DurationMs, r.Variants);
}

/// <summary>Hydrates posts into DTOs: author usernames (profile cache), counters (short-TTL cache), viewer likes.</summary>
public sealed class PostViewBuilder(UserRepository users, EngagementRepository engagement, MediaUrlBuilder urls, TieredCache cache)
{
    private static readonly CachePolicy ProfilePolicy = new() { L1Ttl = TimeSpan.FromSeconds(30), L2Ttl = TimeSpan.FromMinutes(10), NegativeTtl = TimeSpan.FromSeconds(10) };
    private static readonly CachePolicy CounterPolicy = new() { L1Ttl = TimeSpan.FromSeconds(2), L2Ttl = TimeSpan.FromSeconds(5) };

    public static string ProfileKey(Guid id) => $"profile:{id:N}";
    public static string CounterKey(Guid id) => $"postcounts:{id:N}";

    public Task<UserProfile?> GetProfileCachedAsync(Guid id, CancellationToken ct = default) =>
        cache.GetOrCreateAsync(ProfileKey(id), _ => users.GetAsync(id), ProfilePolicy, ct);

    public async Task<IReadOnlyList<PostDto>> BuildAsync(IReadOnlyList<Post> posts, Guid? viewer, CancellationToken ct = default)
    {
        if (posts.Count == 0) return [];
        var authorIds = posts.Select(p => p.AuthorId).Distinct().ToList();
        var profilesTask = Task.WhenAll(authorIds.Select(a => GetProfileCachedAsync(a, ct)));
        var countsTask = Task.WhenAll(posts.Select(p => cache.GetOrCreateAsync(CounterKey(p.PostId), async _ =>
        {
            var c = await engagement.GetCountsAsync([p.PostId]);
            return new CountsBox(c.TryGetValue(p.PostId, out var v) ? v.Likes : 0, c.TryGetValue(p.PostId, out var v2) ? v2.Comments : 0);
        }, CounterPolicy, ct)));
        var likedTask = viewer is { } v ? engagement.LikedByAsync(v, posts.Select(p => p.PostId)) : Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
        await Task.WhenAll(profilesTask, countsTask, likedTask);
        var profiles = profilesTask.Result.Where(p => p is not null).ToDictionary(p => p!.UserId, p => p!);
        var liked = likedTask.Result;
        return posts.Select((p, i) =>
        {
            var counts = countsTask.Result[i] ?? new CountsBox(0, 0);
            var isPrivate = profiles.TryGetValue(p.AuthorId, out var prof) ? prof.IsPrivate : p.AuthorPrivate;
            return new PostDto(p.PostId, p.AuthorId, prof?.Username ?? "unknown", p.Caption, p.CreatedAt,
                p.Media.Select(m => urls.Build(m, isPrivate)).ToList(), counts.Likes, counts.Comments, liked.Contains(p.PostId), p.Status);
        }).ToList();
    }

    public sealed record CountsBox(long Likes, long Comments);
}
