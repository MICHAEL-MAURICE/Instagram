# Metrics: Amazon Managed Service for Prometheus (services expose /metrics; an ADOT sidecar/collector
# remote-writes). Dashboards: Amazon Managed Grafana loading infrastructure/monitoring/grafana/dashboards.
resource "aws_prometheus_workspace" "this" {
  alias = var.name
}

resource "aws_prometheus_rule_group_namespace" "alerts" {
  name         = "instagram-alerts"
  workspace_id = aws_prometheus_workspace.this.id
  data         = file("${path.module}/../../../monitoring/prometheus/alerts.yml")
}

resource "aws_cloudwatch_metric_alarm" "alb_5xx" {
  alarm_name          = "${var.name}-alb-5xx"
  namespace           = "AWS/ApplicationELB"
  metric_name         = "HTTPCode_Target_5XX_Count"
  dimensions          = { LoadBalancer = aws_lb.this.arn_suffix }
  statistic           = "Sum"
  period              = 60
  evaluation_periods  = 3
  threshold           = 500
  comparison_operator = "GreaterThanThreshold"
  treat_missing_data  = "notBreaching"
}

resource "aws_cloudwatch_metric_alarm" "media_backlog" {
  alarm_name          = "${var.name}-media-backlog"
  namespace           = "AWS/AmazonMQ"
  metric_name         = "MessageCount"
  dimensions          = { Broker = aws_mq_broker.this.broker_name, Queue = "media.processing", VirtualHost = "/" }
  statistic           = "Maximum"
  period              = 60
  evaluation_periods  = 10
  threshold           = 100000
  comparison_operator = "GreaterThanThreshold"
}
