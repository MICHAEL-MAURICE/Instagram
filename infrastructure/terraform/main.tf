# Active/standby multi-region layout:
#  * primary region serves writes and reads; secondary region runs a smaller warm stack (reads + DR).
#  * Cassandra: one logical cluster, a datacenter per region (NetworkTopologyStrategy {dc_primary:3, dc_secondary:3}),
#    LOCAL_QUORUM in each region -> region loss keeps the other region consistent locally (RPO ~ cross-region replication lag).
#  * S3: media bucket replicated to the secondary region (CRR with replication time control); CloudFront origin group fails over.
#  * RabbitMQ is regional (not replicated): in-flight messages are re-derivable from the Postgres/Cassandra outboxes.

module "primary" {
  source = "./modules/region"

  name                    = "${local.name}-pri"
  cidr                    = var.primary_cidr
  container_registry      = var.container_registry
  image_tag               = var.image_tag
  services                = var.services
  capacity_factor         = 1.0
  cassandra_dc            = "dc_primary"
  cassandra_nodes_per_az  = var.cassandra_nodes_per_az
  cassandra_instance_type = var.cassandra_instance_type
  redis_node_type         = var.redis_node_type
  redis_shards            = var.redis_shards
  rabbitmq_instance_type  = var.rabbitmq_instance_type
  acm_certificate_arn     = var.acm_certificate_arn
  media_public_url        = "https://${var.media_domain_name}"
}

module "secondary" {
  source    = "./modules/region"
  providers = { aws = aws.secondary }

  name                    = "${local.name}-sec"
  cidr                    = var.secondary_cidr
  container_registry      = var.container_registry
  image_tag               = var.image_tag
  services                = var.services
  capacity_factor         = 0.25
  cassandra_dc            = "dc_secondary"
  cassandra_nodes_per_az  = var.cassandra_nodes_per_az
  cassandra_instance_type = var.cassandra_instance_type
  redis_node_type         = var.redis_node_type
  redis_shards            = var.redis_shards
  rabbitmq_instance_type  = var.rabbitmq_instance_type
  acm_certificate_arn     = ""
  media_public_url        = "https://${var.media_domain_name}"
}

# ---------------------------------------------------------------- media replication (primary -> secondary)
data "aws_iam_policy_document" "replication_assume" {
  statement {
    actions = ["sts:AssumeRole"]
    principals {
      type        = "Service"
      identifiers = ["s3.amazonaws.com"]
    }
  }
}

resource "aws_iam_role" "replication" {
  name               = "${local.name}-s3-replication"
  assume_role_policy = data.aws_iam_policy_document.replication_assume.json
}

data "aws_iam_policy_document" "replication" {
  statement {
    actions   = ["s3:GetReplicationConfiguration", "s3:ListBucket"]
    resources = [module.primary.media_bucket_arn]
  }
  statement {
    actions   = ["s3:GetObjectVersionForReplication", "s3:GetObjectVersionAcl", "s3:GetObjectVersionTagging"]
    resources = ["${module.primary.media_bucket_arn}/*"]
  }
  statement {
    actions   = ["s3:ReplicateObject", "s3:ReplicateDelete", "s3:ReplicateTags"]
    resources = ["${module.secondary.media_bucket_arn}/*"]
  }
  statement {
    actions   = ["kms:Decrypt"]
    resources = [module.primary.kms_key_arn]
  }
  statement {
    actions   = ["kms:Encrypt"]
    resources = [module.secondary.kms_key_arn]
  }
}

resource "aws_iam_role_policy" "replication" {
  role   = aws_iam_role.replication.id
  policy = data.aws_iam_policy_document.replication.json
}

