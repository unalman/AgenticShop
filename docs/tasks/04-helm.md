# Task 4: Helm packages the app release

The design below is decided. Implement it, verify it, report. If something here contradicts the code or
cannot work, stop and say so instead of choosing a different design.

## Rules for this task

- Read `AGENTS.md`, `docs/DECISIONS.md` → "CI as a drift gate, not a deployment pipeline",
  `deploy/kind/deploy.ps1`, `deploy/eks/deploy.ps1` and both deploy READMEs first.
- The project owner has approved this work. It unblocks the "Helm/Kustomize" roadmap item **as Helm
  only** — Kustomize is deliberately not adopted (one tool per problem; see the decision entry below).
  YARP, mTLS, service discovery, load/chaos and a real ingress stay deferred. Nothing else is lifted.
- **No C# file changes.** This task is chart, scripts, CI and docs. The 642-test baseline must stay green.
- `helm` and `kubectl` against the **kind** cluster (`kind-agenticshop`) are fine — it is local and
  disposable. **Never touch the EKS cluster unless the owner has applied the platform and approved that
  leg.** Never run `terraform apply`/`destroy`, `docker push`, `gh secret set` or `git commit`.
- Never print, copy or commit passwords, signing keys beyond the published `local_only_` placeholders,
  the AWS account id, or a registry URL containing it. `values-aws.yaml` ships with an **empty registry**;
  `deploy.ps1` passes it from `terraform output` at deploy time. The repository is public.
- Do not touch `.vscode/`, `scratch/` or `.env`. Do not weaken a test to make it pass.

## Goal

Replace the hand-rolled templating (`REGISTRY/`, `:TAG`, `REGION` string substitution in
`deploy/eks/deploy.ps1`, and the duplicated kind/EKS manifests) with one Helm chart and two values
files, and gain a real rollback. The split stays the project's existing one: **Terraform owns AWS,
scripts own the platform, Helm owns the app release.**

```text
deploy.ps1: cluster/infra/secrets (raw, unchanged) -> helm upgrade --install (migrations as hooks, then services)
```

## Decisions

| Question | Decision | Why |
|---|---|---|
| Helm or Kustomize | **Helm only** | Values files cover everything overlays would here; Helm adds release history and `helm rollback`, which the current scripts lack. Two tools for one problem is ceremony |
| Chart scope | The app release: 3 migration Jobs, 3 Deployments, 3 Services, the EKS `auth-config` ConfigMap | These are what change per deploy. Postgres, RabbitMQ, namespaces, storage class, logging agent, database-init stay raw and script-managed |
| Why not Postgres/RabbitMQ in the chart | **Hook ordering**: pre-install/pre-upgrade hooks run *before* the release's main resources. Migration hooks need a reachable database and broker, so those must already exist — applied by the script before `helm` runs | Putting them in the same release would run migrations against nothing on a fresh cluster |
| Secrets | **Never templated by the chart, never passed via `--set`** | Helm stores rendered values in its release Secret; a password passed there is duplicated into release metadata and an upgrade could rotate it. EKS secrets are generated once and kept in the cluster (unchanged); kind's published-placeholder secrets move to a raw `secrets.yaml` |
| Migration Jobs | Helm hooks: `pre-install,pre-upgrade,pre-rollback`, `hook-delete-policy: before-hook-creation`, equal weight | Preserves migration-before-service ordering; the three databases are independent so the jobs may run in parallel; re-running a bundle is idempotent (EF checks its history table). `pre-rollback` keeps the ordering guarantee on the way back too |
| Failure behaviour | `helm upgrade --install --atomic --timeout 10m` | A failed hook aborts before any main resource applies; `--atomic` also returns a failed rollout to the previous release. Strictly better than today's partial-apply-then-throw |
| Auth env divergence | One conditional in the Deployment template | kind reads `Auth__Issuer/ClientId/SigningKey` from the per-service **Secret** (HS256 placeholder); EKS reads `Auth__Issuer/ClientId` from the **auth-config ConfigMap** (RS256, no key). `auth.fromConfigMap: false` (kind) / `true` (aws) selects the shape; the chart reproduces today's behaviour exactly, not a unified redesign |
| Registry / tag | `image.registry` (empty for kind) + `image.tag` (`local` for kind), both `--set` on EKS from Terraform output and the required `-Tag` | No account id ever committed; the `-Tag` guard in `deploy/eks/deploy.ps1` is unchanged |
| Superseded manifests | **Delete** them | Two sources of truth rot. kind: `<svc>.yaml`, `<svc>-migration-job.yaml` (their Secret documents move to `secrets.yaml` first). EKS: `<svc>.yaml`, `migration-jobs.yaml`. Everything else stays |

## 1. The chart: `deploy/helm/agenticshop`

- `Chart.yaml` (apiVersion v2, version `0.1.0`), `values.yaml` defaults, `values-kind.yaml`,
  `values-aws.yaml`, `templates/` with one file per kind of object (deployments, services,
  migration hooks, auth-config).
- Values shape (per service where it differs): `image.registry`, `image.tag`, `imagePullPolicy`
  (`IfNotPresent` — ECR tags are immutable, kind loads images), `services.<name>.nodePort`
  (30081/30082/30083, kind only; `type: NodePort` vs `ClusterIP`), `auth.fromConfigMap`.
- Deployments keep **every** probe, resource and env detail of the current manifests — the liveness
  `tcpSocket` (not `/health`) is load-bearing and its comment must survive the move. Ordering keeps
  `Services__Catalog__BaseUrl: http://catalog:8080`.
