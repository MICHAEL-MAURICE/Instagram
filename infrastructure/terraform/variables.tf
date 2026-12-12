variable "project" {
  type    = string
  default = "instagram-ds"
}

variable "environment" {
  type    = string
  default = "prod"
}

variable "primary_region" {
  type    = string
  default = "us-east-1"
}

variable "secondary_region" {
  type    = string
  default = "eu-west-1"
}

variable "primary_cidr" {
  type    = string
  default = "10.10.0.0/16"
}

variable "secondary_cidr" {
  type    = string
  default = "10.20.0.0/16"
}

variable "container_registry" {
  description = "ECR registry/prefix holding the service images (instagram/<service>:<tag>)."
  type        = string
  default     = "123456789012.dkr.ecr.us-east-1.amazonaws.com/instagram"
}

variable "image_tag" {
  type    = string
  default = "latest"
}

variable "domain_name" {
  description = "Public API hostname (Route 53 latency records point at the regional ALBs)."
  type        = string
  default     = "api.example.com"
}

variable "media_domain_name" {
  type    = string
  default = "media.example.com"
}

variable "hosted_zone_id" {
  description = "Existing Route 53 hosted zone. Empty = no DNS records are created."
  type        = string
  default     = ""
}

variable "acm_certificate_arn" {
  description = "Regional ACM certificate for the ALB (HTTPS). Empty = HTTP listener only (not for production)."
  type        = string
  default     = ""
}

variable "cloudfront_certificate_arn" {
  description = "us-east-1 ACM certificate for the media domain. Empty = default CloudFront certificate."
  type        = string
  default     = ""
}

variable "cassandra_nodes_per_az" {
  type    = number
  default = 2
}

variable "cassandra_instance_type" {
  description = "Local-NVMe instances: Cassandra wants local disks, not network block storage, for compaction throughput."
  type        = string
  default     = "i4i.2xlarge"
}

variable "redis_node_type" {
  type    = string
  default = "cache.r7g.xlarge"
}

variable "redis_shards" {
  type    = number
  default = 3
}

variable "rabbitmq_instance_type" {
  type    = string
  default = "mq.m5.xlarge"
}

variable "services" {
  description = "ECS services: cpu/memory per task and autoscaling bounds. Targets are the scaling signal (CPU %), queue-driven workers also scale on backlog."
  type = map(object({
    cpu          = number
    memory       = number
    min          = number
    max          = number
    cpu_target   = number
    public       = bool
    path_pattern = optional(string)
    priority     = optional(number)
    queue        = optional(string)
  }))
  default = {
    gateway            = { cpu = 1024, memory = 2048, min = 3, max = 60, cpu_target = 55, public = true }
    identity-api       = { cpu = 512, memory = 1024, min = 2, max = 20, cpu_target = 60, public = false }
    upload-api         = { cpu = 1024, memory = 2048, min = 3, max = 80, cpu_target = 55, public = false }
    social-api         = { cpu = 1024, memory = 2048, min = 3, max = 80, cpu_target = 60, public = false }
    feed-api           = { cpu = 2048, memory = 4096, min = 6, max = 200, cpu_target = 50, public = false }
    ranking-grpc       = { cpu = 2048, memory = 4096, min = 3, max = 100, cpu_target = 55, public = false }
    notifications-api  = { cpu = 512, memory = 1024, min = 2, max = 40, cpu_target = 60, public = false }
    fanout-worker      = { cpu = 1024, memory = 2048, min = 3, max = 150, cpu_target = 65, public = false, queue = "fanout.batches" }
    media-worker       = { cpu = 4096, memory = 8192, min = 4, max = 400, cpu_target = 70, public = false, queue = "media.processing" }
    maintenance-worker = { cpu = 512, memory = 1024, min = 2, max = 10, cpu_target = 60, public = false }
  }
}

locals {
  name = "${var.project}-${var.environment}"
  tags = { Project = var.project, Environment = var.environment, ManagedBy = "terraform" }
}
