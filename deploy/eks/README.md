# AgenticShop on EKS

Runs the services on the cluster and database that [`../aws/platform`](../aws/platform/README.md) creates.

```powershell
$env:AWS_PROFILE = "agenticshop"
aws eks update-kubeconfig --name agenticshop --region eu-central-1 --profile agenticshop --alias agenticshop-aws
powershell -NoProfile -ExecutionPolicy Bypass -File deploy/eks/deploy.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File deploy/eks/smoke.ps1
```

`deploy.ps1` is safe to run again. `-Tag` picks another image version.

Delete the namespace **before** `terraform destroy`, or RabbitMQ's disk is left behind and billed:

```powershell
kubectl --context agenticshop-aws delete namespace agenticshop
```

## What differs from `deploy/kind`

| | kind | EKS |
|---|---|---|
| PostgreSQL | a pod | RDS, prepared by the `database-init` Job |
| Images | loaded from the laptop | pulled from ECR |
| Passwords | published placeholders | generated on the first deploy, kept only in the cluster |
| Disk | kind's `standard` class | an encrypted gp3 EBS disk |
| Access | host ports 5081-5083 | none from outside; `kubectl port-forward` only |

- **Nothing is exposed to the internet**, because the APIs have no authentication.
- **`init-databases.sh` is not the script compose uses.** The RDS master user is not a superuser, so the
  steps differ; the isolation it produces is the same.
- **The RDS master password is in the cluster only while `database-init` runs.** The script deletes it
  afterwards.
