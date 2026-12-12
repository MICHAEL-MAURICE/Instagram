terraform {
  required_providers {
    aws = { source = "hashicorp/aws", version = ">= 6.0, < 7.0" }
  }
}

variable "name" { type = string }
variable "media_domain_name" { type = string }
variable "certificate_arn" { type = string }
variable "primary_bucket_domain" { type = string }
variable "secondary_bucket_domain" { type = string }

resource "aws_cloudfront_origin_access_control" "s3" {
  name                              = "${var.name}-media"
  origin_access_control_origin_type = "s3"
  signing_behavior                  = "always"
  signing_protocol                  = "sigv4"
}

# Cache key = path only: variant keys are content-addressed and immutable, so query strings, cookies and
# headers never belong in the key (higher hit ratio, no cache-busting by clients).
resource "aws_cloudfront_cache_policy" "media" {
  name        = "${var.name}-media-immutable"
  min_ttl     = 86400
  default_ttl = 31536000
  max_ttl     = 31536000
  parameters_in_cache_key_and_forwarded_to_origin {
    enable_accept_encoding_brotli = false
    enable_accept_encoding_gzip   = false
    cookies_config { cookie_behavior = "none" }
    headers_config { header_behavior = "none" }
    query_strings_config { query_string_behavior = "none" }
  }
}

# Private media: signed URLs (CloudFront key group) instead of nginx secure_link used locally.
resource "aws_cloudfront_public_key" "signer" {
  name        = "${var.name}-url-signer"
  comment     = "Public half of the URL-signing key pair; the private key lives in Secrets Manager"
  encoded_key = file("${path.module}/url-signer.pub.pem")
}

resource "aws_cloudfront_key_group" "signer" {
  name  = "${var.name}-url-signers"
  items = [aws_cloudfront_public_key.signer.id]
}

resource "aws_cloudfront_distribution" "media" {
  enabled         = true
  is_ipv6_enabled = true
  http_version    = "http2and3"
  price_class     = "PriceClass_All"
  aliases         = var.certificate_arn == "" ? [] : [var.media_domain_name]
  comment         = "${var.name} media (immutable derivatives)"

  origin {
    origin_id                = "primary"
    domain_name              = var.primary_bucket_domain
    origin_access_control_id = aws_cloudfront_origin_access_control.s3.id
    origin_shield {
      enabled              = true # one regional cache tier in front of S3: collapses misses from all edges
      origin_shield_region = "us-east-1"
    }
  }
  origin {
    origin_id                = "secondary"
    domain_name              = var.secondary_bucket_domain
    origin_access_control_id = aws_cloudfront_origin_access_control.s3.id
  }

  # Regional origin failure: CloudFront retries the replica bucket on 5xx/403/404 from the primary.
  origin_group {
    origin_id = "media-failover"
    failover_criteria { status_codes = [403, 404, 500, 502, 503, 504] }
    member { origin_id = "primary" }
    member { origin_id = "secondary" }
  }

  default_cache_behavior {
    target_origin_id       = "media-failover"
    viewer_protocol_policy = "redirect-to-https"
    allowed_methods        = ["GET", "HEAD"]
    cached_methods         = ["GET", "HEAD"]
    cache_policy_id        = aws_cloudfront_cache_policy.media.id
    compress               = false # images/video are already compressed
  }

  ordered_cache_behavior {
    path_pattern           = "/p/*"
    target_origin_id       = "media-failover"
    viewer_protocol_policy = "https-only"
    allowed_methods        = ["GET", "HEAD"]
    cached_methods         = ["GET", "HEAD"]
    cache_policy_id        = aws_cloudfront_cache_policy.media.id
    trusted_key_groups     = [aws_cloudfront_key_group.signer.id]
  }

  restrictions {
    geo_restriction { restriction_type = "none" }
  }

  viewer_certificate {
    cloudfront_default_certificate = var.certificate_arn == ""
    acm_certificate_arn            = var.certificate_arn == "" ? null : var.certificate_arn
    ssl_support_method             = var.certificate_arn == "" ? null : "sni-only"
    minimum_protocol_version       = var.certificate_arn == "" ? "TLSv1" : "TLSv1.2_2021"
  }
}

output "distribution_arn" { value = aws_cloudfront_distribution.media.arn }
output "domain_name" { value = aws_cloudfront_distribution.media.domain_name }
output "hosted_zone_id" { value = aws_cloudfront_distribution.media.hosted_zone_id }
