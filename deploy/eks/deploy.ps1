# Deploys AgenticShop to the EKS cluster made by deploy/aws/platform. Safe to run again.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File deploy/eks/deploy.ps1 -Tag (git rev-parse --short HEAD)
#
# -Tag is required: the first 7 characters of a commit whose images CI published to ECR. There is
# no default — a stale default once pointed at an image without authentication.
#
# Needs: AWS_PROFILE set and signed in, the "agenticshop-aws" kubectl context, images in ECR.
# Order: namespace -> secrets -> logging agent -> databases -> RabbitMQ -> migrations -> services.
# The logging agent starts before the migration Jobs so their output is captured too.
param([string]$Tag)

$ErrorActionPreference = "Stop"

# Fail before any AWS or kubectl call. Not a Mandatory parameter: that prompts interactively
# instead of failing, which hangs an unattended run.
if (-not $Tag) {
  Write-Host "-Tag is required: the first 7 characters of a commit whose images CI published to ECR."
  Write-Host "Example: powershell -NoProfile -ExecutionPolicy Bypass -File deploy/eks/deploy.ps1 -Tag (git rev-parse --short HEAD)"
  exit 1
}
$OutputEncoding = New-Object System.Text.UTF8Encoding $false   # No byte-order mark in text piped to kubectl.
$eks = $PSScriptRoot
$aws = Join-Path (Split-Path $PSScriptRoot -Parent) "aws"

# PowerShell does not stop when a program fails, so every call is checked here.
function Assert-Ok($what) { if ($LASTEXITCODE -ne 0) { throw "$what failed (exit code $LASTEXITCODE)" } }

# Always names the context, so this cannot touch the local kind cluster by mistake.
function kube {
  if ($MyInvocation.ExpectingInput) { $input | & kubectl.exe --context agenticshop-aws @args }
  else { & kubectl.exe --context agenticshop-aws @args }
  Assert-Ok "kubectl $($args[0])"
}

function Read-Output($folder, $name) {
  $value = & terraform "-chdir=$folder" output -raw $name
  Assert-Ok "terraform output $name"
  $value
}

function Publish-Manifest($file) {
  $text = Get-Content (Join-Path $eks $file) -Raw
  $text.Replace("REGISTRY/", "$registry/").Replace(":TAG", ":$Tag").Replace("REGION", $region) | kube apply -f -
}

function New-Password {
  $bytes = New-Object byte[] 24
  $random = [System.Security.Cryptography.RandomNumberGenerator]::Create()
  $random.GetBytes($bytes)
  -join ($bytes | ForEach-Object { $_.ToString("x2") })
}

# Creates a Secret, or replaces it if it exists.
function Set-KubeSecret($name, $values) {
  $literals = @($values.GetEnumerator() | ForEach-Object { "--from-literal=$($_.Key)=$($_.Value)" })
  kube create secret generic $name -n agenticshop @literals --dry-run=client -o yaml | kube apply -f -
}

# Returns a Secret's values, or nothing if there is no such Secret.
function Get-KubeSecret($name) {
  $json = kube get secret $name -n agenticshop --ignore-not-found -o json
  if (-not $json) { return $null }
  $values = @{}
  (($json -join "`n") | ConvertFrom-Json).data.PSObject.Properties | ForEach-Object {
    $values[$_.Name] = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($_.Value))
  }
  $values
}

function Wait-Job($name) {
  & kubectl.exe --context agenticshop-aws wait --for=condition=complete "job/$name" -n agenticshop --timeout=180s
  if ($LASTEXITCODE -ne 0) {
    & kubectl.exe --context agenticshop-aws logs "job/$name" -n agenticshop --tail=40
    throw "Job $name did not complete. Its log is above."
  }
}

Write-Host "`n== 1/7 Reading addresses from Terraform"
$registry = Read-Output $aws "registry"
$databaseHost = Read-Output (Join-Path $aws "platform") "database_host"
$masterSecret = Read-Output (Join-Path $aws "platform") "database_master_secret_arn"
$region = Read-Output $aws "region"
$authIssuer = Read-Output $aws "auth_issuer"
$authClientId = Read-Output $aws "auth_client_id"

Write-Host "`n== 2/7 Namespace, disk type and secrets"
Publish-Manifest "namespace.yaml"
Publish-Manifest "storage-class.yaml"

