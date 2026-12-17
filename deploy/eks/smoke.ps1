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
$ErrorActionPreference = "Stop"
$eks = $PSScriptRoot
$aws = Join-Path (Split-Path $PSScriptRoot -Parent) "aws"

function Read-Output($name) {
  $value = & terraform "-chdir=$aws" output -raw $name
  if ($LASTEXITCODE -ne 0) { throw "terraform output $name failed (exit code $LASTEXITCODE)" }
  $value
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

  & (Join-Path $eks "../kind/smoke.ps1") `
    -catalog "http://127.0.0.1:6081" -stock "http://127.0.0.1:6082" -ordering "http://127.0.0.1:6083" `
    -Token $token
}
finally {
  $tunnels | Where-Object { -not $_.HasExited } | Stop-Process

  if ($userCreated) {
    & aws cognito-idp admin-delete-user --user-pool-id $poolId --username $username --region $region --output json | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "could not delete the temporary Cognito user $username" }
  }
}
