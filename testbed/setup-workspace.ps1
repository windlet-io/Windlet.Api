# Makes a Windlet workspace from a clone of Windlet.Api: the folder Windlet.Api sits in gets the other four repositories
# beside it, and a CLAUDE.md that points a session started there at the lifecycle. Run it once after the first clone, and
# again whenever; it changes nothing that is there already.
#   git clone git@github.com:Amarcode-Studios/Windlet.Api.git <workspace>\Windlet.Api
#   pwsh <workspace>\Windlet.Api\testbed\setup-workspace.ps1
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$origin = (git -C (Split-Path -Parent $PSScriptRoot) remote get-url origin) -replace 'Windlet\.Api(\.git)?$', ''
foreach ($repo in 'Windlet.Accounting', 'Windlet.Synchroniser', 'Windlet.Ui', 'Windlet.Node') {
    $dir = Join-Path $root $repo
    if (Test-Path (Join-Path $dir '.git')) { Write-Host "$repo is there"; continue }
    git clone "$origin$repo.git" $dir
    if ($LASTEXITCODE -ne 0) { Write-Host "STOP: could not clone $repo from $origin"; exit 1 }
}

$claude = Join-Path $root 'CLAUDE.md'
if (-not (Test-Path $claude)) {
    @'
# CLAUDE.md

This folder is a Windlet workspace: Windlet.Accounting, Windlet.Synchroniser, Windlet.Api, Windlet.Ui and Windlet.Node side by side. How
a change gets from a requirement to windlet.io is `Windlet.Api/SDLC.md`, the one lifecycle of the five repositories; the
local testbed is `Windlet.Api/TESTBED.md`; the review gate is `/windlet-review` (`Windlet.Api/.claude/skills`). Each
repository's own rules are its `.github/instructions/general.instructions.md`, read by its `CLAUDE.md`. This file is made by `Windlet.Api/testbed/setup-workspace.ps1`: change the
lifecycle there, never here.
'@ | Set-Content -Path $claude -Encoding utf8
    Write-Host "wrote $claude"
}
Write-Host "Workspace ready at $root. Next: Windlet.Api/TESTBED.md (docker infra, then testbed/start-testbed.ps1)."
