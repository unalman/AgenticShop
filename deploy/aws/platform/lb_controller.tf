# The AWS Load Balancer Controller's identity. The controller itself is installed into the cluster
# by deploy/eks/deploy.ps1 (its official Helm chart) — Terraform owns only the AWS side, keeping
# the project's split: Terraform never touches the cluster lifecycle.
#
# The role shape copies logging.tf's fluent_bit: EKS Pod Identity, one named service account,
# no OIDC provider resource, no keys in the cluster. The namespace/service-account pair must match
# the Helm chart's defaults exactly (kube-system / aws-load-balancer-controller) — an association
# for any other name leaves the controller with no credentials and every ELB call denied.

resource "aws_iam_role" "lb_controller" {
  name = "agenticshop-lb-controller"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect    = "Allow"
      Action    = ["sts:AssumeRole", "sts:TagSession"]
      Principal = { Service = "pods.eks.amazonaws.com" }
    }]
  })
}

# The official policy, verbatim, for the pinned controller version — fetched from
# https://raw.githubusercontent.com/kubernetes-sigs/aws-load-balancer-controller/v3.8.0/docs/install/iam_policy.json
# (the version deploy/eks/deploy.ps1 installs). Do not hand-edit; re-fetch when the chart is bumped.
resource "aws_iam_role_policy" "lb_controller" {
  name   = "aws-load-balancer-controller"
  role   = aws_iam_role.lb_controller.id
  policy = file("${path.module}/lb_controller_iam_policy.json")
}

resource "aws_eks_pod_identity_association" "lb_controller" {
  cluster_name    = aws_eks_cluster.main.name
  role_arn        = aws_iam_role.lb_controller.arn
  namespace       = "kube-system"
  service_account = "aws-load-balancer-controller"

  depends_on = [aws_eks_addon.pod_identity]
}
