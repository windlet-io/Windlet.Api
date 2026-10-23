# The fake node, end to end: starts the API on the fakes (unless one answers already), registers a node on a dev account,
# places one order as the account, runs it on the node through the real entry point and shows the order's end.
# `pwsh scripts/fake-node.ps1` runs once and exits 0 when the order finished; `-Keep` leaves the node running afterwards.
param([switch]$Keep)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src'
$url = if ($env:WINDLET_URL) { $env:WINDLET_URL } else { 'http://localhost:5180' }

$api = $null
$up = $false
# Built every time: the fake node runs from its binary whether or not an API answers already.
dotnet build (Join-Path $src 'Windlet.Api.slnx') --nologo -v q
if ($LASTEXITCODE -ne 0) { exit 1 }
try { $up = (Invoke-WebRequest -Uri "$url/healthz" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200 } catch { $up = $false }
if (-not $up) {
    Write-Host "== starting the API at $url" -ForegroundColor Cyan
    $api = Start-Process -FilePath 'dotnet' -ArgumentList @('run', '--project', (Join-Path $src 'Api/Api.csproj'), '--no-build', '--urls', $url) `
        -PassThru -NoNewWindow -Environment @{ ASPNETCORE_ENVIRONMENT = 'Development' }
    for ($i = 0; $i -lt 60 -and -not $up; $i++) {
        Start-Sleep -Milliseconds 500
        try { $up = (Invoke-WebRequest -Uri "$url/healthz" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200 } catch { $up = $false }
    }
    if (-not $up) { Write-Host 'the API did not come up' -ForegroundColor Red; exit 1 }
}

try {
    Write-Host '== the fake node' -ForegroundColor Cyan
    $env:WINDLET_URL = $url
    $args = @('run', '--project', (Join-Path $src 'FakeNode/FakeNode.csproj'), '--no-build', '--', '--order')
    if (-not $Keep) { $args += '--once' }
    & dotnet @args
    $code = $LASTEXITCODE
    if ($code -eq 0) { Write-Host 'FAKE NODE: the order ran end to end' -ForegroundColor Green } else { Write-Host 'FAKE NODE: the order did not finish' -ForegroundColor Red }
    exit $code
}
finally {
    if ($api -and -not $api.HasExited) { Stop-Process -Id $api.Id -Force -ErrorAction SilentlyContinue }
}
