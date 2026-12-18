# End-to-end check of the AWS deployment: creates a product, places an order and waits for it to settle.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File deploy/eks/smoke.ps1
#
# The services are not on the internet, so this opens a tunnel to each through the Kubernetes API, runs
# the same test the kind deployment uses, and closes the tunnels. Ports 6081-6083 avoid kind's.
#
# Authentication: a temporary Cognito user is created with a random password, added to the admin
# group, and signed in with admin-initiate-auth; its ACCESS token is what the smoke test sends.
# The user is deleted in finally, also after a failure. Neither the token nor the password is ever
# printed. Needs AWS_PROFILE set and signed in, and the platform applied (Terraform outputs).
#
# Cleanup: a completed run also deletes the rows it created (product, stock, order and the
# outbox/inbox records the message flow left behind) through a short-lived postgres pod — RDS is
# only reachable inside the VPC and the service images carry no psql. A run that fails partway
# cannot know all its ids, so it warns instead of guessing.
$ErrorActionPreference = "Stop"
$eks = $PSScriptRoot
$aws = Join-Path (Split-Path $PSScriptRoot -Parent) "aws"

function Read-Output($name) {
  $value = & terraform "-chdir=$aws" output -raw $name
  if ($LASTEXITCODE -ne 0) { throw "terraform output $name failed (exit code $LASTEXITCODE)" }
  $value
}

# Deletes the rows one completed run created, as a short-lived postgres pod in the cluster: RDS is
# unreachable from outside the VPC and the service images have no psql. The services' own secrets
# supply the credentials, so every DELETE runs as that service's role — the same isolation the
# services live under. Two schema facts shape the SQL: outbox rows carry no order column, so the
# order id inside payload_json identifies them (a Guid matches nothing else); inbox rows are keyed
# by the OTHER service's outbox ids, so those are collected first and passed across. Children go
# before parents (reservations before stock items, lines before the order, and the idempotency key
# while its order still exists to name the customer). Best-effort: a failure warns, it never masks
# the smoke result.
function Remove-SmokeRows($productId, $orderId, $idempotencyKey) {
  $pod = "smoke-cleanup-" + [guid]::NewGuid().ToString("N").Substring(0, 8)
  $manifest = @'
apiVersion: v1
kind: Pod
metadata:
  name: POD_NAME
  namespace: agenticshop
spec:
  restartPolicy: Never
  containers:
    - name: psql
      image: postgres:17-alpine
      env:
        - name: PGSSLMODE
          value: require
      command: ["sh", "-c"]
      args:
        - |
          set -e
          HOST=$(sed -n 's/.*Host=\([^;]*\).*/\1/p' /secrets/catalog/ConnectionStrings__Catalog)
          CPW=$(sed -n 's/.*Password=\([^;]*\).*/\1/p' /secrets/catalog/ConnectionStrings__Catalog)
          SPW=$(sed -n 's/.*Password=\([^;]*\).*/\1/p' /secrets/stock/ConnectionStrings__Stock)
          OPW=$(sed -n 's/.*Password=\([^;]*\).*/\1/p' /secrets/ordering/ConnectionStrings__Ordering)
          cq() { PGPASSWORD="$CPW" psql -h "$HOST" -U catalog_svc -d agenticshop_catalog -v ON_ERROR_STOP=1 "$@"; }
          sq() { PGPASSWORD="$SPW" psql -h "$HOST" -U stock_svc -d agenticshop_stock -v ON_ERROR_STOP=1 "$@"; }
          oq() { PGPASSWORD="$OPW" psql -h "$HOST" -U ordering_svc -d agenticshop_ordering -v ON_ERROR_STOP=1 "$@"; }
          ORD_LIST=$(oq -t -A -c "SELECT coalesce(string_agg(quote_literal(id::text), ','), '') FROM outbox_messages WHERE payload_json LIKE '%ORDER_ID%'")
          STK_LIST=$(sq -t -A -c "SELECT coalesce(string_agg(quote_literal(id::text), ','), '') FROM outbox_messages WHERE payload_json LIKE '%ORDER_ID%'")
          if [ -n "$ORD_LIST" ]; then sq -c "DELETE FROM inbox_messages WHERE message_id IN ($ORD_LIST)"; fi
          sq -c "DELETE FROM outbox_messages WHERE payload_json LIKE '%ORDER_ID%'"
          sq -c "DELETE FROM stock_reservations WHERE order_id = 'ORDER_ID'"
          sq -c "DELETE FROM stock_items WHERE product_id = 'PRODUCT_ID'"
          if [ -n "$STK_LIST" ]; then oq -c "DELETE FROM inbox_messages WHERE message_id IN ($STK_LIST)"; fi
          oq -c "DELETE FROM outbox_messages WHERE payload_json LIKE '%ORDER_ID%'"
          oq -c "DELETE FROM order_idempotency_keys WHERE key = 'IDEM_KEY' AND customer_id = (SELECT customer_id FROM orders WHERE id = 'ORDER_ID')"
          oq -c "DELETE FROM order_lines WHERE order_id = 'ORDER_ID'"
          oq -c "DELETE FROM orders WHERE id = 'ORDER_ID'"
          cq -c "DELETE FROM products WHERE id = 'PRODUCT_ID'"
          echo "smoke rows deleted"
      volumeMounts:
        - name: catalog
          mountPath: /secrets/catalog
        - name: stock
          mountPath: /secrets/stock
        - name: ordering
          mountPath: /secrets/ordering
  volumes:
    - name: catalog
      secret:
        secretName: catalog-secret
    - name: stock
      secret:
        secretName: stock-secret
    - name: ordering
      secret:
        secretName: ordering-secret
'@
  $manifest = $manifest.Replace("POD_NAME", $pod).Replace("ORDER_ID", $orderId)
  $manifest = $manifest.Replace("PRODUCT_ID", $productId).Replace("IDEM_KEY", $idempotencyKey)

  $manifest | & kubectl.exe --context agenticshop-aws apply -f -
  if ($LASTEXITCODE -ne 0) { Write-Warning "could not start the smoke cleanup pod"; return }

  $phase = ""
  for ($i = 0; $i -lt 60 -and $phase -ne "Succeeded" -and $phase -ne "Failed"; $i++) {
    Start-Sleep -Seconds 2
    $phase = & kubectl.exe --context agenticshop-aws get pod $pod -n agenticshop -o jsonpath='{.status.phase}'
  }
  & kubectl.exe --context agenticshop-aws logs "pod/$pod" -n agenticshop
  if ($phase -ne "Succeeded") { Write-Warning "smoke cleanup did not succeed (phase: $phase); rows may remain" }
  & kubectl.exe --context agenticshop-aws delete pod $pod -n agenticshop --ignore-not-found | Out-Null
}

