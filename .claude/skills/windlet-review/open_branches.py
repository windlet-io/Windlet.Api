"""Lists a workspace's open work: every local branch (main first) with commits not on origin/main, and every uncommitted change.

    python open_branches.py <target> [<target> ...]

A target is a folder of repositories (every git repo directly under it is listed), or one repository, optionally with a
branch prefix after a colon (`C:/code/x/Some.Iac:synion/` lists only that repo's `synion/*` branches: an IaC repo shared
with another workspace). Fetches origin first, so "ahead" is against the remote main as it is now. One block per repo
that has something open; `NOTHING OPEN` when nothing is.
"""
import json
import os
import re
import subprocess
import sys


def git(repo, *args):
    r = subprocess.run(["git", "-C", repo, *args], capture_output=True, text=True, encoding="utf-8", errors="replace")
    return r.stdout.strip() if r.returncode == 0 else ""


def pr_state(path, branch):
    """The branch's newest PR on GitHub (MERGED, CLOSED or OPEN, with its number), or 'no PR'."""
    url = git(path, "remote", "get-url", "origin")
    slug = re.sub(r"\.git$", "", re.sub(r"^.*github(?:-[\w-]+)?(?:\.com)?[:/]", "", url))
    r = subprocess.run(["gh", "pr", "list", "-R", slug, "--head", branch, "--state", "all", "--json", "number,state", "--limit", "1"],
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    prs = json.loads(r.stdout or "[]") if r.returncode == 0 else []
    return f"PR #{prs[0]['number']} {prs[0]['state']}" if prs else "no PR"


def repos(targets):
    for target in targets:
        path, _, prefix = target.partition(":") if not re.match(r"^[A-Za-z]:[\\/]", target) else (target[:2] + target[2:].partition(":")[0], ":", target[2:].partition(":")[2])
        path = path.rstrip("\\/")
        ours = (lambda p: lambda b: b.startswith(p))(prefix) if prefix else (lambda b: True)
        if os.path.isdir(os.path.join(path, ".git")):
            yield os.path.basename(path), path, ours
        elif os.path.isdir(path):
            for name in sorted(os.listdir(path)):
                sub = os.path.join(path, name)
                if os.path.isdir(os.path.join(sub, ".git")):
                    yield name, sub, ours


def main():
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    found = False
    for name, path, ours in repos(sys.argv[1:]):
        git(path, "fetch", "-q", "origin")
        base = "origin/main" if git(path, "rev-parse", "--verify", "-q", "origin/main") else "origin/master"
        current = git(path, "branch", "--show-current")
        branches = []
        heads = git(path, "for-each-ref", "refs/heads", "--format=%(refname:short)").splitlines()
        # main first: the work is made on main and reviewed before the push (Windlet.Api/SDLC.md section 4).
        for branch in sorted(heads, key=lambda b: b not in ("main", "master")):
            if not ours(branch) and branch not in ("main", "master"):
                continue
            ahead = int(git(path, "rev-list", "--count", f"{base}..{branch}") or 0)
            if ahead:
                subjects = git(path, "log", "--format=%h %s", f"{base}..{branch}").splitlines()
                pushed = bool(git(path, "rev-parse", "--verify", "-q", f"origin/{branch}"))
                branches.append((branch, ahead, pushed, subjects, pr_state(path, branch)))
        # Uncommitted changes, never an IaC's git-ignored secret twins.
        dirty = [l for l in git(path, "status", "--porcelain").splitlines() if not l.endswith("-secret.yaml")]
        if not branches and not dirty:
            continue
        found = True
        print(f"== {name}  ({path})  current: {current}  base: {base}")
        for branch, ahead, pushed, subjects, pr in branches:
            if branch in ("main", "master"):
                print(f"   {branch}: {ahead} commit(s) not pushed")
            else:
                print(f"   branch {branch}: {ahead} commit(s) ahead{'' if pushed else ', not pushed'}, {pr}")
            for s in subjects[:12]:
                print(f"      {s[:150]}")
        if dirty:
            print(f"   uncommitted on {current}: {len(dirty)} file(s)")
            for l in dirty[:15]:
                print(f"      {l}")
    if not found:
        print("NOTHING OPEN")


main()
