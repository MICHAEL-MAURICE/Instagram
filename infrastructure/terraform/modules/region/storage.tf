data "aws_caller_identity" "current" {}

resource "aws_kms_key" "this" {
  description             = "${var.name} encryption at rest (S3, Redis, MQ, RDS, EBS, Secrets)"
  deletion_window_in_days = 30
  enable_key_rotation     = true
}

# ---------------------------------------------------------------- buckets: temp (chunks), quarantine (unscanned originals), media (permanent)
resource "aws_s3_bucket" "temp" { bucket_prefix = "${var.name}-uploads-temp-" }
resource "aws_s3_bucket" "quarantine" { bucket_prefix = "${var.name}-quarantine-" }
resource "aws_s3_bucket" "media" { bucket_prefix = "${var.name}-media-" }

locals {
  buckets = { temp = aws_s3_bucket.temp.id, quarantine = aws_s3_bucket.quarantine.id, media = aws_s3_bucket.media.id }
}

resource "aws_s3_bucket_public_access_block" "all" {
  for_each                = local.buckets
  bucket                  = each.value
  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

resource "aws_s3_bucket_server_side_encryption_configuration" "all" {
  for_each = local.buckets
  bucket   = each.value
  rule {
    apply_server_side_encryption_by_default {
      sse_algorithm     = "aws:kms"
      kms_master_key_id = aws_kms_key.this.arn
    }
    bucket_key_enabled = true   # one KMS data key per bucket-key period: avoids per-object KMS calls at 1k+ uploads/s
  }
}

resource "aws_s3_bucket_ownership_controls" "all" {
  for_each = local.buckets
  bucket   = each.value
  rule { object_ownership = "BucketOwnerEnforced" }
}

resource "aws_s3_bucket_versioning" "media" {
  bucket = aws_s3_bucket.media.id
  versioning_configuration { status = "Enabled" }   # required by cross-region replication
}

resource "aws_s3_bucket_lifecycle_configuration" "temp" {
  bucket = aws_s3_bucket.temp.id
  rule {
    id     = "expire-incomplete-chunks"
    status = "Enabled"
    filter {}
    expiration { days = 2 }
    abort_incomplete_multipart_upload { days_after_initiation = 1 }
  }
}

resource "aws_s3_bucket_lifecycle_configuration" "quarantine" {
  bucket = aws_s3_bucket.quarantine.id
  rule {
    id     = "originals-to-ia-then-archive"
    status = "Enabled"
    filter { prefix = "originals/" }
    transition {
      days          = 30
      storage_class = "STANDARD_IA"
    }
    transition {
      days          = 180
      storage_class = "DEEP_ARCHIVE"
    }
  }
}

# Hot -> cold -> archive for derivatives. Popular old media is re-warmed by the CDN (origin reads from IA are
# instant; Glacier IR keeps millisecond access). Only originals go to Deep Archive (reprocessing source).
resource "aws_s3_bucket_lifecycle_configuration" "media" {
  bucket = aws_s3_bucket.media.id
  rule {
    id     = "derivatives-tiering"
    status = "Enabled"
    filter { prefix = "m/" }
    transition {
      days          = 30
      storage_class = "INTELLIGENT_TIERING"
    }
    transition {
      days          = 365
      storage_class = "GLACIER_IR"
    }
    noncurrent_version_expiration { noncurrent_days = 30 }
  }
}
