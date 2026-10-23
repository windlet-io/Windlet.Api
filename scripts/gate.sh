#!/usr/bin/env bash
# The local gate (SDLC.md section 4), the shape CI runs: build, test, then best-validate on the manifest of a host started here.
# Ends in GATE GREEN or stops at the first red step with a non-zero exit code.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
src="$root/src"
port="${WINDLET_GATE_PORT:-5181}"
url="http://localhost:$port"
log="${TMPDIR:-/tmp}/windlet-gate-api.log"

red() { echo "GATE RED: $1"; exit 1; }

echo "== build"
dotnet build "$src/Windlet.Api.slnx" --configuration Release --nologo -v q || red "build failed"
echo "== test"
dotnet test "$src/Windlet.Api.slnx" --configuration Release --no-build --nologo -v q || red "tests failed"

echo "== best-validate"
ASPNETCORE_ENVIRONMENT=Development dotnet run --project "$src/Api/Api.csproj" --configuration Release --no-build --urls "$url" >"$log" 2>&1 &
api=$!
trap 'kill $api 2>/dev/null || true' EXIT
up=0
for _ in $(seq 1 60); do
  sleep 0.5
  if curl -fs "$url/healthz" >/dev/null 2>&1; then up=1; break; fi
done
[ "$up" = 1 ] || { tail -30 "$log"; red "the host did not come up"; }

# A throwaway account and its key, minted the way the person does (here with the platform's dev credential), so the validator
# probes the tenant surface as an agent would.
account="$(cat /proc/sys/kernel/random/uuid 2>/dev/null || uuidgen | tr 'A-Z' 'a-z')"
platform="dev-only-platform-key-windlet"
envelope="{\"specversion\":\"1.0\",\"id\":\"$(cat /proc/sys/kernel/random/uuid 2>/dev/null || uuidgen)\",\"source\":\"gate\",\"type\":\"GenerateApiKey\",\"datacontenttype\":\"application/json\",\"dataschema\":\"generate-api-key/1.0\",\"data\":{\"TenantId\":\"$account\",\"Label\":\"gate\"}}"
key="$(curl -fs -X POST "$url/api/best/tenants/$account/commands" -H "X-Api-Key: $platform" -H "Content-Type: application/cloudevents+json" -d "$envelope" | sed -n 's/.*"access_token":"\([^"]*\)".*/\1/p')"
[ -n "$key" ] || red "no key for the validator"

npx --yes @behavioralstate/best-validate "$url" --tenant "$account" --api-key "$key" --probe-registration || red "best-validate failed"

echo "GATE GREEN"
