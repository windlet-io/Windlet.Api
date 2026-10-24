# Stops everything start-testbed.ps1 started: each component's cmd wrapper, its apphost and whatever holds its port.
# The shared docker containers are left running: Sudio's and DotQuant's testbeds use them too.
. "$PSScriptRoot\components.ps1"
foreach ($name in @($Components.Keys)) { Stop-Component $name }
Remove-Item $TestbedPids -ErrorAction SilentlyContinue
