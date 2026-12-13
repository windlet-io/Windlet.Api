# One-screen health check of the Windlet local testbed.
. "$PSScriptRoot\components.ps1"
foreach ($i in $Infra) { Write-Host ("{0,-14} :{1,-5} {2}" -f $i.Name, $i.Port, $(if (Test-Port $i.Port) { 'up' } else { 'DOWN' })) }
Write-Host ("{0,-14} :{1,-5} {2}" -f 'Log collector', 5195, $(if (Test-Port 5195) { 'up' } else { 'DOWN (start-testbed.ps1 starts it)' }))
foreach ($name in @($Components.Keys | Where-Object { -not $Components[$_].OnDemand })) {
    $c = $Components[$name]
    if ($c.Port -gt 0) { Write-Host ("{0,-14} :{1,-5} {2}" -f $name, $c.Port, $(if (Test-Port $c.Port) { 'up' } else { 'DOWN' })) }
}
try {
    $cred = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes('guest:guest'))
    $queues = Invoke-RestMethod -Uri 'http://localhost:15672/api/queues' -Headers @{ Authorization = "Basic $cred" }
    $mine = @($queues | Where-Object { ($_.name -like 'sbq-windlet*' -or $_.name -eq 'windlet-telemetry') -and $_.name -notlike '*-dlq' })
    foreach ($q in @('sbq-windlet-accounting', 'sbq-windlet-market', 'sbq-windlet-memorising', 'windlet-telemetry') | Where-Object { $_ -notin $mine.name }) { Write-Host "$q is not declared: its component has not started" }
    foreach ($q in $mine) {
        Write-Host ("{0,-28} consumers={1} messages={2}  {3}" -f $q.name, $q.consumers, $q.messages, $(if ($q.consumers -eq 1) { 'ok' } else { 'CHECK' }))
    }
} catch { Write-Host "RabbitMQ management not reachable: $($_.Exception.Message)" }
try {
    $m = Invoke-RestMethod -Uri 'http://localhost:5180/.well-known/best'
    Write-Host ("BEST manifest: spec {0}, services: {1}" -f $m.best.version, (($m.best.services.PSObject.Properties.Name) -join ', '))
} catch { Write-Host "API manifest not answering: $($_.Exception.Message)" }
try { $null = Invoke-WebRequest -Uri 'http://localhost:5182/healthz' -UseBasicParsing -TimeoutSec 5; Write-Host 'site /healthz 200' }
catch { Write-Host "site not answering: $($_.Exception.Message)" }
try {
    $n = Invoke-RestMethod -Uri 'http://localhost:9200/windlet-platform-dev/_count' -TimeoutSec 5
    Write-Host "windlet-platform-dev: $($n.count) document(s)"
} catch { Write-Host 'windlet-platform-dev: not created yet (the Synchroniser makes it on its first fold)' }
try {
    $pulse = Invoke-RestMethod -Uri 'http://localhost:5188/windlet-telemetry-dev/_doc/pulse' -TimeoutSec 5
    Write-Host "windlet-telemetry-dev pulse: $($pulse._source.pulseAt), caught up: $($pulse._source.caughtUp)"
} catch { Write-Host 'windlet-telemetry-dev: no pulse yet (Windlet.Telemetry writes it on start)' }
try {
    $streams = Invoke-RestMethod -Uri 'http://localhost:5188/_data_stream/windlet-*' -TimeoutSec 5
    foreach ($ds in $streams.data_streams) { Write-Host "$($ds.name): $($ds.status), kept by $($ds.ilm_policy)" }
    if (-not $streams.data_streams) { Write-Host 'windlet-readings-history, windlet-logs, windlet-key-uses: not made yet (Windlet.Telemetry makes each on its first write)' }
} catch { Write-Host "the telemetry store on :5188 is not answering: $($_.Exception.Message)" }
$pm = Join-Path $TestbedLogs 'market-pm.log'
if (Test-Path $pm) { Write-Host "market-pm: $((Get-Content $pm -Tail 1))" } else { Write-Host 'market-pm: no log (not started)' }
