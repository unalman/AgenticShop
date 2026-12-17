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

## Finding a failed request

Logs live in CloudWatch, not in the pods: the services write JSON to stdout, a Fluent Bit DaemonSet
(`logging.yaml`, namespace `logging`) ships every line to `/agenticshop/services`, and the lines
survive the pod. `deploy.ps1` starts the agent before the migration Jobs, so their output is captured
too. Nothing here has been applied to AWS yet — the code is written and verified locally.

In the CloudWatch console, open **Logs Insights** and select `/agenticshop/services`.

Errors, newest first:

```
fields @timestamp, Service, message, CorrelationId, @x
| filter level in ["Error", "Fatal"]
| sort @timestamp desc
| limit 50
```

One request across all three services — paste the `X-Correlation-Id` from the response:

```
fields @timestamp, Service, message, StatusCode
| filter CorrelationId = "00c88bdfbd4cd774f43397042d174b6d"
| sort @timestamp asc
```

The id is the W3C trace id, so one value joins Ordering's placement, its Catalog call and Stock's
consumer work. Information lines carry no `level` field — the formatter omits the level below Error —
so the first query matches only the lines that have one.

Healthy `/health` probes are dropped by the agent: Kubernetes probes every five seconds and a 200 says
nothing. A failing probe still arrives, so a 503 on `/health` is findable. RabbitMQ's plain-text lines
pass through unparsed in the `log` field.

Alarms: any Error or Fatal within five minutes, and RDS free storage below 2 GB, both email the
address in `alert_email` (see [`../aws/platform/README.md`](../aws/platform/README.md)). The
`agenticshop` dashboard shows errors over time, requests by service and status, and RDS CPU and
connections.
