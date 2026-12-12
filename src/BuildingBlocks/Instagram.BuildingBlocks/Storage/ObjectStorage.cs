using System.Diagnostics;
using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Instagram.BuildingBlocks.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Instagram.BuildingBlocks.Storage;

/// <summary>Thin S3 abstraction used for MinIO locally and Amazon S3 in production.</summary>
public interface IObjectStorage
{
    Task PutAsync(string bucket, string key, Stream content, string contentType, long? length = null, IDictionary<string, string>? metadata = null, string? cacheControl = null, CancellationToken ct = default);
    Task<Stream> OpenReadAsync(string bucket, string key, CancellationToken ct = default);
    Task<ObjectInfo?> HeadAsync(string bucket, string key, CancellationToken ct = default);
    Task DeleteAsync(string bucket, string key, CancellationToken ct = default);
    Task<int> DeletePrefixAsync(string bucket, string prefix, CancellationToken ct = default);
    IAsyncEnumerable<ObjectInfo> ListAsync(string bucket, string prefix, CancellationToken ct = default);
    Task<string> BeginMultipartAsync(string bucket, string key, string contentType, CancellationToken ct = default);
    Task<string> UploadPartAsync(string bucket, string key, string uploadId, int partNumber, Stream content, long length, CancellationToken ct = default);
    Task CompleteMultipartAsync(string bucket, string key, string uploadId, IReadOnlyList<(int PartNumber, string ETag)> parts, CancellationToken ct = default);
    Task AbortMultipartAsync(string bucket, string key, string uploadId, CancellationToken ct = default);
    Task EnsureBucketAsync(string bucket, int? expireDays = null, CancellationToken ct = default);
    string PresignGet(string bucket, string key, TimeSpan validFor);
    /// <summary>Dev/CDN-simulation only: lets the in-network CDN (nginx) read the bucket anonymously.
    /// In AWS the bucket stays private and CloudFront reads it with Origin Access Control.</summary>
    Task AllowAnonymousReadAsync(string bucket, CancellationToken ct = default);
}

public sealed record ObjectInfo(string Key, long Size, string? ETag, DateTime? LastModified, IReadOnlyDictionary<string, string> Metadata);

public sealed class S3ObjectStorage : IObjectStorage, IDisposable
{
    private readonly AmazonS3Client _s3;
    private readonly ILogger<S3ObjectStorage> _logger;
    // Over TLS the body is protected by the transport and payload signing can be skipped (no hashing pass);
    // over plain HTTP (local object stores) use streaming SigV4 chunk signing, which also works for
    // non-seekable streams without buffering the body.
    private readonly bool _tls;

    public S3ObjectStorage(IOptions<StorageOptions> options, ILogger<S3ObjectStorage> logger)
        : this(options.Value.ServiceUrl, options.Value.AccessKey, options.Value.SecretKey, options.Value, logger) { }

