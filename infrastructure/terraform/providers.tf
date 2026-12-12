# Two regional stacks (active primary + warm secondary) plus global CloudFront/Route 53.
# This configuration is VALIDATED ONLY (terraform validate); it has never been applied. Applying it creates
# paid resources (NAT gateways, ElastiCache, Amazon MQ, i4i Cassandra nodes, CloudFront, ...).
provider "aws" {
  region = var.primary_region
  default_tags { tags = local.tags }
}

provider "aws" {
  alias  = "secondary"
  region = var.secondary_region
  default_tags { tags = local.tags }
}

# CloudFront certificates and WAF for CloudFront must live in us-east-1.
provider "aws" {
  alias  = "us_east_1"
  region = "us-east-1"
  default_tags { tags = local.tags }
}
