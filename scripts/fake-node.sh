#!/usr/bin/env bash
# fake-node.ps1 for Linux and macOS, the same lane: starts the API unless one answers, opens a throwaway account, registers a
# node on it, runs its orders end to end and shows each order's end. `bash scripts/fake-node.sh` runs once and exits 0 when
# both medium orders finished; `--keep` leaves the node running and the account standing. THE RULE (TESTBED.md): the account
# is cleaned up afterwards, whatever happened, and a cleanup that could not finish fails the run.
set -uo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
src="$root/src"
url="${WINDLET_URL:-http://localhost:5180}"
keep=0
[[ "${1:-}" == "--keep" ]] && keep=1

healthy() { [[ "$(curl -s -o /dev/null -w '%{http_code}' --max-time 2 "$url/healthz")" == 200 ]]; }

api=""
account=""
child=""
code=1
stop_api() { [[ -n "$api" ]] && kill "$api" 2>/dev/null; api=""; return 0; }
# The cleanup revokes the node's key through the API, so it runs before the API this script started stops; on EXIT, so an
# interrupt or a timeout still reaches it, as fake-node.ps1's finally does.
finish() {
    trap - EXIT
    trap '' INT TERM
    [[ -n "$child" ]] && kill "$child" 2>/dev/null && wait "$child" 2>/dev/null
    if [[ -n "$account" ]]; then
        if ((keep)); then echo "--keep: $account left standing"
        else python3 "$root/testbed/e2e_support.py" cleanup "$account" || code=1
        fi
    fi
    stop_api
    exit "$code"
}
trap finish EXIT
trap 'code=130; exit' INT TERM
# In the background and waited for, so a signal to this shell alone runs the trap at once instead of after the child ends.
run() { "$@" & child=$!; wait "$child"; local status=$?; child=""; return "$status"; }

up=0
healthy && up=1
# Built every time, since the fake node runs from its binary: the whole solution when this script starts the API, the fake
# node alone when an API answers already (the testbed's holds its own Debug binaries).
if ((up)); then build="$src/FakeNode/FakeNode.csproj"; else build="$src/Windlet.Api.slnx"; fi
dotnet build "$build" --nologo -v q || exit
if ((!up)); then
    echo "== starting the API at $url"
    ASPNETCORE_ENVIRONMENT=Development dotnet run --project "$src/Api/Api.csproj" --no-build --urls "$url" &
    api=$!
    for ((i = 0; i < 60 && !up; i++)); do sleep 0.5; healthy && up=1; done
    ((up)) || { echo "the API did not come up"; exit; }
fi

# THE RULE: nothing is published until Accounting consumes its queue, so the account cannot be made after the cleanup.
export PYTHONIOENCODING=utf-8
run python3 "$root/testbed/e2e_support.py" ready || exit

account="e2e-$(python3 -c 'import uuid; print(uuid.uuid4())')"
echo "== the fake node, on account $account"
args=(run --project "$src/FakeNode/FakeNode.csproj" --no-build -- --order)
((keep)) || args+=(--once)
WINDLET_URL="$url" WINDLET_ACCOUNT="$account" WINDLET_EMAIL="$account@example.com" run dotnet "${args[@]}"
code=$?
if ((code == 0)); then echo "FAKE NODE: the order ran end to end"; else echo "FAKE NODE: the orders did not finish one at a time"; fi