resource "aws_s3_bucket_replication_configuration" "media" {
  role   = aws_iam_role.replication.arn
  bucket = module.primary.media_bucket_id

  rule {
    id     = "media-to-secondary"
    status = "Enabled"
    filter { prefix = "m/" }
    delete_marker_replication { status = "Enabled" }
    source_selection_criteria {
      sse_kms_encrypted_objects { status = "Enabled" }
    }
    destination {
      bucket        = module.secondary.media_bucket_arn
      storage_class = "STANDARD_IA"
      encryption_configuration { replica_kms_key_id = module.secondary.kms_key_arn }
      replication_time {
        status = "Enabled"
        time { minutes = 15 }
      }
      metrics {
        status = "Enabled"
        event_threshold { minutes = 15 }
      }
    }
  }
}

# ---------------------------------------------------------------- global edge
module "cdn" {
  source    = "./modules/cdn"
  providers = { aws = aws.us_east_1 }

  name                     = local.name
  media_domain_name        = var.media_domain_name
  certificate_arn          = var.cloudfront_certificate_arn
  primary_bucket_domain    = module.primary.media_bucket_regional_domain
  secondary_bucket_domain  = module.secondary.media_bucket_regional_domain
}

# Bucket policies: only this distribution (Origin Access Control) may read media objects.
data "aws_iam_policy_document" "media_read_primary" {
  statement {
    actions   = ["s3:GetObject"]
    resources = ["${module.primary.media_bucket_arn}/m/*"]
    principals {
      type        = "Service"
      identifiers = ["cloudfront.amazonaws.com"]
    }
    condition {
      test     = "StringEquals"
      variable = "AWS:SourceArn"
      values   = [module.cdn.distribution_arn]
    }
  }
}

resource "aws_s3_bucket_policy" "media_primary" {
  bucket = module.primary.media_bucket_id
  policy = data.aws_iam_policy_document.media_read_primary.json
}

data "aws_iam_policy_document" "media_read_secondary" {
  statement {
    actions   = ["s3:GetObject"]
    resources = ["${module.secondary.media_bucket_arn}/m/*"]
    principals {
      type        = "Service"
      identifiers = ["cloudfront.amazonaws.com"]
    }
    condition {
      test     = "StringEquals"
      variable = "AWS:SourceArn"
      values   = [module.cdn.distribution_arn]
    }
  }
}

resource "aws_s3_bucket_policy" "media_secondary" {
  provider = aws.secondary
  bucket   = module.secondary.media_bucket_id
  policy   = data.aws_iam_policy_document.media_read_secondary.json
}

# ---------------------------------------------------------------- DNS: latency routing with health-checked failover
resource "aws_route53_health_check" "primary" {
  count             = var.hosted_zone_id == "" ? 0 : 1
  fqdn              = module.primary.alb_dns_name
  type              = "HTTPS"
  port              = 443
  resource_path     = "/health/ready"
  failure_threshold = 3
  request_interval  = 10
}

resource "aws_route53_record" "api_primary" {
  count           = var.hosted_zone_id == "" ? 0 : 1
  zone_id         = var.hosted_zone_id
  name            = var.domain_name
  type            = "A"
  set_identifier  = "primary"
  health_check_id = aws_route53_health_check.primary[0].id
  failover_routing_policy { type = "PRIMARY" }
  alias {
    name                   = module.primary.alb_dns_name
    zone_id                = module.primary.alb_zone_id
    evaluate_target_health = true
  }
}

resource "aws_route53_record" "api_secondary" {
  count          = var.hosted_zone_id == "" ? 0 : 1
  zone_id        = var.hosted_zone_id
  name           = var.domain_name
  type           = "A"
  set_identifier = "secondary"
  failover_routing_policy { type = "SECONDARY" }
  alias {
    name                   = module.secondary.alb_dns_name
    zone_id                = module.secondary.alb_zone_id
    evaluate_target_health = true
  }
}

resource "aws_route53_record" "media" {
  count   = var.hosted_zone_id == "" ? 0 : 1
  zone_id = var.hosted_zone_id
  name    = var.media_domain_name
  type    = "A"
  alias {
    name                   = module.cdn.domain_name
    zone_id                = module.cdn.hosted_zone_id
    evaluate_target_health = false
  }
}
