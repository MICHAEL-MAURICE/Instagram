namespace Instagram.BuildingBlocks.Storage;

public sealed class StorageOptions
{
    /// <summary>S3 endpoint. MinIO locally; leave empty for AWS (region endpoints).</summary>
    public string ServiceUrl { get; set; } = "http://localhost:9000";
    public string Region { get; set; } = "us-east-1";
    public string AccessKey { get; set; } = "";
    public string SecretKey { get; set; } = "";
    public bool ForcePathStyle { get; set; } = true;

    /// <summary>Chunks of in-progress uploads. Lifecycle rule expires objects (backstop for the sweeper).</summary>
    public string TempBucket { get; set; } = "ig-uploads-temp";
    /// <summary>Assembled originals awaiting validation/scanning. Never publicly readable.</summary>
    public string QuarantineBucket { get; set; } = "ig-media-quarantine";
    /// <summary>Permanent derivatives + sanitised originals served through the CDN.</summary>
    public string MediaBucket { get; set; } = "ig-media";

    /// <summary>Optional secondary-region endpoint for replication / origin failover.</summary>
    public string? ReplicaServiceUrl { get; set; }
    public string? ReplicaAccessKey { get; set; }
    public string? ReplicaSecretKey { get; set; }

    /// <summary>Public base URL of the CDN in front of the media bucket.</summary>
    public string CdnBaseUrl { get; set; } = "http://localhost:8088";
    /// <summary>Secret shared with the CDN edge for signed private-media URLs (nginx secure_link / CloudFront signer).</summary>
    public string UrlSigningSecret { get; set; } = "";
    public int SignedUrlMinutes { get; set; } = 10;
    public int TempObjectExpiryDays { get; set; } = 2;
    /// <summary>Dev only: allow the in-network nginx CDN to read the media bucket anonymously (CloudFront uses OAC instead).</summary>
    public bool AnonymousCdnOriginRead { get; set; }
}
