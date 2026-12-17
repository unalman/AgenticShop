variable "region" {
  description = "AWS region. Must match deploy/aws, where the images are."
  type        = string
  default     = "eu-central-1"
}

variable "vpc_cidr" {
  description = "Private address range of the network. A /16 holds 65,536 addresses."
  type        = string
  default     = "10.0.0.0/16"

  validation {
    condition     = can(cidrsubnet(var.vpc_cidr, 4, 15)) && endswith(var.vpc_cidr, "/16")
    error_message = "vpc_cidr must be a /16 IPv4 range, such as 10.0.0.0/16."
  }
}

variable "alert_email" {
  description = "Address that receives alarm emails. Null creates no subscription. Set it in terraform.tfvars (gitignored); AWS sends a confirmation link the recipient must click."
  type        = string
  default     = null
  nullable    = true
}
