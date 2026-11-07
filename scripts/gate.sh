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
dotnet test "$src/Windlet.Api.slnx" --configuration Release --no-build --nologo -v q --logger "console;verbosity=minimal" || red "tests failed"

echo "== best-validate"
# On the real pipeline served on a port over the fake of Windlet.Accounting (src/Tests/BestValidateTests.cs): no broker, no
# Elasticsearch, the same in CI as here.
WINDLET_GATE_PORT="$port" dotnet test "$src/Tests/Tests.csproj" --configuration Release --no-build --nologo -v q --filter "TestCategory=BestValidate" --logger "console;verbosity=normal" || red "best-validate failed"

echo "GATE GREEN"
