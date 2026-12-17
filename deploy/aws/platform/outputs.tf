output "vpc_id" {
  description = "Id of the network."
  value       = aws_vpc.main.id
}

output "public_subnets" {
  description = "Public subnets, for the EKS nodes."
  value       = { for key, subnet in aws_subnet.public : key => "${subnet.availability_zone} ${subnet.cidr_block}" }
}

output "private_subnets" {
  description = "Private subnets, for the database."
  value       = { for key, subnet in aws_subnet.private : key => "${subnet.availability_zone} ${subnet.cidr_block}" }
}

output "database_host" {
  description = "Private DNS name of PostgreSQL. It resolves to an address inside the VPC."
  value       = aws_db_instance.main.address
}

output "database_master_secret_arn" {
  description = "Where Secrets Manager keeps the master password. This is its address, not its value."
  value       = aws_db_instance.main.master_user_secret[0].secret_arn
}

output "kubeconfig_command" {
  description = "Points kubectl at this cluster."
  value       = "aws eks update-kubeconfig --name ${aws_eks_cluster.main.name} --region ${var.region} --profile agenticshop --alias agenticshop-aws"
}
