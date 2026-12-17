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
