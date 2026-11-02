# The Windlet testbed's components, one table for start-testbed.ps1, restart-component.ps1 and check-testbed.ps1.
# Windlet's ports are 5180-5189, all held, and 5194 for the gateway: the API 5180 (its gate's own host 5181), the UI 5182, the Synchroniser 5185. They are clear of
# Sudio's (5300/7300, 5164/7275, 5065, 3399, 5173) and DotQuant's (5041/7220, 5064/7175, 5196/7180, 5055, 5067, 5099,
# 5198/5199), so the three testbeds run side by side on the shared docker infra.
# The workspace: the folder the repositories are cloned into side by side (testbed\setup-workspace.ps1), whatever its name.
$WindletRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$TestbedLogs = Join-Path $PSScriptRoot 'logs'
$TestbedPids = Join-Path $PSScriptRoot 'pids.txt'
# DotQuanto Local, the one Hanko project every local app signs in with; it allows http://localhost:5182 for Windlet's UI.
$Hanko = 'https://acf5d3eb-63f4-4392-af8a-626b0f147687.hanko.io'
# The API's dev-only platform credential, which market-pm sends its commands with: read from the API's Development settings,
# so the two never differ.
$PlatformKey = (Get-Content "$WindletRoot\Windlet.Api\src\Api\appsettings.Development.json" -Raw | ConvertFrom-Json).PlatformApiKey
# The account's storage (spec#150): an S3 store on 5189, RustFS (one container, its credential given by the environment; Garage needs a
# layout and a key made by its CLI first). The bucket is made by the API when it starts (Storage:CreateBucket, on in its Development settings) and, idempotently, by testbed\e2e-storage.py; the credential is
# the API's Development placeholder, never a real one.
$Storage = (Get-Content "$WindletRoot\Windlet.Api\src\Api\appsettings.Development.json" -Raw | ConvertFrom-Json).Storage
# The registry's (spec#144): its config, and the signing key and JWKS registry-key.ps1 makes beside it (git-ignored).
$RegistryDir = Join-Path $PSScriptRoot 'registry'
. "$PSScriptRoot\registry-key.ps1"
Initialize-RegistryKey $RegistryDir

# Start order = the order a change ships in: the components that append, the projector, the telemetry, the edge, the process
# manager that drives the market through it, the page.
# Match: the repository's apphost (bin\...) in a process command line, for restart and stop. Ready: a line of its log that
# says a component with neither a port nor a queue of its own is running.
# OnDemand: started by restart-component.ps1 for the lane that needs it, never by start-testbed.ps1 and not checked by check-testbed.ps1.
$Components = [ordered]@{
    accounting   = @{ Dir = "$WindletRoot\Windlet.Accounting\src\Host"; Port = 0; Queue = 'sbq-windlet-accounting'; Match = 'Windlet\.Accounting\\src\\Host\\bin\\Debug\\[^\\]+\\Host\.exe"?\s*$'
                      Cmd = 'dotnet run' }
    market       = @{ Dir = "$WindletRoot\Windlet.Market\src\Host"; Port = 0; Queue = 'sbq-windlet-market'; Match = 'Windlet\.Market\\src\\Host\\bin\\Debug\\[^\\]+\\Host\.exe"?\s*$'
                      Cmd = 'dotnet run' }
    synchroniser = @{ Dir = "$WindletRoot\Windlet.Synchroniser\src\Synchroniser"; Port = 5185; Match = 'Windlet\.Synchroniser\\src\\Synchroniser\\bin\\Debug\\[^\\]+\\Synchroniser\.exe"?\s*$'
                      Cmd = "set HankoIssuer=$Hanko&& set HankoAudience=localhost&& set HankoJwksEndpoint=$Hanko/.well-known/jwks.json&& dotnet run" }
    telemetry    = @{ Dir = "$WindletRoot\Windlet.Telemetry\src\Host"; Port = 0; Queue = 'windlet-telemetry'; Match = 'Windlet\.Telemetry\\src\\Host\\bin\\Debug\\[^\\]+\\Host\.exe"?\s*$'
                      Cmd = 'dotnet run' }
    api          = @{ Dir = "$WindletRoot\Windlet.Api"; Port = 5180; Match = 'Windlet\.Api\\src\\Api\\bin\\Debug\\[^\\]+\\Api\.exe"?\s*$'
                      Cmd = "set JwtSettings__Issuer=$Hanko&& set JwtSettings__Audience=localhost&& set JwtSettings__JwksEndpoint=$Hanko/.well-known/jwks.json&& set AdminJwtSettings__Issuer=$Hanko&& set AdminJwtSettings__Audience=localhost&& set AdminJwtSettings__JwksEndpoint=$Hanko/.well-known/jwks.json&& set Registry__SigningKeyFile=$RegistryDir\signing-key.pem&& dotnet run --project src/Api --launch-profile http" }
    gateway      = @{ OnDemand = $true; Dir = "$WindletRoot\Windlet.Gateway"; Port = 5194; Match = 'Windlet\.Gateway\\target\\debug\\windlet-gateway\.exe"?\s*$'
                      Cmd = "set WINDLET_GATEWAY_LISTEN=127.0.0.1:5194&& set WINDLET_GATEWAY_DOMAIN=localhost&& set WINDLET_URL=http://localhost:5180&& set WINDLET_PLATFORM_KEY=$PlatformKey&& set WINDLET_GATEWAY_KEY_BOUND_S=2&& cargo run" }
    'market-pm'  = @{ Dir = "$WindletRoot\Windlet.ProcessManagers\src\MarketPm"; Port = 0; Ready = 'market-pm: event-driven on'; Match = 'Windlet\.ProcessManagers\\src\\MarketPm\\bin\\Debug\\[^\\]+\\MarketPm\.exe"?\s*$'
                      Cmd = "set ProcessManager__BaasApiKey=$PlatformKey&& dotnet run" }
    ui           = @{ Dir = $(if ($env:WINDLET_UI_DIR) { $env:WINDLET_UI_DIR } else { "$WindletRoot\Windlet.Ui\frontend" }); Port = 5182; Match = 'vite(\.js"?)?\s+dev\s+--port 5182\s'
                      Cmd = "set MOCK_MODE=false&& set WINDLET_API_URL=http://localhost:5180&& set BEST_ENDPOINT=http://localhost:5180&& set SITE_URL=http://localhost:5182&& set VITE_HANKO_API_URL=$Hanko&& set HANKO_API_URL=$Hanko&& npx vite dev --port 5182 --strictPort" }
}

