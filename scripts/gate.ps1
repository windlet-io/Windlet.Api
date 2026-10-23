# The local gate (SDLC.md section 4): build, test, then best-validate on the manifest of a host started here. Ends in GATE GREEN
# or stops at the first red step with a non-zero exit code. Run from anywhere: `pwsh scripts/gate.ps1`.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src'
$port = if ($env:WINDLET_GATE_PORT) { $env:WINDLET_GATE_PORT } else { 5181 }
$url = "http://localhost:$port"

function Step($name, [scriptblock]$run) {
    Write-Host "== $name" -ForegroundColor Cyan
    & $run
    if ($LASTEXITCODE -ne 0) { Write-Host "GATE RED: $name failed" -ForegroundColor Red; exit 1 }
}

Step 'build' { dotnet build (Join-Path $src 'Windlet.Api.slnx') --configuration Release --nologo -v q }
Step 'test' { dotnet test (Join-Path $src 'Windlet.Api.slnx') --configuration Release --no-build --nologo -v q }

Write-Host '== best-validate' -ForegroundColor Cyan
$api = Start-Process -FilePath 'dotnet' -ArgumentList @('run', '--project', (Join-Path $src 'Api/Api.csproj'), '--configuration', 'Release', '--no-build', '--urls', $url) `
    -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $env:TEMP 'windlet-gate-api.log') -Environment @{ ASPNETCORE_ENVIRONMENT = 'Development' }
try {
    $up = $false
    for ($i = 0; $i -lt 60 -and -not $up; $i++) {
        Start-Sleep -Milliseconds 500
        try { $up = (Invoke-WebRequest -Uri "$url/healthz" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200 } catch { $up = $false }
    }
    if (-not $up) { Write-Host 'GATE RED: the host did not come up' -ForegroundColor Red; Get-Content (Join-Path $env:TEMP 'windlet-gate-api.log') -Tail 30; exit 1 }

    # A throwaway account and its key, minted the way the person does (here with the platform's dev credential), so the validator
    # probes the tenant surface as an agent would.
    $account = [guid]::NewGuid().ToString()
    $platform = 'dev-only-platform-key-windlet'
    $envelope = @{ specversion = '1.0'; id = [guid]::NewGuid().ToString(); source = 'gate'; type = 'GenerateApiKey'; datacontenttype = 'application/json'; dataschema = 'generate-api-key/1.0'; data = @{ TenantId = $account; Label = 'gate' } } | ConvertTo-Json -Compress
    $minted = Invoke-RestMethod -Method Post -Uri "$url/api/best/tenants/$account/commands" -Headers @{ 'X-Api-Key' = $platform } -ContentType 'application/cloudevents+json' -Body $envelope
    $key = $minted.answer.access_token
    if (-not $key) { Write-Host 'GATE RED: no key for the validator' -ForegroundColor Red; exit 1 }

    npx --yes @behavioralstate/best-validate $url --tenant $account --api-key $key --probe-registration
    if ($LASTEXITCODE -ne 0) { Write-Host 'GATE RED: best-validate failed' -ForegroundColor Red; exit 1 }
}
finally {
    if ($api -and -not $api.HasExited) { Stop-Process -Id $api.Id -Force -ErrorAction SilentlyContinue }
    Get-Process -Name 'Api' -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "*Windlet*" } | Stop-Process -Force -ErrorAction SilentlyContinue
}

Write-Host 'GATE GREEN' -ForegroundColor Green
exit 0
