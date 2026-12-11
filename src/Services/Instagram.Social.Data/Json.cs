using System.Text.Json;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;

namespace Instagram.Social.Data;

internal static class Json
{
    public static string Serialize<T>(T v) => JsonSerializer.Serialize(v, EventSerializer.Options);
    public static T? Deserialize<T>(string? s) => string.IsNullOrEmpty(s) ? default : JsonSerializer.Deserialize<T>(s, EventSerializer.Options);
    public static IReadOnlyList<StoredMedia> Media(string? s) => Deserialize<List<StoredMedia>>(s) ?? [];
    public static IReadOnlyList<MediaVariant> Variants(string? s) => Deserialize<List<MediaVariant>>(s) ?? [];
}
