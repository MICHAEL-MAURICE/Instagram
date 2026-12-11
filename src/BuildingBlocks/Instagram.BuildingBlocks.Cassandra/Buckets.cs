using System.IO.Hashing;
using Cassandra;

namespace Instagram.BuildingBlocks.Cassandra;

/// <summary>
/// Time- and hash-bucketing helpers. Bucket functions are pure and stable: changing them would
/// orphan data, so the sizes are constants (documented in the data-model doc), not configuration.
/// </summary>
public static class Buckets
{
    public const int PostsByAuthorDays = 30;
    public const int FeedDays = 7;
    public const int CommentDays = 30;
    public const int NotificationDays = 30;
    public const int MessageDays = 30;
    public const int LikeBuckets = 16;

    public static int Time(DateTimeOffset t, int days) => (int)(t.ToUnixTimeSeconds() / 86400 / days);
    public static int Time(Guid timeUuid, int days) => Time(TimeOf(timeUuid), days);

    public static DateTimeOffset TimeOf(Guid timeUuid) => ((TimeUuid)timeUuid).GetDate();

    /// <summary>Stable hash bucket of an id (xxHash3 of the 16 bytes).</summary>
    public static int Hash(Guid id, int buckets)
    {
        if (buckets <= 1) return 0;
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        return (int)(XxHash3.HashToUInt64(bytes) % (ulong)buckets);
    }

    public static Guid NewTimeUuid(DateTimeOffset? at = null) => TimeUuid.NewId(at ?? DateTimeOffset.UtcNow).ToGuid();

    /// <summary>Smallest timeuuid at an instant (for exclusive upper bounds in paging).</summary>
    public static Guid MinTimeUuid(DateTimeOffset at) => TimeUuid.Min(at).ToGuid();
    public static Guid MaxTimeUuid(DateTimeOffset at) => TimeUuid.Max(at).ToGuid();

    /// <summary>Compare two v1 timeuuids by embedded timestamp, then bytes (Cassandra clustering order).</summary>
    public static int CompareTimeUuid(Guid a, Guid b)
    {
        var c = TimeOf(a).CompareTo(TimeOf(b));
        return c != 0 ? c : ((TimeUuid)a).CompareTo((TimeUuid)b);
    }
}
