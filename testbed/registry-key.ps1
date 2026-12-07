# The registry's signing key (Windlet.Ui#44): a P-256 key the API signs the registry's tokens with, and the JWKS the registry trusts
# them by, its public half under its RFC 7638 thumbprint (the kid every token names). The key is a secret: written to a file
# only, never printed. The testbed makes one into testbed\registry (git-ignored); on the cluster its PEM goes straight into a
# sealed secret and the JWKS into the registry's config map.
function New-RegistryKey {
    $key = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $q = $key.ExportParameters($false).Q
    $b64 = { param($bytes) [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') }
    $x = & $b64 $q.X; $y = & $b64 $q.Y
    $thumbprint = & $b64 ([System.Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("{`"crv`":`"P-256`",`"kty`":`"EC`",`"x`":`"$x`",`"y`":`"$y`"}")))
    $jwks = @{ keys = @(@{ kty = 'EC'; crv = 'P-256'; x = $x; y = $y; kid = $thumbprint; use = 'sig'; alg = 'ES256' }) } | ConvertTo-Json -Depth 4 -Compress
    [pscustomobject]@{ Pem = $key.ExportPkcs8PrivateKeyPem(); Jwks = $jwks; Kid = $thumbprint }
}

# The testbed's key and JWKS, made once.
function Initialize-RegistryKey($dir) {
    $pem = Join-Path $dir 'signing-key.pem'
    $jwks = Join-Path $dir 'jwks.json'
    if ((Test-Path $pem) -and (Test-Path $jwks)) { return }
    New-Item -ItemType Directory -Force $dir | Out-Null
    $k = New-RegistryKey
    [IO.File]::WriteAllText($pem, $k.Pem)
    [IO.File]::WriteAllText($jwks, $k.Jwks)
    Write-Host "made the testbed registry's signing key (kid $($k.Kid))"
}