# The test-mode payment keys set-stripe-test-keys.ps1 kept: each reaches the one component that uses it through its environment
# alone, never a command line, and is not there at all until they are placed, so the payment surface stays dark.
$PaymentKeys = @{
    api        = @{ Payments__ApiKey = 'WINDLET_STRIPE_EDGE_KEY'; Payments__WebhookSecret = 'WINDLET_STRIPE_WEBHOOK_SECRET' }
    accounting = @{ PAYMENTS_API_KEY = 'WINDLET_STRIPE_ACCOUNTING_KEY' }
}

# The infra (docker): port, what it is, the container that serves it on this machine. All SHARED with Sudio and DotQuant but
# the telemetry store and the registry, Windlet's own (as windlet.io's telemetry-elasticsearch is apart from the read models'
# store), in Windlet's port block: Create makes it when it is not there yet.
$Infra = @(
    @{ Port = 9200; Name = 'Elasticsearch'; Container = 'elasticsearch9' },
    @{ Port = 5188; Name = 'Telemetry ES'; Container = 'windlet-telemetry-es'
       Create = @('run', '-d', '--name', 'windlet-telemetry-es', '-p', '5188:9200', '-e', 'discovery.type=single-node', '-e', 'xpack.security.enabled=false',
                  '-e', 'ES_JAVA_OPTS=-Xms512m -Xmx512m', '-e', 'cluster.name=windlet-telemetry-testbed', 'docker.elastic.co/elasticsearch/elasticsearch:9.2.0') },
    @{ Port = 5187; Name = 'Registry'; Container = 'windlet-registry'
       Create = @('run', '-d', '--name', 'windlet-registry', '-p', '5187:5000', '-v', "$RegistryDir\config.yml:/etc/distribution/config.yml:ro",
                  '-v', "$RegistryDir\jwks.json:/etc/distribution/jwks.json:ro", '-v', 'windlet-registry-data:/var/lib/registry', 'registry:3') },
    @{ Port = 5189; Name = 'Storage'; Container = 'windlet-storage'
       Create = @('run', '-d', '--name', 'windlet-storage', '-p', '5189:9000', '-e', "RUSTFS_ACCESS_KEY=$($Storage.AccessKey)", '-e', "RUSTFS_SECRET_KEY=$($Storage.SecretKey)",
                  '-v', 'windlet-storage-data:/data', 'rustfs/rustfs:latest') },
    @{ Port = 2113; Name = 'KurrentDB'; Container = 'kurrentdb-node' },
    @{ Port = 5672; Name = 'RabbitMQ'; Container = 'rabbitmq' }
)

