# The fake node, end to end: starts the API (unless one answers already; it needs the testbed's Accounting, Market,
# Synchroniser, Telemetry, market-pm, broker and Elasticsearch), opens a throwaway account in Windlet.Accounting
# (`e2e-<uuid>`, an @example.com address), registers a node on it in Windlet.Market, places a large order the node's host memory refuses (it fails unplaced) and two medium ones as the account, which
# market-pm places on the node once its readings bring it up, one at a time since its two devices' jobs share one medium's host memory, then a small one, which
# market-pm places on the node's 10 GiB MIG instance, the smallest device that fits; runs them there through the real entry point and shows each order's end. `pwsh scripts/fake-node.ps1` runs once and exits 0 when every step held; `-Keep` leaves the node running
# and the account standing. THE RULE (TESTBED.md): the account is cleaned up afterwards, whatever happened
# (testbed/e2e_support.py), and a cleanup that could not finish fails the run.
param([switch]$Keep)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src'
$url = if ($env:WINDLET_URL) { $env:WINDLET_URL } else { 'http://localhost:5180' }

$api = $null
$up = $false
try { $up = (Invoke-WebRequest -Uri "$url/healthz" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200 } catch { $up = $false }
# Built every time, since the fake node runs from its binary: the whole solution when this script starts the API, the fake
# node alone when an API answers already (the testbed's holds its own Debug binaries).
$build = if ($up) { Join-Path $src 'FakeNode/FakeNode.csproj' } else { Join-Path $src 'Windlet.Api.slnx' }
dotnet build $build --nologo -v q
if ($LASTEXITCODE -ne 0) { exit 1 }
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

# THE RULE: nothing is published until Accounting consumes its queue, so the account cannot be made after the cleanup.
$env:PYTHONIOENCODING = 'utf-8'
python (Join-Path $root 'testbed/e2e_support.py') ready
if ($LASTEXITCODE -ne 0) {
    if ($api -and -not $api.HasExited) { Stop-Process -Id $api.Id -Force -ErrorAction SilentlyContinue }
    exit 1
}

$account = "e2e-$([guid]::NewGuid())"
$code = 1
try {
    Write-Host "== the fake node, on account $account" -ForegroundColor Cyan
    $env:WINDLET_URL = $url
    $env:WINDLET_ACCOUNT = $account
    $env:WINDLET_EMAIL = "$account@example.com"
    $args = @('run', '--project', (Join-Path $src 'FakeNode/FakeNode.csproj'), '--no-build', '--', '--order')
    if (-not $Keep) { $args += '--once' }
    & dotnet @args
    $code = $LASTEXITCODE
    if ($code -eq 0) { Write-Host 'FAKE NODE: the order ran end to end' -ForegroundColor Green } else { Write-Host 'FAKE NODE: a step failed (its line above names it)' -ForegroundColor Red }
}
finally {
    # The cleanup revokes the node's key through the API, so it runs before the API this script started stops.
    if ($Keep) { Write-Host "-Keep: $account left standing" }
    else {
        python (Join-Path $root 'testbed/e2e_support.py') cleanup $account
        if ($LASTEXITCODE -ne 0) { $code = 1 }
    }
    if ($api -and -not $api.HasExited) { Stop-Process -Id $api.Id -Force -ErrorAction SilentlyContinue }
}
exit $code
