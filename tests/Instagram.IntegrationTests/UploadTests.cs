using System.Security.Cryptography;
using Instagram.BuildingBlocks.Storage;
using Instagram.Upload.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Instagram.IntegrationTests;

/// <summary>Resumable upload protocol against real PostgreSQL (session/chunk state) and an S3-compatible store.</summary>
[Collection("infra")]
public class UploadProtocolTests(Infrastructure infra) : IAsyncLifetime
{
    private static readonly SemaphoreSlim Init = new(1, 1);
    private static bool _ready;
    private const int Chunk = 256 * 1024; // minimum allowed chunk size keeps tests fast

    private UploadDb Db() => new(new DbContextOptionsBuilder<UploadDb>()
        .UseNpgsql(infra.Postgres.GetConnectionString(), o => o.MigrationsHistoryTable("__ef_migrations", "uploads")).Options);

    private UploadService Svc(UploadDb db) => new(db, infra.Services.GetRequiredService<IObjectStorage>(),
        infra.Services.GetRequiredService<IOptions<StorageOptions>>(), Options.Create(new UploadOptions()), NullLogger<UploadService>.Instance);

    public async Task InitializeAsync()
    {
        await Init.WaitAsync();
        try
        {
            if (_ready) return;
            await using var db = Db();
            await db.Database.MigrateAsync();
            var storage = infra.Services.GetRequiredService<IObjectStorage>();
            var so = infra.Services.GetRequiredService<IOptions<StorageOptions>>().Value;
            await storage.EnsureBucketAsync(so.TempBucket, 2);
            await storage.EnsureBucketAsync(so.QuarantineBucket);
            _ready = true;
        }
        finally { Init.Release(); }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static byte[] Payload(int size)
    {
        var b = new byte[size];
        Random.Shared.NextBytes(b);
        b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0; // JPEG magic so content sniffing passes
        return b;
    }

    private static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static ReadOnlyMemory<byte> Part(byte[] file, int n) => file.AsMemory(n * Chunk, Math.Min(Chunk, file.Length - n * Chunk));

    private async Task<(Guid Session, Guid Media, int Total)> Start(Guid owner, byte[] file)
    {
        await using var db = Db();
        var r = await Svc(db).InitiateAsync(owner, new InitiateRequest("photo.jpg", "image/jpeg", file.Length, Hex(file), Chunk), CancellationToken.None);
        Assert.Equal(201, r.StatusCode);
        return (r.Value!.SessionId, r.Value.MediaId, r.Value.TotalChunks);
    }

    private async Task<int> Put(Guid owner, Guid session, byte[] file, int n, string? shaOverride = null)
    {
        await using var db = Db();
        var part = Part(file, n);
        var r = await Svc(db).PutChunkAsync(owner, session, n, shaOverride ?? Hex(part.Span), part.Length, new MemoryStream(part.ToArray()), CancellationToken.None);
        return r.StatusCode;
    }

    private async Task<Outcome<StatusResponse>> Status(Guid owner, Guid session) { await using var db = Db(); return await Svc(db).StatusAsync(owner, session, CancellationToken.None); }
    private async Task<Outcome<CompleteResponse>> Complete(Guid owner, Guid session) { await using var db = Db(); return await Svc(db).CompleteAsync(owner, session, CancellationToken.None); }

    [Fact]
    public async Task OutOfOrderChunksAssembleIntoTheExactOriginal()
    {
        var owner = Guid.NewGuid(); var file = Payload(Chunk * 5 + 1234);
        var (s, media, total) = await Start(owner, file);
        foreach (var n in Enumerable.Range(0, total).OrderBy(_ => Random.Shared.Next())) Assert.Equal(200, await Put(owner, s, file, n));
        var done = await Complete(owner, s);
        Assert.Equal(202, done.StatusCode);
        Assert.Equal(Hex(file), done.Value!.Sha256);
        var storage = infra.Services.GetRequiredService<IObjectStorage>();
        await using var read = await storage.OpenReadAsync("ig-media-quarantine", MediaUrls.QuarantineKey(media), CancellationToken.None);
        var ms = new MemoryStream(); await read.CopyToAsync(ms);
        Assert.Equal(file, ms.ToArray());
    }

    [Fact]
    public async Task ResumeReportsOnlyMissingRangesAndNeverNeedsConfirmedChunksAgain()
    {
        var owner = Guid.NewGuid(); var file = Payload(Chunk * 10);
        var (s, _, total) = await Start(owner, file);
        foreach (var n in new[] { 0, 1, 2, 5, 6, 9 }) await Put(owner, s, file, n);
        var st = await Status(owner, s);
        Assert.Equal(new[] { new[] { 3, 4 }, new[] { 7, 8 } }, st.Value!.MissingRanges.Select(r => r.ToArray()).ToArray());
        Assert.Equal(6, st.Value.ReceivedChunks);
        foreach (var r in st.Value.MissingRanges) for (var n = r[0]; n <= r[1]; n++) await Put(owner, s, file, n);
        Assert.Equal(202, (await Complete(owner, s)).StatusCode);
    }

    [Fact]
    public async Task SameChunkRetriedConcurrentlyIsStoredOnce()
    {
        var owner = Guid.NewGuid(); var file = Payload(Chunk * 2);
        var (s, _, _) = await Start(owner, file);
        var codes = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Put(owner, s, file, 0)));
        Assert.All(codes, c => Assert.Equal(200, c)); // duplicates are acknowledged, not errors
        await using var db = Db();
        Assert.Equal(1, await db.Chunks.CountAsync(c => c.SessionId == s && c.ChunkNumber == 0));
        Assert.Equal(1, (await Status(owner, s)).Value!.ReceivedChunks);
    }

    [Fact]
    public async Task ConflictingBytesForAnAcceptedChunkAreRejected()
    {
        var owner = Guid.NewGuid(); var file = Payload(Chunk * 2);
        var (s, _, _) = await Start(owner, file);
        Assert.Equal(200, await Put(owner, s, file, 0));
        var other = Payload(Chunk * 2);
        Assert.Equal(409, await Put(owner, s, other, 0));
    }

    [Fact]
    public async Task CorruptedChunkFailsIntegrityCheck()
    {
        var owner = Guid.NewGuid(); var file = Payload(Chunk * 2);
        var (s, _, _) = await Start(owner, file);
        Assert.Equal(422, await Put(owner, s, file, 0, shaOverride: new string('0', 64)));
        Assert.Equal(0, (await Status(owner, s)).Value!.ReceivedChunks);
    }

    [Fact]
    public async Task CompletionWithMissingChunksIsRefusedWithTheMissingRanges()
    {
        var owner = Guid.NewGuid(); var file = Payload(Chunk * 4);
        var (s, _, _) = await Start(owner, file);
        await Put(owner, s, file, 0); await Put(owner, s, file, 3);
        var r = await Complete(owner, s);
        Assert.Equal(409, r.StatusCode);
        Assert.Contains("1", System.Text.Json.JsonSerializer.Serialize(r.Details));
    }

    [Fact]
    public async Task ConcurrentCompletionAssemblesOnceAndEmitsOneEvent()
    {
        var owner = Guid.NewGuid(); var file = Payload(Chunk * 6);
        var (s, media, total) = await Start(owner, file);
        for (var n = 0; n < total; n++) await Put(owner, s, file, n);
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Complete(owner, s)));
        Assert.Equal(1, results.Count(r => r.StatusCode == 202));
        Assert.All(results, r => Assert.Contains(r.StatusCode, new[] { 200, 202, 409 }));
        // A retry after the winner finished is idempotent.
        var again = await Complete(owner, s);
        Assert.Equal(200, again.StatusCode);
        Assert.Equal(media, again.Value!.MediaId);
        await using var db = Db();
        Assert.Equal(1, await db.OutboxMessages.CountAsync(m => m.Type == "upload.completed" && m.Envelope.Contains(s.ToString())));
    }

    [Fact]
    public async Task OtherUsersCannotSeeOrWriteASession()
    {
        var owner = Guid.NewGuid(); var attacker = Guid.NewGuid(); var file = Payload(Chunk);
        var (s, _, _) = await Start(owner, file);
        Assert.Equal(404, await Put(attacker, s, file, 0));
        Assert.Equal(404, (await Status(attacker, s)).StatusCode);
        Assert.Equal(404, (await Complete(attacker, s)).StatusCode);
        await using var db = Db();
        Assert.Equal(404, (await Svc(db).CancelAsync(attacker, s, CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task FinalChecksumMismatchFailsTheUpload()
    {
        var owner = Guid.NewGuid(); var file = Payload(Chunk * 2);
        await using var db = Db();
        var init = await Svc(db).InitiateAsync(owner, new InitiateRequest("x.jpg", "image/jpeg", file.Length, new string('a', 64), Chunk), CancellationToken.None);
        var s = init.Value!.SessionId;
        for (var n = 0; n < 2; n++) await Put(owner, s, file, n);
        Assert.Equal(422, (await Complete(owner, s)).StatusCode);
    }

    [Theory]
    [InlineData("image/svg+xml", 415)]
    [InlineData("application/x-msdownload", 415)]
    [InlineData("image/jpeg", 413)]
    public async Task InitiateRejectsDisallowedTypesAndSizes(string type, int expected)
    {
        await using var db = Db();
        var size = expected == 413 ? 60L * 1024 * 1024 : 1000;
        Assert.Equal(expected, (await Svc(db).InitiateAsync(Guid.NewGuid(), new InitiateRequest("a", type, size, null, null), CancellationToken.None)).StatusCode);
    }
}
