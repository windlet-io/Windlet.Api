# The testbed's payment keys (Windlet.Ui#96), placed by the person who made them, in a terminal of their own: asked for masked, refused
# unless test-mode, kept as user environment variables under names nothing reads but Start-Component (components.ps1), which hands
# each to the one component that uses it. Never in a file of a repository, never printed, never on a command line.
#
#   WINDLET_STRIPE_EDGE_KEY         Windlet.Api: Checkout Sessions, Customers and Customer Portal, write
#   WINDLET_STRIPE_ACCOUNTING_KEY   Windlet.Accounting: Refunds write, Checkout Sessions read
#   WINDLET_STRIPE_WEBHOOK_SECRET   Windlet.Api: asked of `stripe listen`, so nobody copies it
#
# Before it: `stripe login`, choosing the sandbox. After it: restart-component.ps1 accounting, then restart-component.ps1 api.
$ErrorActionPreference = 'Stop'

function Read-TestKey($label) {
    $secure = Read-Host -AsSecureString "$label (rk_test_...)"
    $key = [Net.NetworkCredential]::new('', $secure).Password
    if ($key -notmatch '^(rk|sk)_test_\S+$') { throw "$label is not a test-mode key: nothing was stored." }
    return $key
}

$edge = Read-TestKey 'The edge''s restricted key'
$accounting = Read-TestKey 'Accounting''s restricted key'
$secret = (& stripe listen --print-secret 2>$null | Select-Object -First 1)
if ("$secret" -notmatch '^whsec_\S+$') { throw 'stripe listen gave no signing secret: run stripe login first. Nothing was stored.' }

[Environment]::SetEnvironmentVariable('WINDLET_STRIPE_EDGE_KEY', $edge, 'User')
[Environment]::SetEnvironmentVariable('WINDLET_STRIPE_ACCOUNTING_KEY', $accounting, 'User')
[Environment]::SetEnvironmentVariable('WINDLET_STRIPE_WEBHOOK_SECRET', $secret, 'User')
Write-Host 'Stored. Restart accounting and api on the testbed for them to take effect.'
