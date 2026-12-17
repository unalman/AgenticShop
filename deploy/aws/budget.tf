# An alert, not a limit: AWS e-mails you and keeps charging. Billing data also arrives hours late, so
# the real cost control is destroying what you are not using.
resource "aws_budgets_budget" "monthly" {
  name         = "agenticshop-monthly"
  budget_type  = "COST"
  time_unit    = "MONTHLY"
  limit_amount = tostring(var.monthly_budget_usd)
  limit_unit   = "USD"

  # Credits are included by default, which nets usage down to about zero: the alerts would stay silent
  # while the credits drained. Excluding them measures what is actually being consumed.
  cost_types {
    include_credit = false
    include_refund = false
  }

  # Early warning: half the budget is already spent.
  notification {
    comparison_operator        = "GREATER_THAN"
    threshold                  = 50
    threshold_type             = "PERCENTAGE"
    notification_type          = "ACTUAL"
    subscriber_email_addresses = [var.budget_email]
  }

  notification {
    comparison_operator        = "GREATER_THAN"
    threshold                  = 100
    threshold_type             = "PERCENTAGE"
    notification_type          = "ACTUAL"
    subscriber_email_addresses = [var.budget_email]
  }

  # On course to exceed the budget by month end. Needs some weeks of usage history before it can fire.
  notification {
    comparison_operator        = "GREATER_THAN"
    threshold                  = 100
    threshold_type             = "PERCENTAGE"
    notification_type          = "FORECASTED"
    subscriber_email_addresses = [var.budget_email]
  }
}
