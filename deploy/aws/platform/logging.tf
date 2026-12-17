# Service logs in CloudWatch. The services write JSON to stdout, a Fluent Bit DaemonSet (deploy/eks/
# logging.yaml) ships the lines to the log group below, and a metric filter turns Error and Fatal
# lines into an alarm. This file exists so a failed request is findable after its pod is gone, and
# its owner hears about it without watching a dashboard.

# -------------------------------------------------------------------------------------------
# The log group
# -------------------------------------------------------------------------------------------

# Terraform creates the group, not the agent: the agent's role below has no CreateLogGroup, so a
# wrong group name fails loudly instead of silently creating a second group nothing alarms on.
# Seven days' retention bounds the cost, and terraform destroy removes the logs with the platform.
resource "aws_cloudwatch_log_group" "services" {
  name              = "/agenticshop/services"
  retention_in_days = 7
}

# -------------------------------------------------------------------------------------------
# The agent's identity
# -------------------------------------------------------------------------------------------

# Pod Identity hands a role to one named service account instead of to everything on a node — the
# same mechanism the EBS CSI driver uses in cluster.tf, whose trust policy this copies. No keys
# live in the cluster.
resource "aws_iam_role" "fluent_bit" {
  name = "agenticshop-fluent-bit"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect    = "Allow"
      Action    = ["sts:AssumeRole", "sts:TagSession"]
      Principal = { Service = "pods.eks.amazonaws.com" }
    }]
  })
}

# Append-only, and only to the one group. The second resource is the group's streams (PutLogEvents
# is authorised against a stream), still inside this group — not a wildcard across log groups.
resource "aws_iam_role_policy" "fluent_bit" {
  name = "write-service-logs"
  role = aws_iam_role.fluent_bit.id

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect = "Allow"
      Action = [
        "logs:CreateLogStream",
        "logs:PutLogEvents",
        "logs:DescribeLogStreams",
      ]
      Resource = [
        aws_cloudwatch_log_group.services.arn,
        "${aws_cloudwatch_log_group.services.arn}:*",
      ]
    }]
  })
}

# The namespace and service account must match deploy/eks/logging.yaml exactly; an association for
# a different name leaves the agent with no credentials and every PutLogEvents denied.
resource "aws_eks_pod_identity_association" "fluent_bit" {
  cluster_name    = aws_eks_cluster.main.name
  role_arn        = aws_iam_role.fluent_bit.arn
  namespace       = "logging"
  service_account = "fluent-bit"

  depends_on = [aws_eks_addon.pod_identity]
}

# -------------------------------------------------------------------------------------------
# Errors become a number
# -------------------------------------------------------------------------------------------

# The pattern reads $.level: the agent renames the formatter's @l to level, because CloudWatch
# metric filters reject @ in a field name. default_value 0 matters — without it, minutes with no
# matching line emit no datapoint at all, and the alarm below would sit in INSUFFICIENT_DATA
# instead of OK whenever the services are quiet.
resource "aws_cloudwatch_log_metric_filter" "errors" {
  name           = "agenticshop-service-errors"
  log_group_name = aws_cloudwatch_log_group.services.name
  pattern        = "{ ($.level = \"Error\") || ($.level = \"Fatal\") }"

  metric_transformation {
    name          = "ServiceErrors"
    namespace     = "AgenticShop"
    value         = "1"
    default_value = "0"
  }
}

# -------------------------------------------------------------------------------------------
# The alarm's voice
# -------------------------------------------------------------------------------------------

resource "aws_sns_topic" "alerts" {
  name = "agenticshop-alerts"
}

# The subscription exists only when an address is supplied, so no real address is ever committed.
# AWS sends a confirmation link to it; until the recipient clicks, alarms fire into the void.
resource "aws_sns_topic_subscription" "alerts_email" {
  count = var.alert_email != null ? 1 : 0

  topic_arn = aws_sns_topic.alerts.arn
  protocol  = "email"
  endpoint  = var.alert_email
}

