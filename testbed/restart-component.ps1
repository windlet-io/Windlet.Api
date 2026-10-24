# Restarts named components after a change (the rest keep running): kills the component's wrapper, apphost and port so
# the rebuild takes (a live host holds its DLLs), then starts it the start script's way and waits for its port.
#   pwsh Windlet.Api/testbed/restart-component.ps1 api
#   pwsh Windlet.Api/testbed/restart-component.ps1 accounting market synchroniser
param([Parameter(Mandatory = $true, ValueFromRemainingArguments = $true)][string[]]$Names)
. "$PSScriptRoot\components.ps1"
foreach ($name in $Names) {
    if (-not $Components.Contains($name)) { Write-Host "unknown component '$name'; one of $(@($Components.Keys) -join ', ')"; exit 1 }
}
foreach ($name in $Names) {
    Stop-Component $name
    Start-Component $name
    if (-not (Wait-Component $name)) { exit 1 }
}