$region = Read-Output "region"
$poolId = Read-Output "user_pool_id"
$clientId = Read-Output "auth_client_id"

# A throwaway identity, unique per run. The password satisfies the pool's policy (upper, lower,
# digit, symbol, length) with a random hex tail; it is never printed.
$username = "smoke-" + [guid]::NewGuid().ToString("N").Substring(0, 8) + "@example.com"
$bytes = New-Object byte[] 24
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$password = "Sm0ke!" + (-join ($bytes | ForEach-Object { $_.ToString("x2") }))

$userCreated = $false
$smokeResult = $null
$ports = [ordered]@{ catalog = 6081; stock = 6082; ordering = 6083 }
$tunnels = @()

try {
  & aws cognito-idp admin-create-user --user-pool-id $poolId --username $username `
    --temporary-password $password --message-action SUPPRESS --region $region --output json | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "admin-create-user failed (exit code $LASTEXITCODE)" }
  $userCreated = $true

  # Permanent, so admin-initiate-auth answers with tokens instead of a NEW_PASSWORD_REQUIRED
  # challenge a temporary password would raise.
  & aws cognito-idp admin-set-user-password --user-pool-id $poolId --username $username `
    --password $password --permanent --region $region --output json | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "admin-set-user-password failed (exit code $LASTEXITCODE)" }

  & aws cognito-idp admin-add-user-to-group --user-pool-id $poolId --username $username `
    --group-name admin --region $region --output json | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "admin-add-user-to-group failed (exit code $LASTEXITCODE)" }

  $authJson = & aws cognito-idp admin-initiate-auth --user-pool-id $poolId --client-id $clientId `
    --auth-flow ADMIN_USER_PASSWORD_AUTH --auth-parameters "USERNAME=$username,PASSWORD=$password" `
    --region $region --output json
  if ($LASTEXITCODE -ne 0) { throw "admin-initiate-auth failed (exit code $LASTEXITCODE)" }

  # The ACCESS token, not the id token: the services reject token_use "id".
  $token = ($authJson | ConvertFrom-Json).AuthenticationResult.AccessToken
  if (-not $token) { throw "admin-initiate-auth returned no access token" }

  foreach ($name in $ports.Keys) {
    $tunnels += Start-Process kubectl.exe -PassThru -WindowStyle Hidden -ArgumentList `
      "--context agenticshop-aws port-forward -n agenticshop service/$name $($ports[$name]):8080"
  }

  foreach ($name in $ports.Keys) {
    $ready = $false
    for ($i = 0; $i -lt 30 -and -not $ready; $i++) {
      try {
        Invoke-WebRequest -UseBasicParsing "http://127.0.0.1:$($ports[$name])/health" -TimeoutSec 5 | Out-Null
        $ready = $true
      }
      catch { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw "$name did not answer through its tunnel on port $($ports[$name])" }
  }

  $smokeResult = & (Join-Path $eks "../kind/smoke.ps1") `
    -catalog "http://127.0.0.1:6081" -stock "http://127.0.0.1:6082" -ordering "http://127.0.0.1:6083" `
    -Token $token
}
finally {
  $tunnels | Where-Object { -not $_.HasExited } | Stop-Process

  if ($userCreated) {
    & aws cognito-idp admin-delete-user --user-pool-id $poolId --username $username --region $region --output json | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "could not delete the temporary Cognito user $username" }
  }

  if ($smokeResult) {
    Remove-SmokeRows $smokeResult.ProductId $smokeResult.OrderId $smokeResult.IdempotencyKey
  }
  elseif ($userCreated) {
    Write-Warning "smoke did not complete; any rows it created were not cleaned up"
  }
}
