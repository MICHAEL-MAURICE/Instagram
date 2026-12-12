# ---------------------------------------------------------------- Redis (ElastiCache, cluster mode, multi-AZ)
resource "aws_elasticache_subnet_group" "this" {
  name       = "${var.name}-redis"
  subnet_ids = aws_subnet.data[*].id
}

resource "aws_elasticache_parameter_group" "this" {
  name   = "${var.name}-redis7"
  family = "redis7"
  parameter {
    name  = "maxmemory-policy"
    value = "allkeys-lru" # cache only: bounded growth, evict cold keys
  }
  parameter {
    name  = "cluster-enabled"
    value = "yes"
  }
}

resource "aws_elasticache_replication_group" "this" {
  replication_group_id       = substr(replace("${var.name}-redis", "_", "-"), 0, 40)
  description                = "feed cache, first-page cache, celebrity recent posts, counters, inbox, runtime config"
  engine                     = "redis"
  engine_version             = "7.1"
  node_type                  = var.redis_node_type
  num_node_groups            = var.redis_shards
  replicas_per_node_group    = 1
  automatic_failover_enabled = true
  multi_az_enabled           = true
  parameter_group_name       = aws_elasticache_parameter_group.this.name
  subnet_group_name          = aws_elasticache_subnet_group.this.name
  security_group_ids         = [aws_security_group.data.id]
  at_rest_encryption_enabled = true
  kms_key_id                 = aws_kms_key.this.arn
  transit_encryption_enabled = true
  auth_token_update_strategy = "ROTATE"
  snapshot_retention_limit   = 0 # nothing in Redis is a source of truth
  apply_immediately          = false
}

# ---------------------------------------------------------------- RabbitMQ (Amazon MQ, 3-node cluster across AZs)
resource "aws_mq_broker" "this" {
  broker_name                = "${var.name}-rabbitmq"
  engine_type                = "RabbitMQ"
  engine_version             = "3.13"
  auto_minor_version_upgrade = true
  host_instance_type         = var.rabbitmq_instance_type
  deployment_mode            = "CLUSTER_MULTI_AZ"
  publicly_accessible        = false
  subnet_ids                 = aws_subnet.data[*].id
  security_groups            = [aws_security_group.data.id]
  encryption_options {
    kms_key_id        = aws_kms_key.this.arn
    use_aws_owned_key = false
  }
  logs { general = true }
  user {
    username = "instagram"
    password = random_password.mq.result # stored in Secrets Manager below; never in source control
  }
}

resource "random_password" "mq" {
  length  = 32
  special = false
}

# ---------------------------------------------------------------- PostgreSQL (identity, upload sessions, outbox)
resource "aws_db_subnet_group" "this" {
  name       = "${var.name}-pg"
  subnet_ids = aws_subnet.data[*].id
}

resource "aws_rds_cluster" "pg" {
  cluster_identifier              = "${var.name}-pg"
  engine                          = "aurora-postgresql"
  engine_version                  = "16.4"
  database_name                   = "instagram"
  master_username                 = "instagram"
  manage_master_user_password     = true # Secrets Manager-managed, rotated
  db_subnet_group_name            = aws_db_subnet_group.this.name
  vpc_security_group_ids          = [aws_security_group.data.id]
  storage_encrypted               = true
  kms_key_id                      = aws_kms_key.this.arn
  backup_retention_period         = 14
  preferred_backup_window         = "03:00-04:00"
  deletion_protection             = true
  skip_final_snapshot             = false
  final_snapshot_identifier       = "${var.name}-pg-final"
  enabled_cloudwatch_logs_exports = ["postgresql"]
}

resource "aws_rds_cluster_instance" "pg" {
  count                        = 2
  identifier                   = "${var.name}-pg-${count.index}"
  cluster_identifier           = aws_rds_cluster.pg.id
  instance_class               = "db.r7g.xlarge"
  engine                       = aws_rds_cluster.pg.engine
  engine_version               = aws_rds_cluster.pg.engine_version
  performance_insights_enabled = true
}

