# Makes a Windlet workspace from a clone of Windlet.Api: the folder Windlet.Api sits in gets the other ten repositories
# beside it, and a CLAUDE.md that points a session started there at the lifecycle. Run it once after the first clone, and
# again whenever: it clones only what is missing, and writes the workspace CLAUDE.md afresh (it is generated, never edited).
#   git clone ssh://git@git.dotquant.io:2222/amarcode-studios/Windlet.Api.git <workspace>\Windlet.Api
#   pwsh <workspace>\Windlet.Api\testbed\setup-workspace.ps1
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
# The other repositories come from amarcode-studios on git.dotquant.io even when Windlet.Api is a contributor's fork: over
# the clone's own transport when it is amarcode-studios', else over https.
$origin = (git -C (Split-Path -Parent $PSScriptRoot) remote get-url origin) -replace 'Windlet\.Api(\.git)?$', ''
if ($origin -notmatch '^(https://([^@/]+@)?git\.dotquant\.io(:443)?|ssh://git@git\.dotquant\.io:2222)/amarcode-studios/$') { $origin = 'https://git.dotquant.io/amarcode-studios/' }
foreach ($repo in 'Windlet.Accounting', 'Windlet.Market', 'Windlet.Fleet', 'Windlet.Memorising', 'Windlet.Synchroniser', 'Windlet.Telemetry', 'Windlet.ProcessManagers', 'Windlet.Ui', 'Windlet.Ui.Admin', 'Windlet.Node', 'Windlet.Gateway') {
    $dir = Join-Path $root $repo
    if (Test-Path (Join-Path $dir '.git')) { Write-Host "$repo is there"; continue }
    git clone "$origin$repo.git" $dir
    if ($LASTEXITCODE -ne 0) { Write-Host "STOP: could not clone $repo from $origin"; exit 1 }
}

$claude = Join-Path $root 'CLAUDE.md'
@'
# CLAUDE.md

This folder is a Windlet workspace: Windlet.Accounting, Windlet.Market, Windlet.Fleet, Windlet.Memorising, Windlet.Synchroniser, Windlet.Telemetry, Windlet.ProcessManagers,
Windlet.Api, Windlet.Ui, Windlet.Ui.Admin, Windlet.Node and Windlet.Gateway side by side.
How a change gets from a requirement to windlet.io is `Windlet.Api/SDLC.md`, the one lifecycle of the twelve repositories; the
flow, the kinds of component (processing component, process manager, projector, edge, relay) and what an event may record are
`Windlet.Api/ARCHITECTURE.md`, which every design and implementation adheres to, read before designing anything or giving any
component a new job, and raised with the owner when a spec conflicts with it; the local testbed is `Windlet.Api/TESTBED.md`;
the review gate is `/windlet-review` (`Windlet.Api/.claude/skills`). Each
repository's own rules are its `.github/instructions/general.instructions.md`, read by its
`CLAUDE.md`. This file is made by `Windlet.Api/testbed/setup-workspace.ps1`, afresh on every run: change it there,
never here.
'@ | Set-Content -Path $claude -Encoding utf8
Write-Host "wrote $claude"
Write-Host "Workspace ready at $root. Next: Windlet.Api/TESTBED.md (docker infra, then testbed/start-testbed.ps1)."
