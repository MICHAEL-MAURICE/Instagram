# ---------------------------------------------------------------- ECS Fargate: one service per deployable, independently scaled
resource "aws_ecs_cluster" "this" {
  name = var.name
  setting {
    name  = "containerInsights"
    value = "enhanced"
  }
}

resource "aws_service_discovery_private_dns_namespace" "this" {
  name = "${var.name}.internal"
  vpc  = aws_vpc.this.id
}

resource "aws_service_discovery_service" "svc" {
  for_each = var.services
  name     = each.key
  dns_config {
    namespace_id   = aws_service_discovery_private_dns_namespace.this.id
    routing_policy = "MULTIVALUE"
    dns_records {
      type = "A"
      ttl  = 10
    }
  }
}

resource "aws_cloudwatch_log_group" "svc" {
  for_each          = var.services
  name              = "/${var.name}/${each.key}"
  retention_in_days = 30
  kms_key_id        = aws_kms_key.this.arn
}

data "aws_iam_policy_document" "ecs_assume" {
  statement {
    actions = ["sts:AssumeRole"]
    principals {
      type        = "Service"
      identifiers = ["ecs-tasks.amazonaws.com"]
    }
  }
}

resource "aws_iam_role" "execution" {
  name               = "${var.name}-ecs-exec"
  assume_role_policy = data.aws_iam_policy_document.ecs_assume.json
}

resource "aws_iam_role_policy_attachment" "execution" {
  role       = aws_iam_role.execution.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AmazonECSTaskExecutionRolePolicy"
}

resource "aws_iam_role_policy" "execution_secrets" {
  role = aws_iam_role.execution.id
  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      { Effect = "Allow", Action = ["secretsmanager:GetSecretValue"], Resource = [for s in aws_secretsmanager_secret.app : s.arn] },
      { Effect = "Allow", Action = ["kms:Decrypt"], Resource = [aws_kms_key.this.arn] }
    ]
  })
}

# Task role: S3 access scoped per bucket; only media workers may write permanent media.
resource "aws_iam_role" "task" {
  for_each           = var.services
  name               = "${var.name}-${each.key}"
  assume_role_policy = data.aws_iam_policy_document.ecs_assume.json
}

locals {
  s3_access = {
    "upload-api"         = { rw = [aws_s3_bucket.temp.arn, aws_s3_bucket.quarantine.arn], ro = [] }
    "media-worker"       = { rw = [aws_s3_bucket.media.arn, aws_s3_bucket.quarantine.arn], ro = [] }
    "maintenance-worker" = { rw = [aws_s3_bucket.media.arn, aws_s3_bucket.quarantine.arn, aws_s3_bucket.temp.arn], ro = [] }
  }
}

resource "aws_iam_role_policy" "task_s3" {
  for_each = local.s3_access
  role     = aws_iam_role.task[each.key].id
  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      { Effect = "Allow", Action = ["s3:GetObject", "s3:PutObject", "s3:DeleteObject", "s3:AbortMultipartUpload", "s3:ListMultipartUploadParts"], Resource = [for b in each.value.rw : "${b}/*"] },
      { Effect = "Allow", Action = ["s3:ListBucket"], Resource = each.value.rw },
      { Effect = "Allow", Action = ["kms:GenerateDataKey", "kms:Decrypt"], Resource = [aws_kms_key.this.arn] }
    ]
  })
}

