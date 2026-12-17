# End-to-end check of the AWS deployment: creates a product, places an order and waits for it to settle.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File deploy/eks/smoke.ps1
#
# The services are not on the internet, so this opens a tunnel to each through the Kubernetes API, runs
# the same test the kind deployment uses, and closes the tunnels. Ports 6081-6083 avoid kind's.
$ErrorActionPreference = "Stop"
$ports = [ordered]@{ catalog = 6081; stock = 6082; ordering = 6083 }
$tunnels = @()

try {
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

  & (Join-Path $PSScriptRoot "../kind/smoke.ps1") `
    -catalog "http://127.0.0.1:6081" -stock "http://127.0.0.1:6082" -ordering "http://127.0.0.1:6083"
}
finally {
  $tunnels | Where-Object { -not $_.HasExited } | Stop-Process
}
