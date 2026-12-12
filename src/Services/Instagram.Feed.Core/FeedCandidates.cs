namespace Instagram.Feed.Core;

public enum CandidateSource { Push, Pull, Celebrity, Self }

/// <summary>A post id plus where it came from. CreatedAt is derived from the timeuuid.</summary>
public sealed record FeedCandidate(Guid PostId, Guid AuthorId, DateTimeOffset CreatedAt, CandidateSource Source);

public static class FeedMerger
{
    /// <summary>
    /// Merge candidate streams newest-first, de-duplicating by post id (a post may legitimately be
    /// both pushed and pulled during a celebrity transition or a strategy change), and cut the
    /// chronological window. Push wins ties so diagnostics attribute the item to the cheaper path.
    /// </summary>
    public static IReadOnlyList<FeedCandidate> MergeWindow(IEnumerable<IEnumerable<FeedCandidate>> streams, int window, DateTimeOffset? before = null, Guid? beforeId = null)
    {
        var seen = new Dictionary<Guid, FeedCandidate>();
        foreach (var stream in streams)
        foreach (var c in stream)
        {
            // Strictly older than the cursor in the same (CreatedAt desc, PostId desc) order used for sorting.
            if (beforeId is { } b && before is { } bt && (c.CreatedAt > bt || (c.CreatedAt == bt && c.PostId.CompareTo(b) >= 0))) continue;
            if (!seen.TryGetValue(c.PostId, out var existing) || Priority(c.Source) < Priority(existing.Source))
                seen[c.PostId] = c;
        }
        return seen.Values
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.PostId)
            .Take(window)
            .ToList();
    }

    private static int Priority(CandidateSource s) => s switch
    {
        CandidateSource.Self => 0, CandidateSource.Push => 1, CandidateSource.Celebrity => 2, _ => 3
    };
}

/// <summary>Visibility decision for one candidate. Applied after cache reads, so stale caches cannot leak content.</summary>
public static class VisibilityRules
{
    public sealed record AuthorView(Guid AuthorId, bool IsPrivate);
    public sealed record PostView(Guid PostId, Guid AuthorId, string Status, bool MediaBlocked);

    public static string? RejectReason(Guid viewer, PostView post, AuthorView author, bool viewerFollowsAuthor, bool blocked)
    {
        if (post.Status != "Published") return "status:" + post.Status;
        if (post.MediaBlocked) return "moderated";
        if (post.AuthorId == viewer) return null;
        if (blocked) return "blocked";
        // Unfollowed authors' pushed rows linger until TTL; and private authors require an accepted follow.
        if (!viewerFollowsAuthor) return author.IsPrivate ? "private" : "not-following";
        return null;
    }
}
