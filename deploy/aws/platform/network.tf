data "aws_availability_zones" "available" {
  state = "available"

  # Leaves out Local Zones, which do not support everything a region's own zones do.
  filter {
    name   = "opt-in-status"
    values = ["opt-in-not-required"]
  }
}

locals {
  # Two zones is the minimum that both EKS and an RDS subnet group accept.
  zones = { a = 0, b = 1 }
}

resource "aws_vpc" "main" {
  cidr_block = var.vpc_cidr

  # Lets resources inside find each other, and RDS, by DNS name.
  enable_dns_support   = true
  enable_dns_hostnames = true

  tags = { Name = "agenticshop" }
}

# -------------------------------------------------------------------------------------------
# Public subnets: for the EKS nodes.
# -------------------------------------------------------------------------------------------

# The VPC's door to the internet. On its own it opens nothing; a route has to point at it.
resource "aws_internet_gateway" "main" {
  vpc_id = aws_vpc.main.id

  tags = { Name = "agenticshop" }
}

# Nodes sit here, not in private subnets, only to avoid paying for a NAT gateway: they need a way out
# to pull images. A public address does not make a node reachable; its security group decides that.
# Production would use private subnets with a NAT gateway.
# The elb tag is the AWS Load Balancer Controller's subnet discovery: it places internet-facing
# ALBs only in subnets tagged kubernetes.io/role/elb=1, and fails the Ingress reconcile without one.
resource "aws_subnet" "public" {
  for_each = local.zones

  vpc_id                  = aws_vpc.main.id
  availability_zone       = data.aws_availability_zones.available.names[each.value]
  cidr_block              = cidrsubnet(var.vpc_cidr, 4, each.value)
  map_public_ip_on_launch = true

  tags = {
    Name                     = "agenticshop-public-${each.key}"
    "kubernetes.io/role/elb" = "1"
  }
}

# This route is the whole difference between a public and a private subnet.
resource "aws_route_table" "public" {
  vpc_id = aws_vpc.main.id

  route {
    cidr_block = "0.0.0.0/0"
    gateway_id = aws_internet_gateway.main.id
  }

  tags = { Name = "agenticshop-public" }
}

resource "aws_route_table_association" "public" {
  for_each = aws_subnet.public

  subnet_id      = each.value.id
  route_table_id = aws_route_table.public.id
}

# -------------------------------------------------------------------------------------------
# Private subnets: for the database.
# -------------------------------------------------------------------------------------------

resource "aws_subnet" "private" {
  for_each = local.zones

  vpc_id            = aws_vpc.main.id
  availability_zone = data.aws_availability_zones.available.names[each.value]
  # Offset by 8, so the private ranges occupy the upper half of the VPC.
  cidr_block = cidrsubnet(var.vpc_cidr, 4, each.value + 8)

  tags = { Name = "agenticshop-private-${each.key}" }
}

# No route to the internet, in or out: only the implicit route between addresses inside the VPC.
resource "aws_route_table" "private" {
  vpc_id = aws_vpc.main.id

  tags = { Name = "agenticshop-private" }
}

resource "aws_route_table_association" "private" {
  for_each = aws_subnet.private

  subnet_id      = each.value.id
  route_table_id = aws_route_table.private.id
}

# -------------------------------------------------------------------------------------------
# Every VPC comes with a default security group that lets its members talk to each other freely.
# Declaring it with no rules empties it, so a resource created without naming a group gets no access
# instead of silent access. RDS and EKS bring their own groups.
# -------------------------------------------------------------------------------------------
resource "aws_default_security_group" "default" {
  vpc_id = aws_vpc.main.id

  tags = { Name = "agenticshop-default-unused" }
}
