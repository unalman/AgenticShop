# Prints an HS256 access token for the local Development configuration, so a laptop can call the
# services without Cognito. The issuer, client id and signing key are read from Catalog's
# appsettings.Development.json — the same published local-only placeholders all three services
# share, so one token works on every service and on the kind cluster.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/new-dev-token.ps1 -Admin
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/new-dev-token.ps1 -Subject customer-42 -Minutes 15
#
# Windows PowerShell 5.1, no modules: HMACSHA256 from .NET, base64url by hand. The key is read with
# a regex rather than ConvertFrom-Json because the file carries // comments, which PS 5.1's JSON
# parser rejects. Refuses any key that does not start with local_only_: this script must never mint
# a token against a real deployment's key.
param(
  [string]$Subject = "local-customer",
  [switch]$Admin,
  [int]$Minutes = 60
)
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path $PSScriptRoot -Parent
$settings = Get-Content (Join-Path $repoRoot "src/AgenticShop.Catalog/appsettings.Development.json") -Raw

$key = [regex]::Match($settings, '"SigningKey"\s*:\s*"([^"]+)"').Groups[1].Value
$issuer = [regex]::Match($settings, '"Issuer"\s*:\s*"([^"]+)"').Groups[1].Value
$clientId = [regex]::Match($settings, '"ClientId"\s*:\s*"([^"]+)"').Groups[1].Value

if (-not $key.StartsWith("local_only_")) {
  throw "The signing key does not start with local_only_ - this script mints local development tokens only."
}
if ([Text.Encoding]::UTF8.GetByteCount($key) -lt 32) {
  throw "The signing key is shorter than 32 bytes."
}
if ($Minutes -le 0) { throw "Minutes must be positive." }

function ConvertTo-Base64Url([byte[]]$bytes) {
  [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

$header = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes('{"alg":"HS256","typ":"JWT"}'))

$now = [DateTimeOffset]::UtcNow
$payload = @{
  sub       = $Subject
  iss       = $issuer
  client_id = $clientId
  token_use = "access"
  iat       = $now.ToUnixTimeSeconds()
  nbf       = $now.AddMinutes(-5).ToUnixTimeSeconds()
  exp       = $now.AddMinutes($Minutes).ToUnixTimeSeconds()
}
if ($Admin) { $payload["cognito:groups"] = @("admin") }

$payloadJson = ConvertTo-Json $payload -Compress -Depth 5
$payloadEncoded = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes($payloadJson))

$hmac = New-Object System.Security.Cryptography.HMACSHA256
$hmac.Key = [Text.Encoding]::UTF8.GetBytes($key)
$signature = ConvertTo-Base64Url ($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes("$header.$payloadEncoded")))

Write-Output "$header.$payloadEncoded.$signature"
