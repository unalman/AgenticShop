output "region" {
  description = "Region the repositories live in."
  value       = var.region
}

output "registry" {
  description = "Registry host, for docker login."
  value       = split("/", aws_ecr_repository.this["catalog"].repository_url)[0]
}

output "repository_urls" {
  description = "Image name to repository URL."
  value       = { for name, repository in aws_ecr_repository.this : name => repository.repository_url }
}

output "auth_issuer" {
  description = "Cognito issuer URL — Auth:Issuer for the services."
  value       = "https://cognito-idp.${var.region}.amazonaws.com/${aws_cognito_user_pool.main.id}"
}

output "auth_client_id" {
  description = "App client id — Auth:ClientId for the services."
  value       = aws_cognito_user_pool_client.main.id
}

output "user_pool_id" {
  description = "The user pool id, for admin API calls (create user, add to group)."
  value       = aws_cognito_user_pool.main.id
}

output "github_publish_role_arn" {
  description = "Role the CI publish job assumes over OIDC. Store it as the GitHub secret AWS_PUBLISH_ROLE_ARN — it contains the account id, which is why it is a secret even though the role itself is not."
  value       = aws_iam_role.github_publish.arn
}
