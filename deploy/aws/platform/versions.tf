# A separate root module from deploy/aws, with its own state. Everything that will cost money by the
# hour belongs here, so `terraform destroy` in this folder ends the spending and leaves the images and
# the budget alert in place.
terraform {
  required_version = ">= 1.9"

  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 6.0"
    }
  }
}

provider "aws" {
  region = var.region

  default_tags {
    tags = {
      Project   = "agenticshop"
      ManagedBy = "terraform"
    }
  }
}