# -------------------------------------------------------------------------------------------
# Alarms
# -------------------------------------------------------------------------------------------

# Any error within five minutes: Sum over one 300-second period against threshold 0, so a single
# Error line earns an email. At this size that is the right sensitivity; a busier system would
# raise the threshold or the evaluation periods rather than turn the alarm off.
resource "aws_cloudwatch_metric_alarm" "service_errors" {
  alarm_name          = "agenticshop-service-errors"
  alarm_description   = "A service logged Error or Fatal in the last five minutes."
  namespace           = "AgenticShop"
  metric_name         = aws_cloudwatch_log_metric_filter.errors.metric_transformation[0].name
  statistic           = "Sum"
  period              = 300
  evaluation_periods  = 1
  threshold           = 0
  comparison_operator = "GreaterThanThreshold"
  treat_missing_data  = "notBreaching"
  alarm_actions       = [aws_sns_topic.alerts.arn]
}

# A full database disk fails every service at once, and RDS raises no alarm on its own.
# FreeStorageSpace is bytes: 2 GB left of the 20 GB disk is the point to act, not to panic.
# Minimum, not Average, so one bad minute is not smoothed away by its neighbours.
resource "aws_cloudwatch_metric_alarm" "database_storage" {
  alarm_name          = "agenticshop-rds-free-storage"
  alarm_description   = "RDS free storage below 2 GB."
  namespace           = "AWS/RDS"
  metric_name         = "FreeStorageSpace"
  statistic           = "Minimum"
  period              = 300
  evaluation_periods  = 1
  threshold           = 2147483648
  comparison_operator = "LessThanThreshold"
  treat_missing_data  = "notBreaching"
  alarm_actions       = [aws_sns_topic.alerts.arn]

  dimensions = {
    DBInstanceIdentifier = aws_db_instance.main.identifier
  }
}

# -------------------------------------------------------------------------------------------
# One page to look at
# -------------------------------------------------------------------------------------------

# Errors over time and the database's two vital signs are metrics. Requests by service and status
# have no metric filter — that would be one filter per combination — so that widget queries the
# logs directly. The first question during an incident is "what changed", and all four answers
# belong on one page.
resource "aws_cloudwatch_dashboard" "services" {
  dashboard_name = "agenticshop"

  dashboard_body = jsonencode({
    widgets = [
      {
        type   = "metric"
        x      = 0
        y      = 0
        width  = 12
        height = 6
        properties = {
          title   = "Service errors (per 5 min)"
          region  = var.region
          view    = "timeSeries"
          stacked = false
          metrics = [["AgenticShop", "ServiceErrors", { stat = "Sum", period = 300 }]]
        }
      },
      {
        type   = "log"
        x      = 12
        y      = 0
        width  = 12
        height = 6
        properties = {
          title  = "Requests by service and status"
          region = var.region
          view   = "table"
          query  = "SOURCE '${aws_cloudwatch_log_group.services.name}' | stats count(*) as requests by Service, StatusCode | sort requests desc"
        }
      },
      {
        type   = "metric"
        x      = 0
        y      = 6
        width  = 12
        height = 6
        properties = {
          title   = "RDS CPU (%)"
          region  = var.region
          view    = "timeSeries"
          metrics = [["AWS/RDS", "CPUUtilization", "DBInstanceIdentifier", aws_db_instance.main.identifier, { stat = "Average", period = 300 }]]
        }
      },
      {
        type   = "metric"
        x      = 12
        y      = 6
        width  = 12
        height = 6
        properties = {
          title   = "RDS connections"
          region  = var.region
          view    = "timeSeries"
          metrics = [["AWS/RDS", "DatabaseConnections", "DBInstanceIdentifier", aws_db_instance.main.identifier, { stat = "Average", period = 300 }]]
        }
      },
    ]
  })
}
