#!/usr/bin/env bash
# Deploys pushed Windlet images to windlet.io (SDLC: Windlet.Api/SDLC.md section 4). For each component, in the order given:
# wait for the DotQuant.Iac pull request CI opens for the pushed sha, squash-merge it, nudge the component's Argo CD
# Application (refresh=hard), wait for the rollout and for the replaced pod to be gone, and print the image the deployment
# runs; then, once windlet.io answers its /healthz and /.well-known/best, the site lane on windlet.io, and, when the admin UI
# was deployed, that admin.windlet.io answers.
#   bash Windlet.Api/testbed/deploy-prod.sh ui                          # the sha is the checkout's origin/main, as pushed
#   bash Windlet.Api/testbed/deploy-prod.sh synchroniser api ui         # the order a change ships in: accounting, market, fleet, synchroniser, telemetry, api, market-pm, gateway, ui, ui-admin
#   bash Windlet.Api/testbed/deploy-prod.sh api=<full sha>              # a sha of its own
# One component is live and checked before the next one's pull request is merged. Stops at a red CI run, and at a pull
# request that is not CI's own image bump.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
iac=Amarcode-Studios/DotQuant.Iac
declare -A repo=([accounting]=Windlet.Accounting [market]=Windlet.Market [fleet]=Windlet.Fleet [synchroniser]=Windlet.Synchroniser [telemetry]=Windlet.Telemetry [api]=Windlet.Api [market-pm]=Windlet.ProcessManagers [ui]=Windlet.Ui [ui-admin]=Windlet.Ui.Admin [gateway]=Windlet.Gateway)
# Windlet.Ui.Admin's CI names its pull request's branch update-windlet-admin-ui-image-<sha>; every other one's is the component's.
declare -A branch_name=([ui-admin]=admin-ui)

comps=() shas=()
for arg in "$@"; do
  comp=${arg%%=*}
  [ -n "${repo[$comp]:-}" ] || { echo "unknown component '$comp'; one of accounting market fleet synchroniser telemetry api market-pm ui ui-admin gateway"; exit 1; }
  if [[ "$arg" == *=* ]]; then sha=${arg#*=}; else git -C "$root/${repo[$comp]}" fetch -q origin; sha=$(git -C "$root/${repo[$comp]}" rev-parse origin/main); fi
  [ ${#sha} -eq 40 ] || { echo "$comp: '$sha' is not a full sha"; exit 1; }
  comps+=("$comp"); shas+=("$sha")
done
[ ${#comps[@]} -gt 0 ] || { echo "usage: deploy-prod.sh <component>[=<sha>] ..."; exit 1; }

for i in "${!comps[@]}"; do
  comp=${comps[$i]} sha=${shas[$i]} dep="windlet-${comps[$i]}"
  branch="update-windlet-${branch_name[$comp]:-$comp}-image-$sha"
  pr=""
  for _ in $(seq 1 120); do
    pr=$(gh pr list -R "$iac" --state all --head "$branch" --json number,state --jq '.[0] | "\(.number) \(.state)"' 2>/dev/null || true)
    [ -n "$pr" ] && [ "$pr" != "null null" ] && break
    pr=""
    run=$(gh run list -R "Amarcode-Studios/${repo[$comp]}" --commit "$sha" --json conclusion --jq '.[0].conclusion' 2>/dev/null || true)
    [ "$run" = "failure" ] || [ "$run" = "cancelled" ] && { echo "$comp: CI on ${sha:0:7} ended $run; nothing to deploy"; exit 1; }
    sleep 10
  done
  [ -n "$pr" ] || { echo "$comp: no pull request $branch after 20 minutes"; exit 1; }
  num=${pr%% *} state=${pr##* }
  echo "$comp: $iac#$num $state"
  if [ "$state" = "OPEN" ]; then
    # Merged unread only when it is what CI opens: a branch of DotQuant.Iac itself, moving this component's image alone.
    files=$(gh pr view -R "$iac" "$num" --json isCrossRepository,files --jq 'if .isCrossRepository then "FORK" else ([.files[].path] | join(" ")) end')
    [ "$files" = "upcloud/windlet/$comp/base/deployment.yaml" ] || { echo "$comp: $iac#$num is not CI's image bump (it changes: $files); merge nothing"; exit 1; }
    diff=$(gh pr diff -R "$iac" "$num") && [ -n "$diff" ] || { echo "$comp: could not read $iac#$num's diff; merge nothing"; exit 1; }
    other=$(printf '%s\n' "$diff" | grep -E '^[-+]' | grep -vE '^(\+\+\+|---) ' | grep -vE "^[-+] *image: (ghcr\.io|git\.dotquant\.io)/amarcode-studios/windlet-$comp:[0-9a-f]{40}$" || true)
    [ -z "$other" ] || { echo "$comp: $iac#$num changes more than the image line; merge nothing"; echo "$other"; exit 1; }
    gh pr merge -R "$iac" "$num" --squash --delete-branch >/dev/null
    echo "$comp: merged $iac#$num"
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