- Migration hook Jobs keep the current env wiring exactly, including the comment explaining why the
  connection string must be an env var and not only a bundle argument, and why auth values are absent.
- `auth-config` ConfigMap renders only when `auth.fromConfigMap`; its keys are filled from
  `--set auth.issuer=... --set auth.clientId=...` (EKS `deploy.ps1` reads the Terraform outputs).
- Add a `NOTES.txt` that prints the access shape (kind host ports vs `kubectl port-forward`) and the
  rollback command.

## 2. `deploy/kind`

- Extract the `kind: Secret` documents from the three `<svc>-migration-job.yaml` files into
  `deploy/kind/secrets.yaml` **verbatim** (published `local_only_` placeholders, labelled as such).
  The postgres/rabbitmq secrets already live in their own raw files — leave them.
- `deploy.ps1`: steps 1–2 (cluster, build/load) unchanged; apply namespace, `secrets.yaml`,
  postgres-init ConfigMap (still generated from `docker/postgres/init-dbs.sh` — single source),
  postgres, rabbitmq as today; then **one** command replaces the per-service loop:

  ```powershell
  helm upgrade --install agenticshop deploy/helm/agenticshop -n agenticshop -f deploy/helm/agenticshop/values-kind.yaml --atomic --timeout 10m
  ```

- Check `helm` is present and fail with an install hint (`winget install --id Helm.Helm`) before any
  cluster call, the same shape as the existing `kind` resolution.

## 3. `deploy/eks`

- `deploy.ps1`: steps 1–6 unchanged **except** step 2 no longer creates `auth-config` (the chart owns
  it now). Step 7 becomes:

  ```powershell
  helm upgrade --install agenticshop deploy/helm/agenticshop -n agenticshop -f deploy/helm/agenticshop/values-aws.yaml --set image.registry=$registry/ --set image.tag=$Tag --set auth.issuer=$authIssuer --set auth.clientId=$authClientId --atomic --timeout 10m
  ```

  (`$registry` already ends without a slash in the Terraform output — match the current
  `"$registry/"` concatenation exactly.) The `-Tag` guard, secret generation/reuse, database-init and
  logging-agent steps, and the master-secret cleanup are untouched.
- `smoke.ps1` is untouched — it talks to Services, which keep their names and ports.

## 4. CI: a render gate in the verify job

- Install Helm with `azure/setup-helm`, **pinned to a full commit SHA** with its version in a comment,
  looked up via `gh api repos/azure/setup-helm/commits/<tag> --jq .sha` — never from memory. Pin the
  Helm version too (look up the current stable v3).
- Steps: `helm lint` the chart with each values file; `helm template` with each values file; assert the
  rendered AWS output contains **no** `REGISTRY`, `TAG` or `REGION` placeholder and that the image tag
  equals a test value passed via `--set`. This is the structural guard: a template that stops
  substituting fails CI, not a deploy.
- `actionlint` must stay clean. The publish job is untouched.

## 5. Documentation

- `docs/DECISIONS.md`: a new entry — "Helm for the app release, not Kustomize, and not the platform".
  Record: the one-tool choice, the hook-ordering trap (why Postgres/RabbitMQ stay out), secrets never
  in release metadata, the auth-shape conditional, `--atomic`, and that rollback re-runs migrations
  idempotently. Mark the roadmap's "Helm/Kustomize" wording as resolved-as-Helm where it appears.
- `AGENTS.md` §8: update the "Kubernetes / Helm" clause — the chart landed, raw manifests remain for
  the platform, and the deferred list (YARP, mTLS, discovery, load/chaos, ingress) is unchanged.
- `docs/ROADMAP.md`: the Phase 4 Kubernetes bullet — Helm done for the app release; ingress still to come.
- `docs/TECHNOLOGY.md`: Helm, its pinned version, and where it is installed.
- `deploy/kind/README.md` and `deploy/eks/README.md`: the helm command, what stays raw and why,
  `helm history` / `helm rollback`, and that a rollback re-runs the migration hooks.
- Root `README.md`: the Phase 4 line if it names raw manifests as the current shape.

## Verify and report

1. `helm lint` and `helm template` with **both** values files. Report the placeholder scan and the
   rendered image/service-type/auth-source for one service per environment.
2. Full kind deploy through the new `deploy.ps1`, then `deploy/kind/smoke.ps1` → `SMOKE OK`. Report output.
3. **Rollback proof on kind:** build the same source under two tags (`roll-a`, `roll-b`), `kind load`
   both, upgrade with `--set image.tag=roll-a` then `roll-b`, assert the running pods' images after
   each, `helm rollback agenticshop <rev> -n agenticshop --wait`, assert the pods are back on `roll-a`,
   and run the smoke again. Assert observed images, never sleeps.
4. Idempotency: run the kind deploy a second time with the same tag — it must succeed (hooks re-run,
   migrations idempotent) and the smoke must pass.
5. `actionlint` over `ci.yml`. Report its output.
6. `dotnet build AgenticShop.slnx` and `dotnet test AgenticShop.slnx`: real numbers. Expect 642.
7. Search the diff for the account id, a registry URL containing it, and any non-placeholder key.
   There must be none.
8. The EKS leg cannot be verified live today — the platform is destroyed. Say so; verify only that
   `deploy.ps1` renders the right helm command and `values-aws.yaml` templates correctly. Live EKS
   verification (deploy + smoke + rollback) happens the next time the owner applies the platform.

Finish with: files changed, results of each step above, what you could not verify, anything odd you
noticed. Do not commit — the owner decides.