resource "aws_ecs_task_definition" "svc" {
  for_each                 = var.services
  family                   = "${var.name}-${each.key}"
  requires_compatibilities = ["FARGATE"]
  network_mode             = "awsvpc"
  cpu                      = each.value.cpu
  memory                   = each.value.memory
  execution_role_arn       = aws_iam_role.execution.arn
  task_role_arn            = aws_iam_role.task[each.key].arn
  runtime_platform {
    operating_system_family = "LINUX"
    cpu_architecture        = "ARM64" # Graviton: better price/performance for .NET 10
  }
  container_definitions = jsonencode([{
    name         = each.key
    image        = "${var.container_registry}/${each.key}:${var.image_tag}"
    essential    = true
    portMappings = [{ containerPort = 8080, protocol = "tcp" }]
    environment = [
      { name = "ASPNETCORE_ENVIRONMENT", value = "Production" },
      { name = "Cassandra__LocalDatacenter", value = var.cassandra_dc },
      { name = "Storage__TempBucket", value = aws_s3_bucket.temp.id },
      { name = "Storage__QuarantineBucket", value = aws_s3_bucket.quarantine.id },
      { name = "Storage__MediaBucket", value = aws_s3_bucket.media.id },
      { name = "Storage__PublicBaseUrl", value = var.media_public_url },
      { name = "Redis__Configuration", value = "${aws_elasticache_replication_group.this.configuration_endpoint_address}:6379,ssl=true,abortConnect=false,connectTimeout=2000,syncTimeout=250,asyncTimeout=250" },
      { name = "RabbitMq__Uri", value = aws_mq_broker.this.instances[0].endpoints[0] },
      { name = "OTEL_EXPORTER_OTLP_ENDPOINT", value = "http://localhost:4317" }
    ]
    secrets = [
      { name = "Jwt__SigningKey", valueFrom = aws_secretsmanager_secret.app["jwt-signing-key"].arn },
      { name = "Storage__UrlSigningSecret", valueFrom = aws_secretsmanager_secret.app["url-signing-secret"].arn },
      { name = "RabbitMq__Password", valueFrom = aws_secretsmanager_secret.app["rabbitmq"].arn },
      { name = "Redis__Password", valueFrom = aws_secretsmanager_secret.app["redis-auth"].arn },
      { name = "Cassandra__Password", valueFrom = aws_secretsmanager_secret.app["cassandra"].arn }
    ]
    healthCheck = {
      command     = ["CMD-SHELL", "bash -c 'exec 3<>/dev/tcp/127.0.0.1/8080 && printf \"GET /health/live HTTP/1.0\\r\\n\\r\\n\" >&3 && grep -q 200 <&3'"]
      interval    = 10
      timeout     = 5
      retries     = 3
      startPeriod = 30
    }
    stopTimeout = 60 # graceful shutdown: drain in-flight requests and finish/requeue messages
    logConfiguration = {
      logDriver = "awslogs"
      options   = { "awslogs-group" = aws_cloudwatch_log_group.svc[each.key].name, "awslogs-region" = data.aws_region.current.region, "awslogs-stream-prefix" = each.key }
    }
  }])
}

resource "aws_ecs_service" "svc" {
  for_each        = var.services
  name            = each.key
  cluster         = aws_ecs_cluster.this.id
  task_definition = aws_ecs_task_definition.svc[each.key].arn
  desired_count   = max(1, ceil(each.value.min * var.capacity_factor))
  launch_type     = "FARGATE"
  network_configuration {
    subnets         = aws_subnet.app[*].id
    security_groups = [aws_security_group.app.id]
  }
  service_registries { registry_arn = aws_service_discovery_service.svc[each.key].arn }
  dynamic "load_balancer" {
    for_each = each.value.public ? [1] : []
    content {
      target_group_arn = aws_lb_target_group.gateway.arn
      container_name   = each.key
      container_port   = 8080
    }
  }
  deployment_circuit_breaker {
    enable   = true
    rollback = true
  }
  deployment_minimum_healthy_percent = 100
  deployment_maximum_percent         = 200
  lifecycle { ignore_changes = [desired_count] } # owned by autoscaling
}

# ---------------------------------------------------------------- autoscaling
resource "aws_appautoscaling_target" "svc" {
  for_each           = var.services
  service_namespace  = "ecs"
  resource_id        = "service/${aws_ecs_cluster.this.name}/${aws_ecs_service.svc[each.key].name}"
  scalable_dimension = "ecs:service:DesiredCount"
  min_capacity       = max(1, ceil(each.value.min * var.capacity_factor))
  max_capacity       = max(2, ceil(each.value.max * var.capacity_factor))
}

resource "aws_appautoscaling_policy" "cpu" {
  for_each           = var.services
  name               = "${each.key}-cpu"
  policy_type        = "TargetTrackingScaling"
  service_namespace  = "ecs"
  resource_id        = aws_appautoscaling_target.svc[each.key].resource_id
  scalable_dimension = aws_appautoscaling_target.svc[each.key].scalable_dimension
  target_tracking_scaling_policy_configuration {
    target_value       = each.value.cpu_target
    scale_in_cooldown  = 300
    scale_out_cooldown = 60
    predefined_metric_specification { predefined_metric_type = "ECSServiceAverageCPUUtilization" }
  }
}

