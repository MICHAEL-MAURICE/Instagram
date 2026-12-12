output "primary_alb" { value = module.primary.alb_dns_name }
output "secondary_alb" { value = module.secondary.alb_dns_name }
output "cdn_domain" { value = module.cdn.domain_name }
output "primary_media_bucket" { value = module.primary.media_bucket_id }
output "cassandra_seeds_primary" { value = module.primary.cassandra_seed_hint }
