using System.Buffers;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using Instagram.BuildingBlocks.Hosting;
using Instagram.BuildingBlocks.Outbox;
using Instagram.BuildingBlocks.Storage;
using Instagram.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Instagram.Upload.Api;

public sealed record InitiateRequest(string FileName, string ContentType, long TotalSize, string? Sha256, int? ChunkSize);
public sealed record InitiateResponse(Guid SessionId, Guid MediaId, int ChunkSize, int TotalChunks, DateTimeOffset ExpiresAt, int MaxParallelChunks);
public sealed record ChunkResponse(int ChunkNumber, bool Duplicate, int ReceivedChunks, int TotalChunks, long BytesReceived);
public sealed record StatusResponse(Guid SessionId, Guid MediaId, string Status, int TotalChunks, int ReceivedChunks, long BytesReceived, long TotalSize,
    IReadOnlyList<int[]> MissingRanges, DateTimeOffset ExpiresAt, string? FailureReason);
public sealed record CompleteResponse(Guid SessionId, Guid MediaId, string Status, string Sha256);

/// <summary>Outcome of an upload operation, mapped to HTTP status codes by the endpoints.</summary>
public sealed record Outcome<T>(int StatusCode, T? Value = default, string? Error = null, object? Details = null)
{
    public static Outcome<T> Ok(T v, int code = 200) => new(code, v);
    public static Outcome<T> Fail(int code, string error, object? details = null) => new(code, default, error, details);
}

public sealed class UploadService(UploadDb db, IObjectStorage storage, IOptions<StorageOptions> storageOptions, IOptions<UploadOptions> options, ILogger<UploadService> logger)
{
    private static readonly Counter<long> ChunksConfirmed = Telemetry.Meter.CreateCounter<long>("ig_upload_chunks_confirmed_total");
    private static readonly Counter<long> ChunksDuplicate = Telemetry.Meter.CreateCounter<long>("ig_upload_chunks_duplicate_total");
    private static readonly Counter<long> UploadsCompleted = Telemetry.Meter.CreateCounter<long>("ig_uploads_completed_total");
    private static readonly Counter<long> UploadsFailed = Telemetry.Meter.CreateCounter<long>("ig_uploads_failed_total");
    private static readonly Counter<long> UploadsResumed = Telemetry.Meter.CreateCounter<long>("ig_uploads_resumed_total");
    private static readonly Histogram<double> AssemblyMs = Telemetry.Meter.CreateHistogram<double>("ig_upload_assembly_ms", "ms");
    private static readonly Counter<long> BytesReceived = Telemetry.Meter.CreateCounter<long>("ig_upload_bytes_total", "By");

    private UploadOptions O => options.Value;
    private StorageOptions S => storageOptions.Value;

