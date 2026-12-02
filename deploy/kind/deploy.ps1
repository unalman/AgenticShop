# Reproducible local deploy of the AgenticShop MVP to kind. Run from the repository root in a
# FRESH terminal (so kind is on PATH after its winget install):
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File deploy/kind/deploy.ps1
#
# Prereqs: Docker daemon running, kind installed, kubectl present. The script creates the cluster if
# absent, builds and loads the six images, then applies everything in dependency order:
#   namespace -> Postgres -> RabbitMQ -> per-service (migration Job -> wait Complete -> Deployment).
# The migration-before-deployment ordering is load-bearing: the services run Production, where
# MigrateAsync does not fire, so the schema must exist before a service serves a query.
$ErrorActionPreference = "Stop"
Set-Location (Split-Path $PSScriptRoot -Parent | Split-Path -Parent)   # repo root

# Resolve kind: prefer PATH, fall back to the winget install location (the install updates PATH but a
# long-lived shell may keep the stale one).
$kind = (Get-Command kind -ErrorAction SilentlyContinue).Source
if (-not $kind) {
  $kind = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages\Kubernetes.kind_*\kind.exe" | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $kind) { throw "kind not found. Install it: winget install --id Kubernetes.kind" }

$cluster = "agenticshop"
$services = @(
  @{ Name = "catalog";  Project = "AgenticShop.Catalog" },
  @{ Name = "stock";    Project = "AgenticShop.Stock" },
  @{ Name = "ordering"; Project = "AgenticShop.Ordering" }
)

# 1. Cluster (idempotent — kind errors if it exists, so check first).
$existing = & $kind get clusters 2>$null
if ($existing -notcontains $cluster) {
  & $kind create cluster --name $cluster --config deploy/kind/kind-config.yaml
}
kubectl config use-context "kind-$cluster" | Out-Null
kubectl wait --for=condition=Ready node/"$cluster-control-plane" --timeout=180s | Out-Null

# 2. Build and load the six images (migration bundle + service, per project).
foreach ($s in $services) {
  docker build -f docker/Dockerfile.migrations --build-arg SERVICE=$($s.Project) -t "agenticshop/$($s.Name)-migrations:local" .
  docker build -f docker/Dockerfile.service    --build-arg SERVICE=$($s.Project) -t "agenticshop/$($s.Name):local" .
}
$images = $services | ForEach-Object { "agenticshop/$($_.Name)-migrations:local"; "agenticshop/$($_.Name):local" }
& $kind load docker-image @images --name $cluster

# 3. Namespace + Postgres (init ConfigMap generated from the single-source script).
kubectl apply -f deploy/kind/namespace.yaml
kubectl create configmap postgres-init --from-file=10-init-dbs.sh=docker/postgres/init-dbs.sh -n agenticshop --dry-run=client -o yaml | kubectl apply -f -
kubectl apply -f deploy/kind/postgres.yaml
kubectl rollout status statefulset/postgres -n agenticshop --timeout=180s

# 4. RabbitMQ.
kubectl apply -f deploy/kind/rabbitmq.yaml
kubectl rollout status statefulset/rabbitmq -n agenticshop --timeout=180s

# 5. Each service: migration Job to completion, then the Deployment.
foreach ($s in $services) {
  $n = $s.Name
  kubectl delete job "$n-migration" -n agenticshop --ignore-not-found | Out-Null
  kubectl apply -f "deploy/kind/$n-migration-job.yaml"
  kubectl wait --for=condition=complete "job/$n-migration" -n agenticshop --timeout=180s
  kubectl apply -f "deploy/kind/$n.yaml"
  kubectl rollout status "deployment/$n" -n agenticshop --timeout=180s
}

Write-Host ""
Write-Host "Deploy complete. Services on host ports 5081 (catalog), 5082 (stock), 5083 (ordering)."
Write-Host "Smoke test:  powershell -NoProfile -ExecutionPolicy Bypass -File deploy/kind/smoke.ps1"
Write-Host "Teardown:    & '$kind' delete cluster --name $cluster"
