# Task 5: A real ingress — one front door per environment

The design below is decided. Implement it, verify it, report. If something here contradicts the code or
cannot work, stop and say so instead of choosing a different design.

## Rules for this task

- Read `AGENTS.md`, `docs/DECISIONS.md` → "Helm for the app release", `deploy/kind/kind-config.yaml`,
  `deploy/kind/deploy.ps1`, `deploy/eks/deploy.ps1`, `deploy/aws/platform/logging.tf` (the Pod Identity
  pattern this task copies) and both deploy READMEs first.
- The project owner has approved this work, including its one irreversible posture change: **on EKS the
  APIs become reachable from the internet** (internet-facing ALB), which Task 2's authentication earned.
  It unblocks the roadmap's "a real ingress" item. YARP, mTLS, service discovery, load/chaos and
  **TLS termination** (no domain, no ACM certificate) stay deferred. Nothing else is lifted.
- **No C# file changes.** This task is chart, manifests, Terraform, scripts, CI and docs. The
  642-test baseline must stay green.
- `helm` and `kubectl` against the **kind** cluster are fine. **Never touch the EKS cluster unless the
  owner has applied the platform and approved that leg.** Never run `terraform apply`/`destroy`,
  `docker push`, `gh secret set` or `git commit`.
- Never print, copy or commit the AWS account id, registry URLs containing it, or any non-placeholder
  credential. The repository is public.
- Do not touch `.vscode/`, `scratch/` or `.env`. Do not weaken a test to make it pass.

## Goal

Give each environment one real entry point instead of per-service ports or tunnels, keeping the
project's layer split: **Terraform owns AWS resources (the controller's IAM role), scripts own the
platform (the controller installation), the Helm chart owns the app release (the `Ingress` object).**

```text
kind: browser/curl -> http://<svc>.localhost:80 -> ingress-nginx -> Service:8080
EKS:  internet      -> http://<alb-dns>/api/v1/... -> AWS LB Controller's ALB -> Service:8080
```

Route facts this design rests on (verified): the three services' groups are `/api/v1/products`,
`/api/v1/stock`, `/api/v1/orders` — disjoint, so one ALB can path-route them. `/health` is identical
in all three and stays **off** the ingress (probes are cluster-internal; publishing health is not a
goal). Catalog reads are `AllowAnonymous` by design, so `GET /api/v1/products` through the ingress
returns 200 without a token and `GET /api/v1/stock/...` returns 401 — that pair is the ingress's own
smoke assertion.

## Decisions

| Question | Decision | Why |
|---|---|---|
| kind controller | **ingress-nginx**, official kind provider manifest, version pinned at implementation (look up the current stable controller tag; never from memory) | The kind project's own documented choice; host-based routing on `*.localhost` needs no hosts-file edits (Windows 10+ and Linux resolve it to 127.0.0.1) |
| EKS controller | **AWS Load Balancer Controller** → an internet-facing **ALB** | The industry standard on EKS; teaches the real AWS integration (ALB, IP targets, Pod Identity) |
| Exposure | **internet-facing** (owner decided 2026-12-18) | An internal ALB would still need port-forward and defeat the purpose. Auth (Task 2) is in place; Catalog reads were always public by design |
| Controller IAM | **EKS Pod Identity**, copying `logging.tf`'s `fluent_bit` role shape (`pods.eks.amazonaws.com` principal + `aws_eks_pod_identity_association` for `kube-system`/`aws-load-balancer-controller`), with the **official** controller policy JSON fetched for the pinned chart version | Consistent with the two existing roles (EBS CSI, Fluent Bit); no OIDC provider resource, no keys in the cluster |
| Controller install | **Scripts, not Terraform**: kind `deploy.ps1` `kubectl apply`s the pinned ingress-nginx manifest; EKS `deploy.ps1` `helm upgrade --install`s the official chart `eks/aws-load-balancer-controller` **3.8.0** from `aws.github.io/eks-charts` into `kube-system`, before the app release (measured: the `oci://public.ecr.aws/eks/...` path serves no tags, so the classic repo is the install source) | Terraform stays AWS-resources-only and never touches the cluster lifecycle; third-party controllers ship official install artefacts — vendoring their YAML into this repo would fork it |
| `Ingress` object | **In the Helm chart** (`templates/ingress.yaml`), values-driven, one object named `agenticshop` | It changes per environment exactly like the Deployments do; the chart already owns the app release |
| Routing shape | kind: **host-based** — `catalog.localhost`, `stock.localhost`, `ordering.localhost`, path `/`. EKS: **path-based** — one rule with no host, the three `/api/v1/...` prefixes | kind has no DNS name to path-split; the ALB has no domain to host-split. The values express it: per-service `ingress.hosts` present → host mode; empty → path mode |
| TLS | **Deferred with the domain** — HTTP:80 listeners only, kind maps host port 80 only (no 443) | No domain → no ACM/Let's Encrypt certificate. A self-signed cert teaches nothing the deferred item won't teach better |
| kind NodePorts | **Stay** (5081–5083 + `extraPortMappings`, `http/*.http` and both smokes unchanged) | Minimal scope: the ingress *adds* the front door; it does not rip out the working side door in the same task |
| EKS smoke | **Unchanged** (port-forward) | The ALB is proven by direct assertions (`GET` products → 200, stock → 401, order placement with a real token through the ALB URL) in the live-verification run; rewiring smoke.ps1's transport is scope creep |

