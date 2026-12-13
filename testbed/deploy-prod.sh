#!/usr/bin/env bash
# Deploys pushed Windlet images to windlet.io (SDLC: Windlet.Api/SDLC.md section 4). For each component, in the order given:
# find the DotQuant.Iac pull request on git.dotquant.io for the pushed sha, or, when there is none yet, have
# deploy-local.py (C:/code/deploy-local or ~/code/deploy-local) run the component's workflow here (its tests, the image, that pull request),
# squash-merge it, nudge the component's Argo CD Application (refresh=hard), wait for the rollout and for the replaced pod
# to be gone, and print the image the deployment runs; then, once windlet.io answers its /healthz and /.well-known/best,
# the site lane on windlet.io, and, when the admin UI was deployed, that admin.windlet.io answers.
#   bash Windlet.Api/testbed/deploy-prod.sh ui                          # the sha is the checkout's origin/main, as pushed
#   bash Windlet.Api/testbed/deploy-prod.sh synchroniser api ui         # the order a change ships in: accounting, market, fleet, memorising, synchroniser, telemetry, api, market-pm, gateway, ui, ui-admin
#   bash Windlet.Api/testbed/deploy-prod.sh api=<full sha>              # a sha of its own: one whose pull request exists
# deploy-local.py builds only a clean checkout at origin/main, so a sha with no pull request yet must be that.
# One component is live and checked before the next one's pull request is merged. Stops at a lookup on git.dotquant.io that
# failed, at a red deploy-local.py run, at a checkout it cannot build, and at a pull request that is not the workflow's own
# image bump.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
iac=DotQuant.Iac
# forgejo_pr.py (DotQuant.Iac's pull requests, on git.dotquant.io) and deploy-local.py: $DEPLOY_LOCAL, else C:/code/deploy-local on
# Windows, else ~/code/deploy-local.
deploy_local=${DEPLOY_LOCAL:-}
for d in C:/code/deploy-local "$HOME/code/deploy-local"; do [ -n "$deploy_local" ] || { [ -f "$d/deploy-local.py" ] && deploy_local=$d; }; done
[ -n "$deploy_local" ] || { echo "no deploy-local checkout at C:/code/deploy-local or ~/code/deploy-local; set DEPLOY_LOCAL to one"; exit 1; }
declare -A repo=([accounting]=Windlet.Accounting [market]=Windlet.Market [fleet]=Windlet.Fleet [memorising]=Windlet.Memorising [synchroniser]=Windlet.Synchroniser [telemetry]=Windlet.Telemetry [api]=Windlet.Api [market-pm]=Windlet.ProcessManagers [ui]=Windlet.Ui [ui-admin]=Windlet.Ui.Admin [gateway]=Windlet.Gateway)
# Windlet.Ui.Admin's workflow names its pull request's branch update-windlet-admin-ui-image-<sha>; every other one's is the component's.
declare -A branch_name=([ui-admin]=admin-ui)

# The pull request from a branch as "<number> <state>", nothing when there is none; a lookup that failed stops the deploy.
find_pr() {
  local out rc=0
  out=$(python "$deploy_local/forgejo_pr.py" find --head "$1" 2>/dev/null | tr -d '\r') || rc=$?
  if [ "$rc" -eq 0 ]; then awk '{print substr($1,2), $2}' <<<"$out"; return; fi
  [ "$rc" -eq 3 ] && return
  echo "could not ask git.dotquant.io for the pull request from $1 (forgejo_pr.py find exited $rc; run it to see why); deploy nothing" >&2
  return 1
}