    public async Task<Outcome<InitiateResponse>> InitiateAsync(Guid owner, InitiateRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.FileName) || req.FileName.Length > 255) return Outcome<InitiateResponse>.Fail(400, "fileName required (max 255)");
        if (!ContentSniffer.Allowed.TryGetValue(req.ContentType ?? "", out var kind)) return Outcome<InitiateResponse>.Fail(415, $"content type '{req.ContentType}' not allowed");
        var max = kind == MediaKind.Image ? O.MaxImageBytes : O.MaxVideoBytes;
        if (req.TotalSize <= 0 || req.TotalSize > max) return Outcome<InitiateResponse>.Fail(413, $"totalSize must be 1..{max}");
        if (req.Sha256 is { } h && (h.Length != 64 || !h.All(Uri.IsHexDigit))) return Outcome<InitiateResponse>.Fail(400, "sha256 must be 64 hex chars");
        var chunkSize = Math.Clamp(req.ChunkSize ?? O.DefaultChunkSize, O.MinChunkSize, O.MaxChunkSize);
        var totalChunks = (int)((req.TotalSize + chunkSize - 1) / chunkSize);
        if (totalChunks > 100_000) return Outcome<InitiateResponse>.Fail(400, "too many chunks; increase chunkSize");

        // Abuse protection: cap concurrently open sessions per user.
        var active = await db.Sessions.CountAsync(s => s.OwnerId == owner && (s.Status == UploadStatus.Initiated || s.Status == UploadStatus.Uploading || s.Status == UploadStatus.Completing), ct);
        if (active >= O.MaxActiveSessionsPerUser) return Outcome<InitiateResponse>.Fail(429, "too many active upload sessions");

        var now = DateTimeOffset.UtcNow;
        var session = new UploadSession
        {
            Id = Guid.CreateVersion7(), OwnerId = owner, MediaId = Guid.CreateVersion7(), FileName = Path.GetFileName(req.FileName),
            ContentType = req.ContentType!.ToLowerInvariant(), Kind = kind, TotalSize = req.TotalSize, ChunkSize = chunkSize, TotalChunks = totalChunks,
            ExpectedSha256 = req.Sha256?.ToLowerInvariant(), Status = UploadStatus.Initiated, CreatedAt = now, UpdatedAt = now,
            ExpiresAt = now.AddHours(O.SessionTtlHours)
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Upload session {SessionId} initiated by {Owner}: {Size} bytes in {Chunks} chunks", session.Id, owner, req.TotalSize, totalChunks);
        return Outcome<InitiateResponse>.Ok(new InitiateResponse(session.Id, session.MediaId, chunkSize, totalChunks, session.ExpiresAt, O.MaxParallelChunksPerUser), 201);
    }

    /// <summary>
    /// Stores one chunk. Memory is bounded to one chunk (pooled buffer). The chunk object key includes
    /// its hash, so concurrent retries with different bytes cannot overwrite each other; the primary-key
    /// insert decides which one is recorded. A retry with identical bytes is acknowledged as a duplicate.
    /// </summary>
    public async Task<Outcome<ChunkResponse>> PutChunkAsync(Guid owner, Guid sessionId, int chunk, string? declaredSha, long? contentLength, Stream body, CancellationToken ct)
    {
        var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null || session.OwnerId != owner) return Outcome<ChunkResponse>.Fail(404, "upload session not found");
        if (session.Status is not (UploadStatus.Initiated or UploadStatus.Uploading))
            return session.Status == UploadStatus.Completed || session.Status == UploadStatus.Completing
                ? Outcome<ChunkResponse>.Fail(409, $"session is {session.Status}")
                : Outcome<ChunkResponse>.Fail(410, $"session is {session.Status}");
        if (session.ExpiresAt < DateTimeOffset.UtcNow) return Outcome<ChunkResponse>.Fail(410, "session expired");
        if (chunk < 0 || chunk >= session.TotalChunks) return Outcome<ChunkResponse>.Fail(400, $"chunkNumber must be 0..{session.TotalChunks - 1}");
        var expected = session.ExpectedChunkSize(chunk);
        if (contentLength is null) return Outcome<ChunkResponse>.Fail(411, "Content-Length required");
        if (contentLength != expected) return Outcome<ChunkResponse>.Fail(400, $"chunk {chunk} must be exactly {expected} bytes");
        if (declaredSha is null || declaredSha.Length != 64) return Outcome<ChunkResponse>.Fail(400, "X-Chunk-Sha256 header (hex) required");
        declaredSha = declaredSha.ToLowerInvariant();

        var existing = await db.Chunks.AsNoTracking().FirstOrDefaultAsync(c => c.SessionId == sessionId && c.ChunkNumber == chunk, ct);
        if (existing is not null)
        {
            // Drain the body so keep-alive connections stay healthy, then answer idempotently.
            await body.CopyToAsync(Stream.Null, ct);
            if (existing.Sha256 != declaredSha) return Outcome<ChunkResponse>.Fail(409, "chunk already received with different content");
            ChunksDuplicate.Add(1);
            return Outcome<ChunkResponse>.Ok(await ProgressAsync(session, chunk, true, ct));
        }

        var buffer = ArrayPool<byte>.Shared.Rent((int)expected);
        try
        {
            var read = 0;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (read < expected)
            {
                var n = await body.ReadAsync(buffer.AsMemory(read, (int)expected - read), ct);
                if (n == 0) break;
                read += n;
            }
            if (read != expected || await body.ReadAsync(new byte[1], ct) != 0)
                return Outcome<ChunkResponse>.Fail(400, "body length does not match Content-Length");
            hasher.AppendData(buffer, 0, read);
            var actual = Convert.ToHexStringLower(hasher.GetHashAndReset());
            if (actual != declaredSha) return Outcome<ChunkResponse>.Fail(422, "chunk checksum mismatch", new { expected = declaredSha, actual });

            if (chunk == 0)
            {
                var detected = ContentSniffer.Detect(buffer.AsSpan(0, Math.Min(read, 64)));
                if (detected is null || !ContentSniffer.IsConsistent(session.ContentType, detected))
                {
                    await MarkFailedAsync(sessionId, "content signature does not match declared type", ct);
                    return Outcome<ChunkResponse>.Fail(415, "file signature does not match declared content type");
                }
            }

            var key = $"{MediaUrls.TempPrefix(sessionId)}chunks/{chunk:D6}-{actual[..16]}";
            using (var ms = new MemoryStream(buffer, 0, read, writable: false))
                await storage.PutAsync(S.TempBucket, key, ms, "application/octet-stream", read, ct: ct);

            // Confirm only after the bytes are durable in object storage.
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO uploads.upload_chunks ("SessionId", "ChunkNumber", "Size", "Sha256", "ObjectKey", "ReceivedAt")
                VALUES ({sessionId}, {chunk}, {(long)read}, {actual}, {key}, {DateTimeOffset.UtcNow})
                ON CONFLICT DO NOTHING
                """, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE uploads.upload_sessions SET "Status" = 'Uploading', "UpdatedAt" = {DateTimeOffset.UtcNow},
                    "ExpiresAt" = GREATEST("ExpiresAt", {DateTimeOffset.UtcNow.AddHours(O.SessionTtlHours)})
                WHERE "Id" = {sessionId} AND "Status" IN ('Initiated','Uploading')
                """, ct);
            if (inserted == 0)
            {
                // Lost a race with a concurrent retry of the same chunk; the winner's content is authoritative.
                var winner = await db.Chunks.AsNoTracking().FirstAsync(c => c.SessionId == sessionId && c.ChunkNumber == chunk, ct);
                if (winner.ObjectKey != key) await storage.DeleteAsync(S.TempBucket, key, ct);
                if (winner.Sha256 != actual) return Outcome<ChunkResponse>.Fail(409, "chunk already received with different content");
                ChunksDuplicate.Add(1);
                return Outcome<ChunkResponse>.Ok(await ProgressAsync(session, chunk, true, ct));
            }
            ChunksConfirmed.Add(1);
            BytesReceived.Add(read);
            return Outcome<ChunkResponse>.Ok(await ProgressAsync(session, chunk, false, ct));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public async Task<Outcome<StatusResponse>> StatusAsync(Guid owner, Guid sessionId, CancellationToken ct)
    {
        var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null || session.OwnerId != owner) return Outcome<StatusResponse>.Fail(404, "upload session not found");
        var received = await db.Chunks.AsNoTracking().Where(c => c.SessionId == sessionId).Select(c => new { c.ChunkNumber, c.Size }).ToListAsync(ct);
        var set = received.Select(r => r.ChunkNumber).ToHashSet();
        if (received.Count > 0 && session.Status == UploadStatus.Uploading) UploadsResumed.Add(1); // status polls drive resume
        return Outcome<StatusResponse>.Ok(new StatusResponse(session.Id, session.MediaId, session.Status.ToString(), session.TotalChunks, received.Count,
            received.Sum(r => r.Size), session.TotalSize, MissingRanges(set, session.TotalChunks), session.ExpiresAt, session.FailureReason));
    }

    /// <summary>
    /// Idempotent, race-safe completion:
    ///  1. a conditional UPDATE claims the session (exactly one caller wins; stale claims can be re-taken);
    ///  2. chunks are streamed in order into a multipart object in the quarantine bucket, hashing the whole file;
    ///  3. the Completed state and the MediaProcessingRequested event commit in ONE transaction (outbox).
    /// A crash between 2 and 3 leaves the session Completing; re-completion overwrites the same deterministic key.
    /// </summary>
    public async Task<Outcome<CompleteResponse>> CompleteAsync(Guid owner, Guid sessionId, CancellationToken ct)
    {
        var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null || session.OwnerId != owner) return Outcome<CompleteResponse>.Fail(404, "upload session not found");
        if (session.Status == UploadStatus.Completed)
            return Outcome<CompleteResponse>.Ok(new CompleteResponse(session.Id, session.MediaId, "Completed", session.FinalSha256!));
        if (session.Status is UploadStatus.Cancelled or UploadStatus.Expired or UploadStatus.Failed)
            return Outcome<CompleteResponse>.Fail(410, $"session is {session.Status}");

        var chunks = await db.Chunks.AsNoTracking().Where(c => c.SessionId == sessionId).OrderBy(c => c.ChunkNumber).ToListAsync(ct);
        var missing = MissingRanges(chunks.Select(c => c.ChunkNumber).ToHashSet(), session.TotalChunks);
        if (missing.Count > 0) return Outcome<CompleteResponse>.Fail(409, "upload incomplete", new { missingRanges = missing });

        var now = DateTimeOffset.UtcNow;
        var stale = now.AddSeconds(-O.CompletionStaleSeconds);
        var claimed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE uploads.upload_sessions SET "Status" = 'Completing', "CompletionStartedAt" = {now}, "UpdatedAt" = {now}
            WHERE "Id" = {sessionId} AND ("Status" IN ('Initiated','Uploading') OR ("Status" = 'Completing' AND "CompletionStartedAt" < {stale}))
            """, ct);
        if (claimed == 0)
        {
            var current = await db.Sessions.AsNoTracking().FirstAsync(s => s.Id == sessionId, ct);
            return current.Status == UploadStatus.Completed
                ? Outcome<CompleteResponse>.Ok(new CompleteResponse(current.Id, current.MediaId, "Completed", current.FinalSha256!))
                : Outcome<CompleteResponse>.Fail(409, "completion already in progress", new { status = current.Status.ToString() });
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        string sha;
        var finalKey = MediaUrls.QuarantineKey(session.MediaId);
        try
        {
            sha = await AssembleAsync(session, chunks, finalKey, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Assembly failed for {SessionId}", sessionId);
            // Release the claim so the client can retry completion.
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE uploads.upload_sessions SET "Status" = 'Uploading' WHERE "Id" = {sessionId} AND "Status" = 'Completing'""", ct);
            UploadsFailed.Add(1, new KeyValuePair<string, object?>("reason", "assembly"));
            return Outcome<CompleteResponse>.Fail(503, "assembly failed; retry completion");
        }
        AssemblyMs.Record(Telemetry.ElapsedMs(started));

        if (session.ExpectedSha256 is { } expected && expected != sha)
        {
            await MarkFailedAsync(sessionId, "final checksum mismatch", ct);
            await storage.DeleteAsync(S.QuarantineBucket, finalKey, ct);
            UploadsFailed.Add(1, new KeyValuePair<string, object?>("reason", "checksum"));
            return Outcome<CompleteResponse>.Fail(422, "final file checksum mismatch", new { expected, actual = sha });
        }

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var tracked = await db.Sessions.FirstAsync(s => s.Id == sessionId, ct);
            tracked.Status = UploadStatus.Completed;
            tracked.CompletedAt = DateTimeOffset.UtcNow;
            tracked.UpdatedAt = DateTimeOffset.UtcNow;
            tracked.FinalSha256 = sha;
            tracked.FinalKey = finalKey;
            db.AddOutboxEvent(new UploadCompleted(session.Id, session.MediaId, owner, session.Kind, session.ContentType, session.TotalSize, sha), "upload-api");
            db.AddOutboxEvent(new MediaProcessingRequested(session.MediaId, owner, session.Kind, session.ContentType, finalKey, session.TotalSize, sha, session.FileName), "upload-api");
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        UploadsCompleted.Add(1, new KeyValuePair<string, object?>("kind", session.Kind.ToString()));
        logger.LogInformation("Upload {SessionId} completed: media {MediaId} sha256 {Sha}", sessionId, session.MediaId, sha);

        // Temp chunks are no longer needed; the expiry sweeper and bucket lifecycle are the backstop.
        try { await storage.DeletePrefixAsync(S.TempBucket, MediaUrls.TempPrefix(sessionId), ct); }
        catch (Exception ex) { logger.LogWarning(ex, "Temp cleanup deferred for {SessionId}", sessionId); }

        return Outcome<CompleteResponse>.Ok(new CompleteResponse(session.Id, session.MediaId, "Completed", sha), 202);
    }

    public async Task<Outcome<object>> CancelAsync(Guid owner, Guid sessionId, CancellationToken ct)
    {
        var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null || session.OwnerId != owner) return Outcome<object>.Fail(404, "upload session not found");
        if (session.Status is UploadStatus.Completed or UploadStatus.Completing) return Outcome<object>.Fail(409, $"session is {session.Status}");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE uploads.upload_sessions SET "Status" = 'Cancelled', "UpdatedAt" = {DateTimeOffset.UtcNow}
            WHERE "Id" = {sessionId} AND "Status" IN ('Initiated','Uploading','Failed')
            """, ct);
        await storage.DeletePrefixAsync(S.TempBucket, MediaUrls.TempPrefix(sessionId), ct);
        await db.Chunks.Where(c => c.SessionId == sessionId).ExecuteDeleteAsync(ct);
        return Outcome<object>.Ok(new { sessionId, status = "Cancelled" });
    }

    private async Task<string> AssembleAsync(UploadSession session, List<UploadChunk> chunks, string finalKey, CancellationToken ct)
    {
        var partSize = Math.Max(O.AssemblyPartSize, 5 * 1024 * 1024);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var uploadId = await storage.BeginMultipartAsync(S.QuarantineBucket, finalKey, session.ContentType, ct);
        var parts = new List<(int, string)>();
        var buffer = ArrayPool<byte>.Shared.Rent(partSize + O.MaxChunkSize);
        try
        {
            var filled = 0;
            foreach (var c in chunks)
            {
                await using var s = await storage.OpenReadAsync(S.TempBucket, c.ObjectKey, ct);
                int n;
                var chunkRead = 0;
                while ((n = await s.ReadAsync(buffer.AsMemory(filled, Math.Min(buffer.Length - filled, (int)c.Size - chunkRead)), ct)) > 0)
                {
                    hasher.AppendData(buffer, filled, n);
                    filled += n;
                    chunkRead += n;
                    if (chunkRead == c.Size) break;
                }
                if (chunkRead != c.Size) throw new InvalidDataException($"chunk {c.ChunkNumber} truncated in storage");
                if (filled >= partSize)
                {
                    using var ms = new MemoryStream(buffer, 0, filled, false);
                    parts.Add((parts.Count + 1, await storage.UploadPartAsync(S.QuarantineBucket, finalKey, uploadId, parts.Count + 1, ms, filled, ct)));
                    filled = 0;
                }
            }
            if (filled > 0 || parts.Count == 0)
            {
                using var ms = new MemoryStream(buffer, 0, filled, false);
                parts.Add((parts.Count + 1, await storage.UploadPartAsync(S.QuarantineBucket, finalKey, uploadId, parts.Count + 1, ms, filled, ct)));
            }
            await storage.CompleteMultipartAsync(S.QuarantineBucket, finalKey, uploadId, parts, ct);
            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }
        catch
        {
            await storage.AbortMultipartAsync(S.QuarantineBucket, finalKey, uploadId, CancellationToken.None);
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task<ChunkResponse> ProgressAsync(UploadSession session, int chunk, bool duplicate, CancellationToken ct)
    {
        var agg = await db.Chunks.AsNoTracking().Where(c => c.SessionId == session.Id).GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Bytes = g.Sum(c => c.Size) }).FirstOrDefaultAsync(ct);
        return new ChunkResponse(chunk, duplicate, agg?.Count ?? 0, session.TotalChunks, agg?.Bytes ?? 0);
    }

    private Task MarkFailedAsync(Guid sessionId, string reason, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE uploads.upload_sessions SET "Status" = 'Failed', "FailureReason" = {reason}, "UpdatedAt" = {DateTimeOffset.UtcNow} WHERE "Id" = {sessionId}""", ct);

    /// <summary>Compact [from, to] inclusive ranges of missing chunk numbers.</summary>
    public static IReadOnlyList<int[]> MissingRanges(IReadOnlySet<int> received, int total)
    {
        var ranges = new List<int[]>();
        var start = -1;
        for (var i = 0; i < total; i++)
        {
            if (!received.Contains(i)) { if (start < 0) start = i; }
            else if (start >= 0) { ranges.Add([start, i - 1]); start = -1; }
        }
        if (start >= 0) ranges.Add([start, total - 1]);
        return ranges;
    }

    public static bool IsTransient(Exception ex) => ex is NpgsqlException or TimeoutException;
}