## 1. Helm chart: `templates/ingress.yaml`

- Values: `ingress.enabled` (default **false** in `values.yaml`), `ingress.className`,
  `ingress.annotations` (map, default `{}`), `ingress.hosts` (per-service map, default `{}`).
- `values-kind.yaml`: `enabled: true`, `className: nginx`, the three `<svc>.localhost` hosts.
- `values-aws.yaml`: `enabled: true`, `className: alb`, annotations
  `alb.ingress.kubernetes.io/scheme: internet-facing` and `alb.ingress.kubernetes.io/target-type: ip`,
  `hosts: {}`.
- Template: when any host is set → one rule per service (`host`, path `/`, `pathType: Prefix`, backend
  `port.number: 8080`); when hosts are empty → a single rule, no host, the three fixed `/api/v1/...`
  prefixes mapped to their services. No other knobs — resist generalising into an ingress DSL.
- `NOTES.txt`: print the access shape per environment (kind `http://catalog.localhost/...`; EKS
  `kubectl get ingress -n agenticshop` for the ALB DNS name) and keep the rollback line.

## 2. kind

- `kind-config.yaml`: add `extraPortMappings` `containerPort: 80 → hostPort: 80` (TCP). **Port
  mappings only apply at cluster creation** — a cluster created before this task must be deleted once
  (`kind delete cluster --name agenticshop`); document that beside the existing Helm-transition note
  in the README.
- `deploy.ps1`: after the cluster exists, apply the pinned ingress-nginx kind manifest and wait for
  its controller rollout. The admission Jobs carry `ttlSecondsAfterFinished: 0` (deleted the moment
  they finish, success or failure), so waiting on them races — the guard is a **server-side dry-run
  canary Ingress** polled until the validating webhook (`failurePolicy: Fail`) accepts it. Keep the
  existing steps and the final `helm upgrade --install` (the chart now also renders the Ingress).

## 3. EKS

- `deploy/aws/platform/` — new `lb_controller.tf`: the Pod Identity role, the official policy (fetched
  for the pinned controller version, source URL in a comment), and the association
  (`kube-system` / `aws-load-balancer-controller`, `depends_on` the pod-identity addon). Also verify
  the public subnets carry `kubernetes.io/role/elb = 1` tags (the controller auto-discovers ALB
  subnets by them); add the tags in Terraform if `vpc.tf` lacks them. **The next platform plan grows**
  (≈3 new resources, maybe subnet tag updates) — say the expected count in the report.
