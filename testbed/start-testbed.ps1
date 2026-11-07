# Starts the Windlet local testbed as OS-detached processes (they survive any Claude session): Accounting and the Market on
# their queues, the Synchroniser (:5185), the API (:5180) and the UI (:5182, signing in with DotQuanto Local). TESTBED.md is the runbook.
# Logs: Windlet.Api\testbed\logs\<name>.log   PIDs: Windlet.Api\testbed\pids.txt (both git-ignored)
. "$PSScriptRoot\components.ps1"
Remove-Item $TestbedPids -ErrorAction SilentlyContinue

# 0. The shared infra: a stopped container of this machine's is started (the siblings use the same ones), else stop here.
foreach ($i in $Infra) {
    if (Test-Port $i.Port) { continue }
    Write-Host "$($i.Name) is not listening on :$($i.Port); starting the docker container $($i.Container)"
    docker start $i.Container 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0 -and $i.Create) { Write-Host "no container $($i.Container) yet; making it"; docker @($i.Create) | Out-Null }
    if (-not (Wait-Port $i.Port $i.Name 40)) { Write-Host "STOP: $($i.Name) did not come up on :$($i.Port)"; exit 1 }
}

# 0b. The log collector, once the store and the broker it writes to are up (spec#281).
if (-not (Start-LogsCollector)) { Write-Host 'STOP: the log collector did not come up on :5195; docker logs windlet-logs-collector says why'; exit 1 }

# 1. Nothing of Windlet's may be running already: a second Accounting or Market is a second consumer on its queue.
$Started = @($Components.Keys | Where-Object { -not $Components[$_].OnDemand })
foreach ($name in $Started) {
    $c = $Components[$name]
    if ($c.Port -gt 0 -and (Test-Port $c.Port)) { Write-Host "STOP: :$($c.Port) is taken ($name); run stop-testbed.ps1 first"; exit 1 }
    if ($c.Queue -and (Get-Consumers $c.Queue) -gt 0) { Write-Host "STOP: $($c.Queue) has a consumer already ($name); run stop-testbed.ps1 first"; exit 1 }
}

# 2. Each in the order a change ships in; the .NET hosts build on start (separate solutions, so in parallel is safe).
foreach ($name in $Started) { Start-Component $name }
$down = @($Started | Where-Object { -not (Wait-Component $_) })
if ($down.Count -gt 0) { Write-Host "STOP: $($down -join ', ') did not come up; its log is in testbed\logs"; exit 1 }

# 3. No node floors on the testbed (spec#287): the lanes' nodes say no image room and measure no link, so each size's floor still at
# its default is set to 0 by the testbed's administrator, through set-platform-setting as an administrator would. e2e-node-floors sets
# its own and puts back what it found. A floor set already, to 0 or to anything else, is left as it is.
$lane = 'http://localhost:5180/api/best/tenants/platform-001'
$asAdmin = @{ 'X-Api-Key' = $PlatformKey; 'X-On-Behalf-Of' = 'admin:e2e-admin-testbed' }
$floors = @((Invoke-RestMethod "$lane/queries/get-platform-settings" -Headers $asAdmin).settings | Where-Object { $_.name -match '^size\.[^.]+\.(image_room_bytes|download_bytes_per_second)$' -and $_.is_default -and $_.value -ne 0 })
foreach ($f in $floors) {
    $envelope = @{ specversion = '1.0'; id = [guid]::NewGuid().ToString(); source = 'start-testbed'; type = 'SetPlatformSetting'; datacontenttype = 'application/json'
                   dataschema = 'set-platform-setting/1.0'; data = @{ Name = $f.name; Value = '0' } } | ConvertTo-Json -Compress
    Invoke-RestMethod "$lane/commands" -Method Post -Headers $asAdmin -ContentType 'application/cloudevents+json' -Body $envelope | Out-Null
    Write-Host "no floor on the testbed: $($f.name) = 0"
}

Write-Host 'Launched. Verify with check-testbed.ps1: sbq-windlet-accounting and sbq-windlet-market consumers=1, the manifest on :5180, the site on :5182.'
