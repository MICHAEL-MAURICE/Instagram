variable "name" { type = string }
variable "cidr" { type = string }
variable "container_registry" { type = string }
variable "image_tag" { type = string }
variable "services" { type = any }
variable "capacity_factor" {
  description = "Scales min/max task counts (secondary region runs warm at a fraction of primary)."
  type        = number
}
variable "cassandra_dc" { type = string }
variable "cassandra_nodes_per_az" { type = number }
variable "cassandra_instance_type" { type = string }
variable "redis_node_type" { type = string }
variable "redis_shards" { type = number }
variable "rabbitmq_instance_type" { type = string }
variable "acm_certificate_arn" { type = string }
variable "media_public_url" { type = string }
variable "az_count" {
  type    = number
  default = 3
}
