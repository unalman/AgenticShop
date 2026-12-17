terraform {
  required_version = ">= 1.9"

  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 6.0"
    }
  }

  # No backend block, so state is a local file. Enough for one person on one machine; a team, or
  # applying from CI, needs a shared backend with locking (S3).
}

# No credentials here, by design. The provider reads them from the environment; see README.md.
provider "aws" {
  region = var.region

  default_tags {
    tags = {
      Project   = "agenticshop"
      ManagedBy = "terraform"
    }
  }
}
