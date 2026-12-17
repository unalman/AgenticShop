variable "region" {
  description = "AWS region for regional resources such as ECR. Budgets are account-wide."
  type        = string
  default     = "eu-central-1"
}

variable "budget_email" {
  description = "Address that receives budget alerts. Set it in terraform.tfvars, which is gitignored."
  type        = string

  validation {
    condition     = can(regex("^[^@\\s]+@[^@\\s]+\\.[^@\\s]+$", var.budget_email))
    error_message = "budget_email must be an e-mail address."
  }
}

variable "monthly_budget_usd" {
  description = "Monthly spend, in USD, that the alerts are measured against."
  type        = number
  default     = 10

  validation {
    condition     = var.monthly_budget_usd > 0
    error_message = "monthly_budget_usd must be greater than zero."
  }
}

variable "github_sub_prefix" {
  description = "GitHub OIDC subject prefix for this repository. Repositories created after 2026-07-15 use the immutable form with numeric owner/repository ids; verify with: gh api repos/unalman/AgenticShop/actions/oidc/customization/sub"
  type        = string
  default     = "repo:unalman@8218105/AgenticShop@1384010565"
}
