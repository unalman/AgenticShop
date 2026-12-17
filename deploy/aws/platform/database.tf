# One PostgreSQL server for the three service databases, the same shape as docker-compose and kind.
# This creates the empty server only. The per-service databases and roles are created afterwards by a
# Job inside the cluster, because nothing outside the VPC can reach this server.

# Tells RDS which subnets it may use. RDS requires two zones even for a single instance.
resource "aws_db_subnet_group" "main" {
  name       = "agenticshop"
  subnet_ids = [for subnet in aws_subnet.private : subnet.id]
}

# The database's firewall. Its single rule names the cluster's security group rather than an address
# range: whatever carries that group may connect, whatever does not may not.
resource "aws_security_group" "database" {
  name        = "agenticshop-database"
  description = "PostgreSQL, reachable from the cluster only."
  vpc_id      = aws_vpc.main.id

  tags = { Name = "agenticshop-database" }
}

resource "aws_vpc_security_group_ingress_rule" "database_from_cluster" {
  security_group_id            = aws_security_group.database.id
  description                  = "PostgreSQL from the EKS nodes and their pods"
  referenced_security_group_id = aws_eks_cluster.main.vpc_config[0].cluster_security_group_id
  ip_protocol                  = "tcp"
  from_port                    = 5432
  to_port                      = 5432
}

resource "aws_db_instance" "main" {
  identifier = "agenticshop"

  engine         = "postgres"
  engine_version = "17" # Same major version as docker-compose; RDS picks and updates the minor one.
  instance_class = "db.t4g.micro"

  storage_type      = "gp3"
  allocated_storage = 20 # GB, the gp3 minimum.
  storage_encrypted = true

  # RDS generates this password and keeps it in Secrets Manager, so it is never in the code or the
  # Terraform state. It is for bootstrapping only; no service uses it.
  username                    = "agenticshop"
  manage_master_user_password = true

  db_subnet_group_name   = aws_db_subnet_group.main.name
  vpc_security_group_ids = [aws_security_group.database.id]
  publicly_accessible    = false

  # Learning-account choices. Production would use a standby in the second zone, longer backups, a
  # final snapshot and deletion protection.
  multi_az                = false
  backup_retention_period = 1
  skip_final_snapshot     = true
  deletion_protection     = false
}
