output "alb_dns_name" { value = aws_lb.this.dns_name }
output "alb_zone_id" { value = aws_lb.this.zone_id }
output "media_bucket_id" { value = aws_s3_bucket.media.id }
output "media_bucket_arn" { value = aws_s3_bucket.media.arn }
output "media_bucket_regional_domain" { value = aws_s3_bucket.media.bucket_regional_domain_name }
output "kms_key_arn" { value = aws_kms_key.this.arn }
output "vpc_id" { value = aws_vpc.this.id }
output "cassandra_seed_hint" { value = "EC2 instances tagged CassandraDC=${var.cassandra_dc} (first node per AZ ASG)" }
