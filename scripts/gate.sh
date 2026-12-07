#!/usr/bin/env bash
# The local gate (SDLC.md section 4), the shape CI runs: build, test, then best-validate on the manifest of a host a test serves.
# Ends in GATE GREEN or stops at the first red step with a non-zero exit code.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
src="$root/src"
port="${WINDLET_GATE_PORT:-5181}"

red() { echo "GATE RED: $1"; exit 1; }

echo "== build"
dotnet build "$src/Windlet.Api.slnx" --configuration Release --nologo -v q || red "build failed"
echo "== test"
# The fixtures run in parallel (src/Tests/Parallel.cs): one worker a core, and at least 8, since many tests wait on the live stream's
# windows rather than compute, so a runner of two cores still runs eight at once (Windlet.Ui#193).
workers=$(nproc 2>/dev/null || echo 8); [ "$workers" -lt 8 ] && workers=8
dotnet test "$src/Windlet.Api.slnx" --configuration Release --no-build --nologo -v q --logger "console;verbosity=minimal" -- NUnit.NumberOfTestWorkers="$workers" || red "tests failed"

echo "== best-validate"
# On the real pipeline served on a port over the fake of Windlet.Accounting (src/Tests/BestValidateTests.cs): no broker, no
# Elasticsearch, the same in CI as here.
WINDLET_GATE_PORT="$port" dotnet test "$src/Tests/Tests.csproj" --configuration Release --no-build --nologo -v q --filter "TestCategory=BestValidate" --logger "console;verbosity=normal" || red "best-validate failed"

echo "GATE GREEN"
