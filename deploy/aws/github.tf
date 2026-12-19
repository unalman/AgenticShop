# GitHub Actions publishes the six images to ECR: every push to main that passes CI gets its images,
# tagged with the first 7 characters of the commit. The credentials are short-lived, obtained over
# OIDC — no AWS key is stored in GitHub, and nothing here can deploy anything.

# -------------------------------------------------------------------------------------------
# The OIDC provider
# -------------------------------------------------------------------------------------------

# GitHub's token issuer, trusted by this account. The audience is the one AWS STS expects; the
# thumbprint is omitted because provider 6.x accepts that — IAM retrieves GitHub's root CA itself.
resource "aws_iam_openid_connect_provider" "github" {
  url            = "https://token.actions.githubusercontent.com"
  client_id_list = ["sts.amazonaws.com"]
}

# -------------------------------------------------------------------------------------------
# The role, and who may assume it
# -------------------------------------------------------------------------------------------

# Only a workflow on main of this repository may assume it. Both conditions are StringEquals, and
# there is no wildcard anywhere: a pull request, a fork, or another branch must not be able to push.
#
# The sub is NOT the form most examples show. Repositories created after 2026-07-15 use GitHub's
# immutable subject, with the numeric owner and repository ids:
#   repo:unalman@8218105/AgenticShop@1384010565:ref:refs/heads/main
# `repo:unalman/AgenticShop:...` would never match, and the only symptom is "Not authorized to
# perform sts:AssumeRoleWithWebIdentity". Verified against the repository itself with
# `gh api repos/unalman/AgenticShop/actions/oidc/customization/sub` (sub_claim_prefix).
resource "aws_iam_role" "github_publish" {
  name                 = "agenticshop-github-publish"
  max_session_duration = 3600

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect    = "Allow"
      Action    = "sts:AssumeRoleWithWebIdentity"
      Principal = { Federated = aws_iam_openid_connect_provider.github.arn }
      Condition = {
        StringEquals = {
          "token.actions.githubusercontent.com:aud" = "sts.amazonaws.com"
          "token.actions.githubusercontent.com:sub" = "${var.github_sub_prefix}:ref:refs/heads/main"
        }
      }
    }]
  })
}

# Push-only, and only to the seven repositories. GetAuthorizationToken is the one action AWS offers
# no narrower resource for, so it alone sits on *. No delete action, no ecr:*, nothing outside ECR:
# a compromised workflow can add images, not remove or read anything else.
resource "aws_iam_role_policy" "github_publish" {
  name = "ecr-publish"
  role = aws_iam_role.github_publish.id

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Effect   = "Allow"
        Action   = "ecr:GetAuthorizationToken"
        Resource = "*"
      },
      {
        Effect = "Allow"
        Action = [
          "ecr:BatchCheckLayerAvailability",
          "ecr:InitiateLayerUpload",
          "ecr:UploadLayerPart",
          "ecr:CompleteLayerUpload",
          "ecr:PutImage",
          "ecr:BatchGetImage",
          "ecr:DescribeImages",
        ]
        Resource = [for repository in aws_ecr_repository.this : repository.arn]
      },
    ]
  })
}