# Queue-driven workers also scale on backlog per task (RabbitMQ queue depth from Amazon MQ CloudWatch metrics).
resource "aws_appautoscaling_policy" "backlog" {
  for_each           = { for k, v in var.services : k => v if try(v.queue, null) != null }
  name               = "${each.key}-backlog"
  policy_type        = "TargetTrackingScaling"
  service_namespace  = "ecs"
  resource_id        = aws_appautoscaling_target.svc[each.key].resource_id
  scalable_dimension = aws_appautoscaling_target.svc[each.key].scalable_dimension
  target_tracking_scaling_policy_configuration {
    target_value       = each.key == "media-worker" ? 20 : 500 # messages per task
    scale_in_cooldown  = 300
    scale_out_cooldown = 30
    customized_metric_specification {
      metrics {
        id          = "depth"
        return_data = false
        metric_stat {
          stat = "Average"
          metric {
            namespace   = "AWS/AmazonMQ"
            metric_name = "MessageCount"
            dimensions {
              name  = "Broker"
              value = aws_mq_broker.this.broker_name
            }
            dimensions {
              name  = "Queue"
              value = each.value.queue
            }
            dimensions {
              name  = "VirtualHost"
              value = "/"
            }
          }
        }
      }
      metrics {
        id          = "tasks"
        return_data = false
        metric_stat {
          stat = "Average"
          metric {
            namespace   = "ECS/ContainerInsights"
            metric_name = "RunningTaskCount"
            dimensions {
              name  = "ClusterName"
              value = aws_ecs_cluster.this.name
            }
            dimensions {
              name  = "ServiceName"
              value = each.key
            }
          }
        }
      }
      metrics {
        id          = "per_task"
        expression  = "depth / MAX([tasks, 1])"
        label       = "backlog per task"
        return_data = true
      }
    }
  }
}

# ---------------------------------------------------------------- public entry: ALB -> gateway (YARP)
resource "aws_lb" "this" {
  name                       = substr(replace(var.name, "_", "-"), 0, 32)
  load_balancer_type         = "application"
  subnets                    = aws_subnet.public[*].id
  security_groups            = [aws_security_group.alb.id]
  drop_invalid_header_fields = true
  idle_timeout               = 120 # long chunk uploads on slow mobile links
}

resource "aws_lb_target_group" "gateway" {
  name                 = substr("${replace(var.name, "_", "-")}-gw", 0, 32)
  port                 = 8080
  protocol             = "HTTP"
  target_type          = "ip"
  vpc_id               = aws_vpc.this.id
  deregistration_delay = 30
  health_check {
    path                = "/health/ready"
    healthy_threshold   = 2
    unhealthy_threshold = 3
    interval            = 10
  }
}

resource "aws_lb_listener" "https" {
  count             = var.acm_certificate_arn == "" ? 0 : 1
  load_balancer_arn = aws_lb.this.arn
  port              = 443
  protocol          = "HTTPS"
  ssl_policy        = "ELBSecurityPolicy-TLS13-1-2-2021-06"
  certificate_arn   = var.acm_certificate_arn
  default_action {
    type             = "forward"
    target_group_arn = aws_lb_target_group.gateway.arn
  }
}

resource "aws_lb_listener" "http" {
  load_balancer_arn = aws_lb.this.arn
  port              = 80
  protocol          = "HTTP"
  dynamic "default_action" {
    for_each = var.acm_certificate_arn == "" ? [] : [1]
    content {
      type = "redirect"
      redirect {
        port        = "443"
        protocol    = "HTTPS"
        status_code = "HTTP_301"
      }
    }
  }
  dynamic "default_action" {
    for_each = var.acm_certificate_arn == "" ? [1] : []
    content {
      type             = "forward"
      target_group_arn = aws_lb_target_group.gateway.arn
    }
  }
}

resource "aws_wafv2_web_acl" "this" {
  name  = "${var.name}-api"
  scope = "REGIONAL"
  default_action {
    allow {}
  }
  rule {
    name     = "per-ip-rate-limit"
    priority = 1
    action {
      block {}
    }
    statement {
      rate_based_statement {
        limit              = 3000
        aggregate_key_type = "IP"
      }
    }
    visibility_config {
      cloudwatch_metrics_enabled = true
      metric_name                = "per-ip-rate-limit"
      sampled_requests_enabled   = true
    }
  }
  rule {
    name     = "aws-common"
    priority = 2
    override_action {
      none {}
    }
    statement {
      managed_rule_group_statement {
        name        = "AWSManagedRulesCommonRuleSet"
        vendor_name = "AWS"
        rule_action_override {
          name = "SizeRestrictions_BODY"
          action_to_use {
            count {}
          } # chunk uploads are up to 8 MB; size limits are enforced by the gateway per route
        }
      }
    }
    visibility_config {
      cloudwatch_metrics_enabled = true
      metric_name                = "aws-common"
      sampled_requests_enabled   = true
    }
  }
  visibility_config {
    cloudwatch_metrics_enabled = true
    metric_name                = "${var.name}-api"
    sampled_requests_enabled   = true
  }
}

resource "aws_wafv2_web_acl_association" "alb" {
  resource_arn = aws_lb.this.arn
  web_acl_arn  = aws_wafv2_web_acl.this.arn
}
