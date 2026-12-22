# AgenticShop on EKS

Runs the services on the cluster and database that [`../aws/platform`](../aws/platform/README.md) creates.

```powershell
$env:AWS_PROFILE = "agenticshop"
aws eks update-kubeconfig --name agenticshop --region eu-central-1 --profile agenticshop --alias agenticshop-aws
powershell -NoProfile -ExecutionPolicy Bypass -File deploy/eks/deploy.ps1 -Tag (git rev-parse --short HEAD)
powershell -NoProfile -ExecutionPolicy Bypass -File deploy/eks/smoke.ps1
```

`deploy.ps1` is safe to run again. **`-Tag` is required** — the first 7 characters of a commit whose
images CI published to ECR (every push to `main` that passes CI gets its seven images). Without it the
script stops at once, before any AWS or kubectl call. ECR's lifecycle keeps the **five most recent
tagged images** per repository, so only the five newest published commits can be deployed; an older
tag is gone and must be rebuilt by hand ([`../aws/README.md`](../aws/README.md) §4).

The app release — Deployments, Services, migration hooks, the `auth-config` ConfigMap and the
`Ingress` — is the Helm chart `deploy/helm/agenticshop` with `values-aws.yaml`; registry, tag and the
Cognito values are passed with `--set` at deploy time, so no account id or stale default is committed.
The platform steps (namespace, secrets, logging agent, database-init, RabbitMQ) and the AWS Load
Balancer Controller (official chart, version pinned in the script and matched by the IAM policy in
`deploy/aws/platform/lb_controller.tf` — bump the two together) stay script-managed. Release history
and rollback:

```powershell
helm history agenticshop -n agenticshop
helm rollback agenticshop <REVISION> -n agenticshop --wait   # re-runs the migration hooks; idempotent
```

Delete the namespaces **before** `terraform destroy`, or RabbitMQ's disk is left behind and billed
(the `logging` namespace has no disk, but its DaemonSet should go while the cluster can still delete
it cleanly):

```powershell
kubectl --context agenticshop-aws delete namespace agenticshop logging
```

## What differs from `deploy/kind`

| | kind | EKS |
|---|---|---|
| PostgreSQL | a pod | RDS, prepared by the `database-init` Job |
| Images | loaded from the laptop | pulled from ECR |
| Passwords | published placeholders | generated on the first deploy, kept only in the cluster |
| Disk | kind's `standard` class | an encrypted gp3 EBS disk |
| Access | host ports 5081-5083 and `agenticshop.localhost` via ingress-nginx → gateway | one internet-facing ALB → gateway; `kubectl port-forward` also works |
| Authentication | the same published `local_only_` HS256 key as Development | Cognito RS256, issuer/client from the `auth-config` ConfigMap |

- **The APIs are reachable from the internet** — deliberately, since the ingress task: one
  internet-facing ALB routes the whole `/api/v1` prefix to the gateway, which splits it across the
  three Services (`deploy.ps1` prints the ALB's DNS name once provisioned). Every route answers 401 without
  a Cognito token; Catalog reads are public by design. `/health` is not routed. The listener is
  HTTP:80 — **TLS is deferred until a domain exists**, so tokens cross the internet unencrypted; a
  real limitation, recorded in `docs/DECISIONS.md` → "A real ingress: nginx on kind, an
  internet-facing ALB on EKS". The gateway validates nothing itself (pass-through, → "A YARP
  gateway"); the 401s are the services'. It does rate-limit: **429 above 100 requests/minute per
  client IP**, resolved through the ALB's `X-Forwarded-For` (the VPC CIDR is the trust list;
  `docs/DECISIONS.md` → "Rate limiting at the gateway"). `kubectl port-forward` remains for
  bypassing the ingress — and the limiter, which is deliberate.
- **`init-databases.sh` is not the script compose uses.** The RDS master user is not a superuser, so the
  steps differ; the isolation it produces is the same.
- **The RDS master password is in the cluster only while `database-init` runs.** The script deletes it
  afterwards.

## Authentication

Catalog reads and the health endpoints are public; Catalog writes and all of Stock need the Cognito
`admin` group; Ordering placement needs any signed-in user, and an order is readable only by its owner
(the token's `sub`). The services read `Auth__Issuer`/`Auth__ClientId` from the `auth-config` ConfigMap
the Helm chart renders — `deploy.ps1` passes the `deploy/aws` Terraform outputs to it with `--set`.
Cognito lives there, not in
`platform`, so users survive a platform destroy. No signing key is ever deployed: the services
validate Cognito's RS256 tokens against the issuer's metadata.

**Which tag to deploy.** CI publishes every `main` commit that passes the tests, tagged with its
first 7 characters; `git rev-parse --short HEAD` names the newest one. Images tagged `488ce10`
predate authentication — never deploy them. `smoke.ps1` creates a temporary Cognito user with a random password, adds it to `admin`,
signs it in with `admin-initiate-auth`, sends the access token, and deletes the user in `finally` —
also after a failure. Neither the token nor the password is printed. A completed run also deletes
the rows it created — product, stock, order and the outbox/inbox records the message flow left
behind — through a short-lived `postgres:17-alpine` pod that mounts the services' own database
secrets and deletes as each service's role. A run that fails partway cannot know all its ids, so it
warns instead of guessing.

## Finding a failed request

Logs live in CloudWatch, not in the pods: the services write JSON to stdout, a Fluent Bit DaemonSet
(`logging.yaml`, namespace `logging`) ships every line to `/agenticshop/services`, and the lines
survive the pod. `deploy.ps1` starts the agent before the migration Jobs, so their output is captured
too. The log group belongs to the platform, so destroying the platform deletes the logs.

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
