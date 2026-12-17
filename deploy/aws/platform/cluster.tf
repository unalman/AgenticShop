# A managed Kubernetes cluster. AWS runs the control plane (API server, scheduler, etcd); the nodes are
# ordinary EC2 machines in this account. What runs inside the cluster stays in kubectl manifests.

# -------------------------------------------------------------------------------------------
# Control plane
# -------------------------------------------------------------------------------------------

# The identity the control plane uses to act in this account, for example to attach network interfaces.
resource "aws_iam_role" "cluster" {
  name = "agenticshop-eks-cluster"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect    = "Allow"
      Action    = "sts:AssumeRole"
      Principal = { Service = "eks.amazonaws.com" }
    }]
  })
}

resource "aws_iam_role_policy_attachment" "cluster" {
  role       = aws_iam_role.cluster.name
  policy_arn = "arn:aws:iam::aws:policy/AmazonEKSClusterPolicy"
}

resource "aws_eks_cluster" "main" {
  name     = "agenticshop"
  role_arn = aws_iam_role.cluster.arn
  version  = "1.36"

  # Without this, a version past standard support silently moves to extended support, at six times the
  # hourly price.
  upgrade_policy {
    support_type = "STANDARD"
  }

  # Whoever runs the first apply becomes the cluster administrator.
  access_config {
    authentication_mode                         = "API"
    bootstrap_cluster_creator_admin_permissions = true
  }

  vpc_config {
    subnet_ids = [for subnet in aws_subnet.public : subnet.id]

    # The Kubernetes API answers on the internet so kubectl works from a laptop, but every call must be
    # signed by an IAM identity the cluster knows. Nodes use the private address.
    endpoint_public_access  = true
    endpoint_private_access = true
  }

  depends_on = [aws_iam_role_policy_attachment.cluster]
}

# -------------------------------------------------------------------------------------------
# Nodes
# -------------------------------------------------------------------------------------------

resource "aws_iam_role" "node" {
  name = "agenticshop-eks-node"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect    = "Allow"
      Action    = "sts:AssumeRole"
      Principal = { Service = "ec2.amazonaws.com" }
    }]
  })
}

resource "aws_iam_role_policy_attachment" "node" {
  for_each = toset([
    "AmazonEKSWorkerNodePolicy",          # join the cluster
    "AmazonEKS_CNI_Policy",               # give pods addresses from the VPC
    "AmazonEC2ContainerRegistryPullOnly", # pull images from ECR
  ])

  role       = aws_iam_role.node.name
  policy_arn = "arn:aws:iam::aws:policy/${each.value}"
}

# The nodes get the security group EKS creates for the cluster. It admits traffic only from its own
# members, so their public addresses do not make them reachable.
resource "aws_eks_node_group" "main" {
  cluster_name    = aws_eks_cluster.main.name
  node_group_name = "main"
  node_role_arn   = aws_iam_role.node.arn
  subnet_ids      = [for subnet in aws_subnet.public : subnet.id]

  ami_type = "AL2023_x86_64_STANDARD" # The images are built for amd64.

  # The free account plan allows only a few instance types. This one holds at most 11 pods, system pods
  # included, which is why there are two.
  instance_types = ["t3.small"]
  disk_size      = 20

  scaling_config {
    min_size     = 2
    desired_size = 2
    max_size     = 2
  }

  depends_on = [aws_iam_role_policy_attachment.node]
}

# -------------------------------------------------------------------------------------------
# Disks for pods. RabbitMQ asks for a persistent volume; this driver answers by creating an EBS disk.
# -------------------------------------------------------------------------------------------

# Hands an IAM role to one named service account, instead of to everything running on a node.
resource "aws_eks_addon" "pod_identity" {
  cluster_name = aws_eks_cluster.main.name
  addon_name   = "eks-pod-identity-agent"

  depends_on = [aws_eks_node_group.main]
}

resource "aws_iam_role" "ebs_csi" {
  name = "agenticshop-ebs-csi"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect    = "Allow"
      Action    = ["sts:AssumeRole", "sts:TagSession"]
      Principal = { Service = "pods.eks.amazonaws.com" }
    }]
  })
}

resource "aws_iam_role_policy_attachment" "ebs_csi" {
  role       = aws_iam_role.ebs_csi.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AmazonEBSCSIDriverPolicy"
}

resource "aws_eks_addon" "ebs_csi" {
  cluster_name = aws_eks_cluster.main.name
  addon_name   = "aws-ebs-csi-driver"

  # One controller instead of two, to save a pod slot on small nodes.
  configuration_values = jsonencode({ controller = { replicaCount = 1 } })

  pod_identity_association {
    role_arn        = aws_iam_role.ebs_csi.arn
    service_account = "ebs-csi-controller-sa"
  }

  depends_on = [aws_eks_addon.pod_identity, aws_iam_role_policy_attachment.ebs_csi]
}