# ---------------------------------------------------------------- Cassandra (self-managed on local NVMe, rack = AZ)
# Self-managed rather than Amazon Keyspaces: the data model relies on LWT + counters + logged batches and on
# controlling compaction/partition sizing; see docs/adr/ADR-0003-cassandra.md for the trade-off.
data "aws_ssm_parameter" "al2023" {
  name = "/aws/service/ami-amazon-linux-latest/al2023-ami-kernel-default-x86_64"
}

resource "aws_iam_role" "cassandra" {
  name = "${var.name}-cassandra"
  assume_role_policy = jsonencode({
    Version   = "2012-10-17"
    Statement = [{ Effect = "Allow", Action = "sts:AssumeRole", Principal = { Service = "ec2.amazonaws.com" } }]
  })
}

resource "aws_iam_role_policy_attachment" "cassandra_ssm" {
  role       = aws_iam_role.cassandra.name
  policy_arn = "arn:aws:iam::aws:policy/AmazonSSMManagedInstanceCore" # shell access via SSM, no SSH keys
}

resource "aws_iam_instance_profile" "cassandra" {
  name = "${var.name}-cassandra"
  role = aws_iam_role.cassandra.name
}

resource "aws_launch_template" "cassandra" {
  count         = var.az_count
  name_prefix   = "${var.name}-cassandra-${count.index}-"
  image_id      = data.aws_ssm_parameter.al2023.value
  instance_type = var.cassandra_instance_type
  iam_instance_profile { name = aws_iam_instance_profile.cassandra.name }
  vpc_security_group_ids = [aws_security_group.data.id]
  metadata_options {
    http_tokens = "required" # IMDSv2 only
  }
  block_device_mappings {
    device_name = "/dev/xvda"
    ebs {
      volume_size = 50
      volume_type = "gp3"
      encrypted   = true
      kms_key_id  = aws_kms_key.this.arn
    }
  }
  # Bootstraps Cassandra 5.0 on the instance-store NVMe (data) with GossipingPropertyFileSnitch: dc=<region dc>, rack=<AZ>.
  user_data = base64encode(templatefile("${path.module}/cassandra-user-data.sh.tftpl", {
    cluster_name = "instagram"
    dc           = var.cassandra_dc
    rack         = local.azs[count.index]
  }))
  tag_specifications {
    resource_type = "instance"
    tags          = { Name = "${var.name}-cassandra-${local.azs[count.index]}", Role = "cassandra", CassandraDC = var.cassandra_dc }
  }
}

# One ASG per AZ (= rack) so replacement nodes stay in their rack and RF=3 lands one replica per AZ.
resource "aws_autoscaling_group" "cassandra" {
  count               = var.az_count
  name                = "${var.name}-cassandra-${local.azs[count.index]}"
  min_size            = var.cassandra_nodes_per_az
  max_size            = var.cassandra_nodes_per_az
  desired_capacity    = var.cassandra_nodes_per_az
  vpc_zone_identifier = [aws_subnet.data[count.index].id]
  health_check_type   = "EC2"
  launch_template {
    id      = aws_launch_template.cassandra[count.index].id
    version = "$Latest"
  }
  # Never let an ASG terminate several nodes at once (instance refresh must be one node at a time + repair).
  instance_maintenance_policy {
    min_healthy_percentage = 100
    max_healthy_percentage = 110
  }
}

# ---------------------------------------------------------------- secrets (values are generated or rotated by AWS, never committed)
resource "aws_secretsmanager_secret" "app" {
  for_each   = toset(["jwt-signing-key", "url-signing-secret", "rabbitmq", "redis-auth", "cassandra"])
  name       = "${var.name}/${each.key}"
  kms_key_id = aws_kms_key.this.arn
}
