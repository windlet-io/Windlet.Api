#!/usr/bin/env bash
# Deploys pushed Windlet images to windlet.io (SDLC: Windlet.Api/SDLC.md section 4). For each component, in the order given:
# wait for the DotQuant.Iac pull request CI opens for the pushed sha, squash-merge it, nudge the component's Argo CD
# Application (refresh=hard), wait for the rollout and print the image the deployment runs; then the site lane on windlet.io.
#   bash Windlet.Api/testbed/deploy-prod.sh ui                          # the sha is the checkout's origin/main, as pushed
#   bash Windlet.Api/testbed/deploy-prod.sh synchroniser api ui         # the order a change ships in: accounting, synchroniser, api, ui
#   bash Windlet.Api/testbed/deploy-prod.sh api=<full sha>              # a sha of its own
# Waits on CI's outcome and the pull request list, then on the deployed image; stops at a red CI run.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
iac=Amarcode-Studios/DotQuant.Iac
declare -A repo=([accounting]=Windlet.Accounting [synchroniser]=Windlet.Synchroniser [api]=Windlet.Api [ui]=Windlet.Ui)

comps=() shas=()
for arg in "$@"; do
  comp=${arg%%=*}
  [ -n "${repo[$comp]:-}" ] || { echo "unknown component '$comp'; one of accounting synchroniser api ui"; exit 1; }
  if [[ "$arg" == *=* ]]; then sha=${arg#*=}; else git -C "$root/${repo[$comp]}" fetch -q origin; sha=$(git -C "$root/${repo[$comp]}" rev-parse origin/main); fi
  [ ${#sha} -eq 40 ] || { echo "$comp: '$sha' is not a full sha"; exit 1; }
  comps+=("$comp"); shas+=("$sha")
done
[ ${#comps[@]} -gt 0 ] || { echo "usage: deploy-prod.sh <component>[=<sha>] ..."; exit 1; }

for i in "${!comps[@]}"; do
  comp=${comps[$i]} sha=${shas[$i]}
  branch="update-windlet-$comp-image-$sha"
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
  if [ "$state" = "OPEN" ]; then gh pr merge -R "$iac" "$num" --squash --delete-branch >/dev/null; echo "$comp: merged $iac#$num"; fi
done

for comp in "${comps[@]}"; do
  kubectl annotate application -n argocd "windlet-$comp" argocd.argoproj.io/refresh=hard --overwrite >/dev/null
done

for i in "${!comps[@]}"; do
  comp=${comps[$i]} sha=${shas[$i]} dep="windlet-${comps[$i]}"
  image=""
  for _ in $(seq 1 60); do
    image=$(kubectl get deploy -n windlet "$dep" -o jsonpath='{.spec.template.spec.containers[0].image}')
    [[ "$image" == *"$sha" ]] && break
    sleep 5
  done
  [[ "$image" == *"$sha" ]] || { echo "$dep is not on ${sha:0:7} (it runs $image)"; exit 1; }
  kubectl rollout status -n windlet "deploy/$dep" --timeout=600s
  echo "$dep runs $image"
done

WINDLET_SITE=https://windlet.io PYTHONIOENCODING=utf-8 python "$here/e2e-site.py"