function Test-Port($port) {
    Test-NetConnection -ComputerName localhost -Port $port -InformationLevel Quiet -WarningAction SilentlyContinue
}

function Wait-Port($port, $name, $tries = 80) {
    for ($i = 0; $i -lt $tries; $i++) {
        if (Test-Port $port) { Write-Host "$name up on :$port"; return $true }
        Start-Sleep -Seconds 3
    }
    Write-Host "TIMEOUT waiting for $name on :$port"; return $false
}

# A worker has no port: it is up when its queue has a consumer (RabbitMQ's management API, guest/guest locally); the start
# script refuses to start one beside another, so it is the one.
function Get-Consumers($queue) {
    $auth = @{ Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes('guest:guest')) }
    try { return (Invoke-RestMethod -Uri "http://localhost:15672/api/queues/%2F/$queue" -Headers $auth).consumers } catch { return 0 }
}

function Wait-Consumer($queue, $name, $tries = 80) {
    for ($i = 0; $i -lt $tries; $i++) {
        if ((Get-Consumers $queue) -ge 1) { Write-Host "$name consuming $queue"; return $true }
        Start-Sleep -Seconds 3
    }
    Write-Host "TIMEOUT waiting for $name to consume $queue"; return $false
}

function Wait-Log($name, $ready, $tries = 80) {
    $log = Join-Path $TestbedLogs "$name.log"
    for ($i = 0; $i -lt $tries; $i++) {
        if ((Test-Path $log) -and (Select-String -Path $log -SimpleMatch $ready -Quiet)) { Write-Host "$name running"; return $true }
        Start-Sleep -Seconds 3
    }
    Write-Host "TIMEOUT waiting for $name to log '$ready'"; return $false
}

# Waits for what says a component is up: its port, its queue's consumer, or its log's ready line.
function Wait-Component($name) {
    $c = $Components[$name]
    if ($c.Port -gt 0) { return Wait-Port $c.Port $name }
    if ($c.Queue) { return Wait-Consumer $c.Queue $name }
    if ($c.Ready) { return Wait-Log $name $c.Ready }
    return $true
}

# Detached (survives the Claude session), hidden, its output in testbed\logs\<name>.log.
function Start-Component($name) {
    $c = $Components[$name]
    New-Item -ItemType Directory -Force $TestbedLogs | Out-Null
    if ($name -eq 'ui' -and -not (Test-Path (Join-Path $c.Dir 'node_modules'))) {
        Push-Location $c.Dir; npm ci --no-audit --no-fund | Out-Null; Pop-Location
    }
    $log = Join-Path $TestbedLogs "$name.log"
    $keys = $PaymentKeys[$name]
    if ($keys) { foreach ($k in $keys.Keys) { Set-Item "env:$k" ([Environment]::GetEnvironmentVariable($keys[$k], 'User')) } }
    try {
        $p = Start-Process -FilePath 'cmd.exe' -ArgumentList '/c', "$($c.Cmd) > `"$log`" 2>&1" -WorkingDirectory $c.Dir -WindowStyle Hidden -PassThru
    } finally {
        if ($keys) { foreach ($k in $keys.Keys) { Remove-Item "env:$k" -ErrorAction SilentlyContinue } }
    }
    "$name=$($p.Id)" | Add-Content $TestbedPids
    Write-Host "started $name (wrapper pid $($p.Id)); log $log"
}

# What a component left running: its cmd wrapper (named by its log file) with every process under it, its apphost
# (started with no arguments, so never the gate's Release host or fake-node's own) or the UI's vite, also one an earlier
# stop left behind, and whatever holds its port. Vite listens on [::1] alone, which Get-NetTCPConnection does not list,
# so the UI is found by its command line.
function Stop-Component($name) {
    $c = $Components[$name]
    $log = [regex]::Escape((Join-Path $TestbedLogs "$name.log"))
    $procs = Get-CimInstance Win32_Process | Where-Object {
        $_.CommandLine -and ($_.CommandLine -match $log -or ($c.Match -and $_.CommandLine -match $c.Match))
    }
    foreach ($p in $procs) { taskkill /PID $p.ProcessId /T /F 2>&1 | Out-Null }
    if ($c.Port -gt 0) {
        Get-NetTCPConnection -LocalPort $c.Port -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess -Unique |
            ForEach-Object { Stop-Process -Id $_ -Force -ErrorAction SilentlyContinue }
    }
    Write-Host "stopped $name ($(@($procs).Count) process(es))"
}