    public S3ObjectStorage(string serviceUrl, string accessKey, string secretKey, StorageOptions o, ILogger<S3ObjectStorage> logger)
    {
        _logger = logger;
        var cfg = new AmazonS3Config
        {
            ForcePathStyle = o.ForcePathStyle,
            AuthenticationRegion = o.Region,
            Timeout = TimeSpan.FromSeconds(60),
            MaxErrorRetry = 3,
            RetryMode = RequestRetryMode.Adaptive,
            // MinIO and other S3-compatible stores do not all support the SDK's default trailing checksums.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        };
        _tls = string.IsNullOrWhiteSpace(serviceUrl) || serviceUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(serviceUrl)) cfg.ServiceURL = serviceUrl;
        else cfg.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(o.Region);
        _s3 = string.IsNullOrEmpty(accessKey)
            ? new AmazonS3Client(cfg)
            : new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), cfg);
    }

    public async Task PutAsync(string bucket, string key, Stream content, string contentType, long? length = null, IDictionary<string, string>? metadata = null, string? cacheControl = null, CancellationToken ct = default)
    {
        var t = Stopwatch.GetTimestamp();
        var req = new PutObjectRequest
        {
            BucketName = bucket, Key = key, InputStream = content, ContentType = contentType,
            AutoCloseStream = false, UseChunkEncoding = !_tls, DisablePayloadSigning = _tls
        };
        if (length is not null) req.Headers.ContentLength = length.Value;
        if (cacheControl is not null) req.Headers.CacheControl = cacheControl;
        if (metadata is not null) foreach (var (k, v) in metadata) req.Metadata[k] = v;
        await _s3.PutObjectAsync(req, ct);
        Record("put", t, length ?? 0);
    }

    public async Task<Stream> OpenReadAsync(string bucket, string key, CancellationToken ct = default)
    {
        var t = Stopwatch.GetTimestamp();
        var resp = await _s3.GetObjectAsync(bucket, key, ct);
        Record("get", t, resp.ContentLength);
        return resp.ResponseStream;
    }

    public async Task<ObjectInfo?> HeadAsync(string bucket, string key, CancellationToken ct = default)
    {
        try
        {
            var m = await _s3.GetObjectMetadataAsync(bucket, key, ct);
            var meta = m.Metadata.Keys.ToDictionary(k => k.Replace("x-amz-meta-", ""), k => m.Metadata[k]);
            return new ObjectInfo(key, m.ContentLength, m.ETag, m.LastModified, meta);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public async Task DeleteAsync(string bucket, string key, CancellationToken ct = default)
    {
        try { await _s3.DeleteObjectAsync(bucket, key, ct); }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
    }

    public async Task<int> DeletePrefixAsync(string bucket, string prefix, CancellationToken ct = default)
    {
        var keys = new List<string>();
        await foreach (var o in ListAsync(bucket, prefix, ct)) keys.Add(o.Key);
        foreach (var chunk in keys.Chunk(1000))
        {
            await _s3.DeleteObjectsAsync(new DeleteObjectsRequest
            {
                BucketName = bucket,
                Objects = chunk.Select(k => new KeyVersion { Key = k }).ToList(),
                Quiet = true
            }, ct);
        }
        return keys.Count;
    }

    public async IAsyncEnumerable<ObjectInfo> ListAsync(string bucket, string prefix, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        string? token = null;
        do
        {
            var resp = await _s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, Prefix = prefix, ContinuationToken = token, MaxKeys = 1000 }, ct);
            foreach (var o in resp.S3Objects ?? [])
                yield return new ObjectInfo(o.Key, o.Size ?? 0, o.ETag, o.LastModified, new Dictionary<string, string>());
            token = resp.IsTruncated == true ? resp.NextContinuationToken : null;
        } while (token is not null);
    }

    public async Task<string> BeginMultipartAsync(string bucket, string key, string contentType, CancellationToken ct = default) =>
        (await _s3.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = bucket, Key = key, ContentType = contentType }, ct)).UploadId;

    public async Task<string> UploadPartAsync(string bucket, string key, string uploadId, int partNumber, Stream content, long length, CancellationToken ct = default)
    {
        var t = Stopwatch.GetTimestamp();
        var resp = await _s3.UploadPartAsync(new UploadPartRequest
        {
            BucketName = bucket, Key = key, UploadId = uploadId, PartNumber = partNumber,
            InputStream = content, PartSize = length, UseChunkEncoding = !_tls, DisablePayloadSigning = _tls
        }, ct);
        Record("upload_part", t, length);
        return resp.ETag;
    }

    public Task CompleteMultipartAsync(string bucket, string key, string uploadId, IReadOnlyList<(int PartNumber, string ETag)> parts, CancellationToken ct = default) =>
        _s3.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
        {
            BucketName = bucket, Key = key, UploadId = uploadId,
            PartETags = parts.Select(p => new PartETag(p.PartNumber, p.ETag)).ToList()
        }, ct);

    public async Task AbortMultipartAsync(string bucket, string key, string uploadId, CancellationToken ct = default)
    {
        try { await _s3.AbortMultipartUploadAsync(bucket, key, uploadId, ct); }
        catch (AmazonS3Exception ex) { _logger.LogDebug(ex, "Abort multipart failed"); }
    }

    public async Task EnsureBucketAsync(string bucket, int? expireDays = null, CancellationToken ct = default)
    {
        try { await _s3.PutBucketAsync(new PutBucketRequest { BucketName = bucket }, ct); }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists") { }
        if (expireDays is { } days)
        {
            // Lifecycle backstop: incomplete uploads/chunks can never accumulate indefinitely.
            // Not every S3-compatible store implements lifecycle; the upload sweeper remains the primary mechanism.
            try
            {
            await _s3.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest
            {
                BucketName = bucket,
                Configuration = new LifecycleConfiguration
                {
                    Rules =
                    [
                        new LifecycleRule
                        {
                            Id = "expire-temp", Status = LifecycleRuleStatus.Enabled,
                            Filter = new LifecycleFilter { LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = "" } },
                            Expiration = new LifecycleRuleExpiration { Days = days },
                            AbortIncompleteMultipartUpload = new LifecycleRuleAbortIncompleteMultipartUpload { DaysAfterInitiation = 1 }
                        }
                    ]
                }
            }, ct);
            }
            catch (AmazonS3Exception ex)
            {
                _logger.LogWarning("Bucket {Bucket}: lifecycle rule not applied ({Code}); relying on sweeper", bucket, ex.ErrorCode);
            }
        }
    }

    public Task AllowAnonymousReadAsync(string bucket, CancellationToken ct = default) =>
        _s3.PutBucketPolicyAsync(new PutBucketPolicyRequest
        {
            BucketName = bucket,
            Policy = $$"""{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":{"AWS":["*"]},"Action":["s3:GetObject"],"Resource":["arn:aws:s3:::{{bucket}}/*"]}]}"""
        }, ct);

    public string PresignGet(string bucket, string key, TimeSpan validFor) =>
        _s3.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = bucket, Key = key, Expires = DateTime.UtcNow.Add(validFor), Verb = HttpVerb.GET });

    private static void Record(string op, long start, long bytes)
    {
        Telemetry.StorageOpMs.Record(Telemetry.ElapsedMs(start), new KeyValuePair<string, object?>("op", op));
        if (bytes > 0) Telemetry.StorageBytes.Add(bytes, new KeyValuePair<string, object?>("op", op));
    }

    public void Dispose() => _s3.Dispose();
}
