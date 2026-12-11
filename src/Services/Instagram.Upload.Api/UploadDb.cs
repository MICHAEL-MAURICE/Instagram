using Instagram.BuildingBlocks.Outbox;
using Instagram.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Instagram.Upload.Api;

public enum UploadStatus { Initiated, Uploading, Completing, Completed, Cancelled, Expired, Failed }

public sealed class UploadSession
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid MediaId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public MediaKind Kind { get; set; }
    public long TotalSize { get; set; }
    public int ChunkSize { get; set; }
    public int TotalChunks { get; set; }
    public string? ExpectedSha256 { get; set; }
    public UploadStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? CompletionStartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? FinalSha256 { get; set; }
    public string? FinalKey { get; set; }
    public string? FailureReason { get; set; }
    public uint Version { get; set; }

    public long ExpectedChunkSize(int chunk) =>
        chunk < TotalChunks - 1 ? ChunkSize : TotalSize - (long)ChunkSize * (TotalChunks - 1);
}

public sealed class UploadChunk
{
    public Guid SessionId { get; set; }
    public int ChunkNumber { get; set; }
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public string ObjectKey { get; set; } = "";
    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>
/// Upload sessions live in PostgreSQL: they need strong consistency (ownership, exactly-one
/// completion via a conditional UPDATE, transactional outbox handoff) and they are short-lived,
/// so the volume (in-flight uploads, not all media) fits a relational primary partitioned by time.
/// </summary>
public sealed class UploadDb(DbContextOptions<UploadDb> options) : DbContext(options), IHasOutbox
{
    public DbSet<UploadSession> Sessions => Set<UploadSession>();
    public DbSet<UploadChunk> Chunks => Set<UploadChunk>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema("uploads");
        b.Entity<UploadSession>(e =>
        {
            e.ToTable("upload_sessions");
            e.HasKey(x => x.Id);
            e.Property(x => x.FileName).HasMaxLength(255);
            e.Property(x => x.ContentType).HasMaxLength(64);
            e.Property(x => x.ExpectedSha256).HasMaxLength(64);
            e.Property(x => x.FinalSha256).HasMaxLength(64);
            e.Property(x => x.FinalKey).HasMaxLength(256);
            e.Property(x => x.FailureReason).HasMaxLength(512);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(8);
            e.Property(x => x.Version).IsRowVersion(); // maps to PostgreSQL xmin
            e.HasIndex(x => new { x.OwnerId, x.Status });
            e.HasIndex(x => new { x.Status, x.ExpiresAt });
            e.HasIndex(x => x.MediaId).IsUnique();
        });
        b.Entity<UploadChunk>(e =>
        {
            e.ToTable("upload_chunks");
            e.HasKey(x => new { x.SessionId, x.ChunkNumber });
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.Property(x => x.ObjectKey).HasMaxLength(256);
        });
        b.ConfigureOutbox();
    }
}