# Cognito lives in deploy/aws, so its issuer and client id survive a platform destroy. They are not
# secrets, but they are environment-specific, so they come from Terraform outputs rather than a
# committed manifest. Never a signing key here: the services validate Cognito's RS256 tokens
# against the issuer's metadata.
kube create configmap auth-config -n agenticshop "--from-literal=Auth__Issuer=$authIssuer" "--from-literal=Auth__ClientId=$authClientId" --dry-run=client -o yaml | kube apply -f -

# Generated on the first run and kept in the cluster; later runs reuse them.
$passwords = Get-KubeSecret "database-passwords"
if (-not $passwords) {
  $passwords = @{ CATALOG_DB_PASSWORD = New-Password; STOCK_DB_PASSWORD = New-Password; ORDERING_DB_PASSWORD = New-Password }
  Set-KubeSecret "database-passwords" $passwords
}
$rabbit = Get-KubeSecret "rabbitmq-secret"
if (-not $rabbit) {
  $rabbit = @{ RABBITMQ_DEFAULT_USER = "agenticshop"; RABBITMQ_DEFAULT_PASS = New-Password }
  Set-KubeSecret "rabbitmq-secret" $rabbit
}

$database = "Host=$databaseHost;Port=5432;SSL Mode=Require"
$broker = "amqp://$($rabbit.RABBITMQ_DEFAULT_USER):$($rabbit.RABBITMQ_DEFAULT_PASS)@rabbitmq:5672/"
Set-KubeSecret "catalog-secret" @{
  ConnectionStrings__Catalog = "$database;Database=agenticshop_catalog;Username=catalog_svc;Password=$($passwords.CATALOG_DB_PASSWORD)"
}
Set-KubeSecret "stock-secret" @{
  ConnectionStrings__Stock = "$database;Database=agenticshop_stock;Username=stock_svc;Password=$($passwords.STOCK_DB_PASSWORD)"
  RabbitMq__Url            = $broker
}
Set-KubeSecret "ordering-secret" @{
  ConnectionStrings__Ordering = "$database;Database=agenticshop_ordering;Username=ordering_svc;Password=$($passwords.ORDERING_DB_PASSWORD)"
  RabbitMq__Url               = $broker
}

Write-Host "`n== 3/7 Logging agent"
Publish-Manifest "logging.yaml"
kube rollout status daemonset/fluent-bit -n logging --timeout=180s

Write-Host "`n== 4/7 Databases and roles on RDS"
$masterJson = & aws secretsmanager get-secret-value --secret-id $masterSecret --region $region --query SecretString --output text
Assert-Ok "reading the RDS master password"
$master = $masterJson | ConvertFrom-Json
try {
  Set-KubeSecret "rds-master" @{ PGHOST = $databaseHost; PGUSER = $master.username; PGPASSWORD = $master.password }
  kube create configmap database-init -n agenticshop "--from-file=$(Join-Path $eks 'init-databases.sh')" --dry-run=client -o yaml | kube apply -f -
  kube delete job database-init -n agenticshop --ignore-not-found
  Publish-Manifest "database-init-job.yaml"
  Wait-Job "database-init"
  kube logs job/database-init -n agenticshop
}
finally {
  # The services never need the master password, so it does not stay in the cluster.
  kube delete secret rds-master -n agenticshop --ignore-not-found
}

Write-Host "`n== 5/7 RabbitMQ"
Publish-Manifest "rabbitmq.yaml"
kube rollout status statefulset/rabbitmq -n agenticshop --timeout=300s

Write-Host "`n== 6/7 Migrations"
kube delete job catalog-migration stock-migration ordering-migration -n agenticshop --ignore-not-found
Publish-Manifest "migration-jobs.yaml"
"catalog", "stock", "ordering" | ForEach-Object { Wait-Job "$_-migration" }

Write-Host "`n== 7/7 Services"
"catalog", "stock", "ordering" | ForEach-Object { Publish-Manifest "$_.yaml" }
"catalog", "stock", "ordering" | ForEach-Object { kube rollout status "deployment/$_" -n agenticshop --timeout=180s }

Write-Host "`nDeploy complete."
kube get pods -n agenticshop -o wide
