# The local gate (SDLC.md section 4): build, test, then best-validate on the manifest of a host a test serves. Ends in GATE GREEN
# or stops at the first red step with a non-zero exit code. Run from anywhere: `pwsh scripts/gate.ps1`.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src'
$port = if ($env:WINDLET_GATE_PORT) { $env:WINDLET_GATE_PORT } else { 5181 }

function Step($name, [scriptblock]$run) {
    Write-Host "== $name" -ForegroundColor Cyan
    & $run
    if ($LASTEXITCODE -ne 0) { Write-Host "GATE RED: $name failed" -ForegroundColor Red; exit 1 }
}

Step 'build' { dotnet build (Join-Path $src 'Windlet.Api.slnx') --configuration Release --nologo -v q }
# The fixtures run in parallel (src/Tests/Parallel.cs): one worker a core, and at least 8, since many tests wait on the live stream's
# windows rather than compute, so a machine of two cores still runs eight at once (Windlet.Ui#193).
$workers = [Math]::Max(8, [Environment]::ProcessorCount)
Step 'test' { dotnet test (Join-Path $src 'Windlet.Api.slnx') --configuration Release --no-build --nologo -v q --logger 'console;verbosity=minimal' -- "NUnit.NumberOfTestWorkers=$workers" }

Write-Host '== best-validate' -ForegroundColor Cyan
# On the real pipeline served on a port over the fake of Windlet.Accounting (src/Tests/BestValidateTests.cs): no broker, no
# Elasticsearch, the same in CI as here.
$env:WINDLET_GATE_PORT = "$port"
dotnet test (Join-Path $src 'Tests/Tests.csproj') --configuration Release --no-build --nologo -v q --filter 'TestCategory=BestValidate' --logger 'console;verbosity=normal'
if ($LASTEXITCODE -ne 0) { Write-Host 'GATE RED: best-validate failed' -ForegroundColor Red; exit 1 }

Write-Host 'GATE GREEN' -ForegroundColor Green
exit 0
