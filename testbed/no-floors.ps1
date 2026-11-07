# No node floors on the local testbed (spec#287): the lanes' nodes say no image room and measure no link that a size's default floors
# would take, so each size's floor still at its default is set to 0 by the testbed's administrator, through set-platform-setting as an
# administrator would. A floor set already, to 0 or to anything else, is left as it is, so it runs again at no cost; e2e-node-floors
# sets its own and puts back what it found. start-testbed.ps1 runs it; run it by hand on a testbed started some other way.
. "$PSScriptRoot\components.ps1"
$lane = 'http://localhost:5180/api/best/tenants/platform-001'
$asAdmin = @{ 'X-Api-Key' = $PlatformKey; 'X-On-Behalf-Of' = 'admin:e2e-admin-testbed' }
try {
    $floors = @((Invoke-RestMethod "$lane/queries/get-platform-settings" -Headers $asAdmin).settings | Where-Object { $_.name -match '^size\.[^.]+\.(image_room_bytes|download_bytes_per_second)$' -and $_.is_default -and $_.value -ne 0 })
    foreach ($f in $floors) {
        $envelope = @{ specversion = '1.0'; id = [guid]::NewGuid().ToString(); source = 'no-floors'; type = 'SetPlatformSetting'; datacontenttype = 'application/json'
                       dataschema = 'set-platform-setting/1.0'; data = @{ Name = $f.name; Value = '0' } } | ConvertTo-Json -Compress
        Invoke-RestMethod "$lane/commands" -Method Post -Headers $asAdmin -ContentType 'application/cloudevents+json' -Body $envelope | Out-Null
        Write-Host "no floor on the testbed: $($f.name) = 0"
    }
} catch {
    Write-Host "STOP: the testbed's node floors could not be set to 0 ($($_.Exception.Message)); is the API up on :5180?"
    exit 1
}
exit 0
