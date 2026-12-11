namespace Instagram.Upload.Api;

public sealed class UploadOptions
{
    /// <summary>Demonstration default 1 MiB; clients may request 256 KiB - 16 MiB.</summary>
    public int DefaultChunkSize { get; set; } = 1024 * 1024;
    public int MinChunkSize { get; set; } = 256 * 1024;
    public int MaxChunkSize { get; set; } = 16 * 1024 * 1024;
    public long MaxImageBytes { get; set; } = 50L * 1024 * 1024;
    public long MaxVideoBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    public int SessionTtlHours { get; set; } = 24;
    public int MaxActiveSessionsPerUser { get; set; } = 10;
    /// <summary>Advertised to clients; also enforced per user by a concurrency limiter.</summary>
    public int MaxParallelChunksPerUser { get; set; } = 8;
    /// <summary>A Completing session older than this may be re-claimed (crashed completer).</summary>
    public int CompletionStaleSeconds { get; set; } = 120;
    /// <summary>Multipart part size for assembly (S3 minimum is 5 MiB except the last part).</summary>
    public int AssemblyPartSize { get; set; } = 8 * 1024 * 1024;
}
