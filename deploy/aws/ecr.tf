locals {
  services = ["catalog", "stock", "ordering"]

  # Two images per service, as in deploy/kind: the API, and the EF migration bundle its Job runs.
  # The gateway is the exception — no database, no schema, so no bundle and a single image.
  repositories = toset(concat(
    flatten([
      for service in local.services : [service, "${service}-migrations"]
    ]),
    ["gateway"]
  ))
}

resource "aws_ecr_repository" "this" {
  for_each = local.repositories

  name = "agenticshop/${each.key}"

  # A pushed tag can never be repointed, so a tag always names one exact build.
  image_tag_mutability = "IMMUTABLE"

  # Lets `terraform destroy` remove a repository that still holds images. Right for a learning
  # account, where every image can be rebuilt from Git; wrong for production.
  force_delete = true

  image_scanning_configuration {
    scan_on_push = true
  }
}

# Storage is billed per GB-month, so old images are expired rather than kept forever.
resource "aws_ecr_lifecycle_policy" "this" {
  for_each = aws_ecr_repository.this

  repository = each.value.name

  policy = jsonencode({
    rules = [
      {
        rulePriority = 1
        description  = "Expire untagged images after one day"
        selection = {
          tagStatus   = "untagged"
          countType   = "sinceImagePushed"
          countUnit   = "days"
          countNumber = 1
        }
        action = { type = "expire" }
      },
      {
        rulePriority = 2
        description  = "Keep the five most recent tagged images"
        selection = {
          tagStatus      = "tagged"
          tagPatternList = ["*"]
          countType      = "imageCountMoreThan"
          countNumber    = 5
        }
        action = { type = "expire" }
      },
    ]
  })
}
