# End-to-end smoke test against the local kind deploy (NodePorts mapped to host 5081-5083).
# Provisions a product and stock, places an order, polls until it settles, and checks stock moved.
# This is the real MVP test: Ordering -> broker -> Stock consumer -> outcome -> Ordering settles.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File deploy/kind/smoke.ps1
#
# Every request carries a bearer token: Catalog writes and all of Stock need the admin group,
# placement needs a signed-in user. Without -Token, an admin token is minted from the local
# Development configuration (scripts/new-dev-token.ps1). The EKS smoke passes a real Cognito
# access token instead.
param(
  [string]$catalog  = "http://localhost:5081",
  [string]$stock    = "http://localhost:5082",
  [string]$ordering = "http://localhost:5083",
  [string]$Token
)
$ErrorActionPreference = "Stop"

if (-not $Token) {
  $tokenScript = Join-Path (Split-Path $PSScriptRoot -Parent | Split-Path -Parent) "scripts/new-dev-token.ps1"
  $Token = & $tokenScript -Admin
  if ($LASTEXITCODE -ne 0 -and -not $Token) { throw "could not mint a local admin token" }
}
$auth = @{ Authorization = "Bearer $Token" }

function PostJson($uri, $body, $headers) {
  Invoke-WebRequest -UseBasicParsing -Method Post -Uri $uri -ContentType "application/json" -Headers $headers -Body ($body | ConvertTo-Json -Depth 6)
}

# 1. Product in Catalog — unique SKU per run so the smoke test is repeatable (a duplicate SKU is a 409)
$sku = "K8S-SMOKE-" + [guid]::NewGuid().ToString("N").Substring(0, 8)
$p = PostJson "$catalog/api/v1/products" @{ sku = $sku; name = "Blue Widget"; description = "kind smoke"; price = 12.50; currency = "USD" } $auth
$product = $p.Content | ConvertFrom-Json
$productId = $product.id
Write-Host "1. product created: $productId (HTTP $($p.StatusCode))"

# 2. Stock — 10 units
$s = PostJson "$stock/api/v1/stock" @{ productId = $productId; quantityOnHand = 10 } $auth
Write-Host "2. stock provisioned (HTTP $($s.StatusCode))"

# 3. Order — 2 units, expect 202 Pending
$o = PostJson "$ordering/api/v1/orders" @{ lines = @(@{ productId = $productId; quantity = 2 }) } @{ "Idempotency-Key" = "k8s-$sku"; Authorization = "Bearer $Token" }
$order = $o.Content | ConvertFrom-Json
$orderId = $order.id
Write-Host "3. order placed: $orderId status=$($order.status) (HTTP $($o.StatusCode))"
if ($o.StatusCode -ne 202) { throw "expected 202 Accepted, got $($o.StatusCode)" }

# 4. Poll until the outcome consumer settles it
$final = $null
for ($i = 0; $i -lt 30; $i++) {
  Start-Sleep -Milliseconds 500
  $final = Invoke-RestMethod -Uri "$ordering/api/v1/orders/$orderId" -Headers $auth
  if ($final.status -ne "Pending") { break }
}
Write-Host "4. order settled: status=$($final.status)"
if ($final.status -ne "Confirmed") { throw "expected Confirmed, got $($final.status)" }

# 5. Stock after — on-hand 8, reserved 0 (reserve+confirm in one transaction)
$after = Invoke-RestMethod -Uri "$stock/api/v1/stock/$productId" -Headers $auth
Write-Host "5. stock after: onHand=$($after.quantityOnHand) reserved=$($after.reserved)"
if ($after.quantityOnHand -ne 8 -or $after.reserved -ne 0) { throw "expected onHand 8 reserved 0, got $($after.quantityOnHand)/$($after.reserved)" }

Write-Host "SMOKE OK: order Confirmed, stock 10 -> 8, reserved 0"

# The ids this run created, for a caller that cleans up after it (the EKS smoke deletes these
# rows in its finally). Write-Host above keeps the progress lines out of the output stream, so
# this object is the only thing a capturing caller receives.
Write-Output ([pscustomobject]@{ ProductId = $productId; OrderId = $orderId; IdempotencyKey = "k8s-$sku" })
