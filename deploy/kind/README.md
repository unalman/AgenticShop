# AgenticShop on local Kubernetes (kind)

The MVP deployed to a local [kind](https://kind.sigs.k8s.io/) cluster — Kubernetes nodes running as
Docker containers with a real kubelet, the CI/conformance-standard local cluster. This is the first leg
of Phase 4; the second leg deploys the same shape to AWS EKS.

## Run it

From the repository root, in a fresh terminal (Docker running, `kind`, `kubectl` and `helm` installed):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File deploy/kind/deploy.ps1   # build + load + platform + Helm release
powershell -NoProfile -ExecutionPolicy Bypass -File deploy/kind/smoke.ps1    # end-to-end order flow
```

`deploy.ps1` is idempotent: it creates the cluster if absent, installs ingress-nginx, rebuilds and
reloads the images, applies the platform raw, then `helm upgrade --install`s the app release —
migration hooks complete before the Deployments apply, and `--rollback-on-failure` returns a failed
rollout to the previous release. Teardown: `kind delete cluster --name agenticshop`.

The front door is the ingress: **`http://agenticshop.localhost/api/v1/products`** — one rule hands
every `/api/v1` request to the gateway, which splits the three service prefixes.
`*.localhost` needs no hosts-file edits, but be precise about who resolves it (measured 2026-12-19):
**curl and browsers special-case `.localhost` to loopback themselves**, and Linux's resolver does
too — the Windows OS resolver does *not*, so `ping` and .NET clients (`Invoke-WebRequest`) fail on
the name; use curl or a browser. ingress-nginx routes by the Host header. The NodePort side door still works and bypasses the
gateway: services reach the
host on the same ports compose uses — **5081 Catalog, 5082 Stock, 5083 Ordering** — so `http/*.http`
works unchanged. Port mappings apply only at cluster creation, so a cluster made before the ingress
must be deleted once to gain host port 80.

## What is deployed

| Workload | Kind | Why this kind |
|---|---|---|
| Postgres | StatefulSet + PVC | durable data; one instance, three databases, per-service non-superuser roles (`init-dbs.sh` reused as a ConfigMap) |
| RabbitMQ | StatefulSet + PVC | durable queues survive a restart; no management plugin |
| Catalog / Stock / Ordering | Deployment + NodePort Service | stateless APIs; state lives in Postgres |
| Gateway | Deployment + ClusterIP Service | the app-tier front door (YARP): routes `/api/v1` to the three Services; no database, no auth of its own — tokens pass through |
| per-service migration | Job as a Helm hook | applies the schema before the service starts; re-runs idempotently on upgrade and rollback |
| ingress-nginx | upstream Deployment + Service, applied by `deploy.ps1` | the front door for `agenticshop.localhost`; not part of the app release, so it survives a `helm rollback` |
| the front door | Ingress in the Helm chart | one rule: `/api/v1` → the gateway Service |

## The app release is Helm-managed

`deploy/helm/agenticshop` (here `values-kind.yaml`, on EKS `values-aws.yaml`) owns the three service
Deployments plus the gateway's, their Services, the migration hooks and the Ingress. The platform above stays raw for two reasons:
hooks run *before* the release's main resources, so Postgres and RabbitMQ must already be up; and
secrets never enter Helm's release metadata. Release history and rollback:

```powershell
helm history agenticshop -n agenticshop
helm rollback agenticshop <REVISION> -n agenticshop --wait   # re-runs the migration hooks; idempotent
```

One-time transition: a cluster deployed before the chart carries raw app resources without Helm
ownership metadata, and the first `helm install` fails on them. Delete the old app Deployments,
Services and Jobs once; from then on the release owns them.

## The concepts, and why each choice

**Namespace** (`agenticshop`) groups every resource so the whole MVP lists/deletes as a unit. It is a
naming scope, not a security boundary — isolation would need RBAC/NetworkPolicy, neither in this MVP.

**Secret vs ConfigMap.** Credentials (DB passwords, broker URL) are Secrets; the Postgres init script is
a ConfigMap. Both inject as env vars or volumes. The values here are the **same published local-only
placeholders as `.env.example`** — not real secrets. A real deployment supplies them from a secret store.

**StatefulSet vs Deployment.** Postgres and RabbitMQ need durable storage and stable identity, so they
are StatefulSets with a `volumeClaimTemplates` PVC (kind's `standard` local-path StorageClass). The APIs
are interchangeable and ephemeral, so they are Deployments.

**Service DNS.** Each workload gets a stable cluster-internal name (`postgres`, `rabbitmq`, `catalog`).
A pod's IP changes when it is rescheduled; the Service name does not. Connection strings use `Host=postgres`,
Ordering calls `http://catalog:8080` — the *container* port, not the host-published 5081.

**Migration Job, and why Production needs it.** `AGENTS.md` §4.4 confines `MigrateAsync()` to Development,
so a Production container does **not** create its own schema. `docker/Dockerfile.migrations` builds an
**EF Core migration bundle** — a self-contained executable that applies migrations without the SDK and
without touching the startup guard. A Kubernetes **Job** runs it once, to completion, before the Deployment
rolls out — a Helm `pre-install`/`pre-upgrade`/`pre-rollback` hook, so the ordering holds on upgrades and
rollbacks too. Two measured gotchas:
- The bundle **re-runs the app's design-time host** at startup, so `Program.cs`'s startup validation fires
  *before* `--connection` is applied. The Job must inject the real config key `ConnectionStrings__<Service>`
  as an env var (and, for Stock/Ordering, `RabbitMq__Url` and Ordering's `Services__Catalog__BaseUrl`).
- The bundle image carries the base `appsettings.json` so the Replay/OrderTimeout bounds validation finds
  them. That file holds no connection string and no secret by design (§7).

**Probes — liveness ≠ readiness.** Liveness is `tcpSocket` (is the process listening?), readiness is
`httpGet /health` (the service's own database check). `/health` is deliberately **not** used for liveness:
it includes the DB check, so a Postgres outage would restart the pod — which a restart cannot fix. A
`startupProbe` gives the boot a bounded grace. Ordering also exposes `/health/ready` (probes Catalog), but
K8s readiness uses `/health`, not `/health/ready`: gating traffic on a downstream would pull Ordering out
of rotation for an outage it can partially survive (reads and 202 placements still work). `/health/ready`
stays an operator signal.

**NodePort + extraPortMappings.** A kind node is a container, so a NodePort inside it is not reachable from
the host. `kind-config.yaml` maps host 5081-5083 → node 30081-30083, and host 80 → node 80 where
ingress-nginx listens via `hostPort`. Each Service is `type: NodePort`, giving both cluster DNS and host
access. 443 is deliberately unmapped — TLS is deferred until a domain exists. Mappings apply only at
cluster creation, so a cluster predating the port-80 entry must be deleted once.

## Authentication

Every API now requires a bearer token except Catalog reads and the health endpoints. Catalog writes
and all of Stock need the `admin` group; Ordering placement needs any signed-in user, and an order is
readable only by its owner (the token's `sub`). The cluster runs Production with the same published
`local_only_` HS256 key as the Development files — a local convenience, not a real deployment; each
service logs one startup warning saying so.

Mint a token for manual requests (`http/*.http`):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/new-dev-token.ps1 -Admin
```

`smoke.ps1` mints its own admin token when `-Token` is absent, and ends by emitting the ids it
created (`ProductId`, `OrderId`, `IdempotencyKey`) as its only output-stream object — the EKS smoke
captures that object to delete its rows afterwards; a standalone kind run leaves them in the local
database.

## What this MVP deliberately does not have

No mTLS, no TLS (the ingress is HTTP-only until a domain exists), no caching at the gateway
(deferred until a need is measured). The front door **does** rate-limit: 429 above 100 requests per
minute per client IP, resolved through nginx's `X-Forwarded-For` (`docs/DECISIONS.md` → "Rate
limiting at the gateway"); the NodePort side doors deliberately do not — they bypass the gateway,
which is how you tell a limiter rejection from a service problem. One Postgres
instance, not three. `AllowedHosts` is still `*`. These are the next Phase 4 steps.