comps=() shas=()
for arg in "$@"; do
  comp=${arg%%=*}
  [ -n "${repo[$comp]:-}" ] || { echo "unknown component '$comp'; one of accounting market fleet memorising synchroniser telemetry api market-pm ui ui-admin gateway"; exit 1; }
  if [[ "$arg" == *=* ]]; then sha=${arg#*=}; else git -C "$root/${repo[$comp]}" fetch -q origin; sha=$(git -C "$root/${repo[$comp]}" rev-parse origin/main); fi
  [ ${#sha} -eq 40 ] || { echo "$comp: '$sha' is not a full sha"; exit 1; }
  comps+=("$comp"); shas+=("$sha")
done
[ ${#comps[@]} -gt 0 ] || { echo "usage: deploy-prod.sh <component>[=<sha>] ..."; exit 1; }

for i in "${!comps[@]}"; do
  comp=${comps[$i]} sha=${shas[$i]} dep="windlet-${comps[$i]}"
  branch="update-windlet-${branch_name[$comp]:-$comp}-image-$sha"
  pr=$(find_pr "$branch")
  if [ -z "$pr" ]; then
    co="$root/${repo[$comp]}"
    git -C "$co" fetch -q origin
    checkout=$(git -C "$co" rev-parse HEAD) main=$(git -C "$co" rev-parse origin/main) dirty=$(git -C "$co" status --porcelain)
    [ "$checkout" = "$sha" ] && [ "$main" = "$sha" ] && [ -z "$dirty" ] || {
      echo "$comp: no pull request $branch yet, and deploy-local.py builds only a clean checkout at origin/main: ${repo[$comp]} is at ${checkout:0:7}${dirty:+ with uncommitted changes}, origin/main at ${main:0:7}, ${sha:0:7} asked"; exit 1; }
    echo "$comp: no pull request $branch yet: deploy-local.py runs ${repo[$comp]}'s workflow"
    python "$deploy_local/deploy-local.py" "$co"
    pr=$(find_pr "$branch")
    [ -n "$pr" ] || { echo "$comp: deploy-local.py opened no pull request $branch"; exit 1; }
  fi
  num=${pr%% *} state=${pr##* }
  echo "$comp: $iac#$num $state"
  if [ "$state" = "open" ]; then
    # Merged unread only when it is what the workflow opens: a branch of DotQuant.Iac itself, moving this component's image
    # alone, merged at the head that was read.
    head=$(python "$deploy_local/forgejo_pr.py" view "$num" --json | python -c 'import json, sys; p = json.load(sys.stdin); print("FORK" if p["fork"] else p["head_sha"])' | tr -d '\r')
    [ ${#head} -eq 40 ] || { echo "$comp: $iac#$num comes from a fork (or could not be read: $head); merge nothing"; exit 1; }
    files=$(python "$deploy_local/forgejo_pr.py" files "$num" | tr -d '\r' | paste -sd' ')
    [ "$files" = "upcloud/windlet/$comp/base/deployment.yaml" ] || { echo "$comp: $iac#$num is not the workflow's image bump (it changes: $files); merge nothing"; exit 1; }
    diff=$(python "$deploy_local/forgejo_pr.py" diff "$num") && [ -n "$diff" ] || { echo "$comp: could not read $iac#$num's diff; merge nothing"; exit 1; }
    other=$(printf '%s\n' "$diff" | tr -d '\r' | grep -E '^[-+]' | grep -vE '^(\+\+\+|---) ' | grep -vE "^[-+] *image: (ghcr\.io|git\.dotquant\.io)/amarcode-studios/windlet-$comp:[0-9a-f]{40}$" || true)
    [ -z "$other" ] || { echo "$comp: $iac#$num changes more than the image line; merge nothing"; echo "$other"; exit 1; }
    python "$deploy_local/forgejo_pr.py" merge "$num" --squash --head "$head" >/dev/null
    echo "$comp: merged $iac#$num"
  elif [ "$state" != "merged" ]; then
    echo "$comp: $iac#$num is $state without a merge; nothing to deploy"; exit 1
  fi
  kubectl annotate application -n argocd "$dep" argocd.argoproj.io/refresh=hard --overwrite >/dev/null
  image=""
  for _ in $(seq 1 60); do
    image=$(kubectl get deploy -n windlet "$dep" -o jsonpath='{.spec.template.spec.containers[0].image}')
    [[ "$image" == *"$sha" ]] && break
    sleep 5
  done
  [[ "$image" == *"$sha" ]] || { echo "$dep is not on ${sha:0:7} (it runs $image)"; exit 1; }
  kubectl rollout status -n windlet "deploy/$dep" --timeout=600s
  # The rollout is done once the new pod is ready, while the old one is still terminating (windlet-ui's preStop sleep, which
  # keeps it answering while the ingress learns it is going): wait until every pod left runs the sha, so nothing after
  # this meets the old one.
  pods=""
  for _ in $(seq 1 60); do
    pods=$(kubectl get pods -n windlet -l "app=$dep" -o jsonpath='{range .items[*]}{.spec.containers[0].image}{"\n"}{end}')
    [ -n "$pods" ] && ! grep -qv -- "$sha\$" <<<"$pods" && break
    sleep 2
  done
  [ -n "$pods" ] && ! grep -qv -- "$sha\$" <<<"$pods" || { echo "$dep still has a pod off ${sha:0:7} two minutes after the rollout"; exit 1; }
  echo "$dep runs $image"
done

deadline=$((SECONDS + 120))
until curl -fsS --max-time 10 -o /dev/null https://windlet.io/healthz && curl -fsS --max-time 10 -o /dev/null https://windlet.io/.well-known/best; do
  [ "$SECONDS" -lt "$deadline" ] || { echo "windlet.io/healthz and /.well-known/best did not both answer 200 within two minutes of the rollout"; exit 1; }
  sleep 5
done
WINDLET_SITE=https://windlet.io PYTHONIOENCODING=utf-8 python "$here/e2e-site.py"
if [[ " ${comps[*]} " == *" ui-admin "* ]]; then
  deadline=$((SECONDS + 120))
  until curl -fsS --max-time 10 -o /dev/null https://admin.windlet.io/; do
    [ "$SECONDS" -lt "$deadline" ] || { echo "admin.windlet.io did not answer 200 within two minutes of the rollout"; exit 1; }
    sleep 5
  done
  echo "admin.windlet.io answers"
fi