- `deploy/eks/deploy.ps1`: a new step between RabbitMQ and the Helm release —
  `helm repo add eks https://aws.github.io/eks-charts` (with `--force-update`, idempotent), then
  `helm upgrade --install aws-load-balancer-controller eks/aws-load-balancer-controller
  --version 3.8.0 -n kube-system --set clusterName=agenticshop --set region=<output> --set vpcId=<output>`
  (region from `deploy/aws`, `vpc_id` from `platform`; both already outputs), wait for the rollout.
  Renumber the step banners. After the release, print the Ingress ADDRESS line (empty until the ALB
  provisions — instruct a short `kubectl wait`/poll loop, ~2 min, then print the DNS name).
- The controller's ServiceAccount is created by its chart; the Pod Identity association binds by
  namespace/name — no annotation needed anywhere.

## 4. CI render gate (extend, don't replace)

- The existing Helm step gains two assertions: the kind render contains `ingressClassName: nginx` and
  `catalog.localhost`; the AWS render contains `ingressClassName: alb` and the `internet-facing`
  annotation, and **no** `localhost` host. The placeholder scan already covers the rest.
- `actionlint` stays clean. The publish job is untouched.

## 5. Documentation (the exposure flip must sweep everywhere)

- `docs/DECISIONS.md`: new entry — "A real ingress: nginx on kind, an internet-facing ALB on EKS".
  Record: the exposure decision and why Task 2 earned it, Pod Identity over IRSA (consistency with
  Fluent Bit/EBS CSI), host-vs-path routing forced by DNS, TLS deferred with the domain, controller
  installed by scripts (Terraform stays out of the cluster), NodePorts deliberately kept on kind.
- `AGENTS.md` §8: the Phase 4 permission clause gains the ingress (chart + controller roles); the
  deferred list loses "a real ingress", keeps YARP/mTLS/discovery/load-chaos **and TLS**.
- `docs/ROADMAP.md`: Phase 4 Kubernetes bullet — ingress done, what remains (YARP etc.). The AWS
  bullet's **"Nothing is reachable from the internet" must change** to describe the ALB and what
  guards it.
- `deploy/eks/README.md`: the access story — ALB DNS name, what is reachable (all three APIs, JWT
  guarded; Catalog reads public by design), health not published; port-forward remains for smoke.
- `deploy/kind/README.md`: `http://catalog.localhost/...` access, the one-time cluster recreate, and
  "What this MVP deliberately does not have" loses the ingress line (keeps YARP, mTLS, TLS).
- `docs/TECHNOLOGY.md`: ingress-nginx and AWS Load Balancer Controller rows with pinned versions and
  where each is installed. Root `README.md`: the Phase 4 line if it still says nothing is exposed.

## Verify and report

1. `helm lint` + `helm template` with both values files; report the rendered Ingress per environment
   (class, hosts/paths, annotations) and the CI assertion strings.
2. **kind, live**: recreate the cluster (port mappings changed), full `deploy.ps1`, then:
   ingress-nginx rollout complete; `GET http://catalog.localhost/api/v1/products?pageSize=1` → 200;
   `GET http://stock.localhost/api/v1/stock/...` (any stock route) without a token → 401;
   `deploy/kind/smoke.ps1` → `SMOKE OK` (NodePort path untouched); `helm rollback` still clean.
   Clean up any rows the assertions create (the two GETs create none).
3. `terraform plan` in `deploy/aws/platform` → report the new resource count and that nothing
   existing changes unexpectedly. **Do not apply** — the owner does, next platform session.
4. `actionlint` over `ci.yml`; `dotnet build` + `dotnet test` → real numbers (expect 642).
5. Search the diff for the account id, registry URLs containing it, non-placeholder credentials.
   There must be none.
6. **The EKS leg cannot be verified live today** — the platform is destroyed. Verify only that
   `deploy.ps1` composes the right controller command and the chart renders the ALB Ingress. Live
   proof (controller rollout, ALB ADDRESS populated, products → 200 / stock → 401 through the ALB,
   one authenticated order through it, smoke unchanged) happens the next time the owner applies.

Finish with: files changed, results of each step, what could not be verified, anything odd noticed.
Do not commit — the owner decides.
