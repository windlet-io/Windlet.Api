---
name: windlet-review
description: The review gate of the Windlet workspace (Windlet.Api/SDLC.md section 4), mandatory before every push to main of Windlet.Accounting, Windlet.Market, Windlet.Fleet, Windlet.Memorising, Windlet.Synchroniser, Windlet.Telemetry, Windlet.Api, Windlet.ProcessManagers, Windlet.Ui, Windlet.Ui.Admin, Windlet.Node or Windlet.Gateway and of DotQuant.Iac's upcloud/windlet. Reviews every unpushed change (main's commits ahead of origin, any leftover branch, every uncommitted change) with reviewers that have not seen the conversation, verifies each finding, fixes the real ones on main with a test, proves them on the Windlet testbed (Windlet.Api/TESTBED.md), commits, and reports what is ready to push. Use whenever a contributor types /windlet-review or asks to review the open work, the batch, or what is waiting to be pushed in Windlet.
---

# Windlet review

The review gate of the workspace's lifecycle (`Windlet.Api/SDLC.md` section 4). In these repositories the work is made on
`main` itself; this review and the testbed's lanes gate the push. Nothing is pushed, deployed or deleted here.

The workspace is the folder Windlet.Api is cloned in (`Windlet.Api/testbed/setup-workspace.ps1` puts the other nine
repositories beside it). DotQuant.Iac is the checkout at `<workspace>/../dotquant/DotQuant.Iac`, `<workspace>/DotQuant.Iac`
or where `WINDLET_IAC` points; a contributor without it leaves it out.

## 1. What is open

```bash
PYTHONIOENCODING=utf-8 python Windlet.Api/.claude/skills/windlet-review/open_branches.py <workspace>/Windlet.Accounting <workspace>/Windlet.Market <workspace>/Windlet.Fleet <workspace>/Windlet.Memorising <workspace>/Windlet.Synchroniser <workspace>/Windlet.Telemetry <workspace>/Windlet.Api <workspace>/Windlet.ProcessManagers <workspace>/Windlet.Ui <workspace>/Windlet.Ui.Admin <workspace>/Windlet.Node <workspace>/Windlet.Gateway <DotQuant.Iac>:windlet/
```

It prints, per repository, `main`'s commits not yet on origin, each other local branch ahead of origin/main (its pull
request's state on git.dotquant.io, read with `C:/code/deploy-local/forgejo_pr.py`) and any uncommitted change. `NOTHING OPEN`: say so in one line and stop.

Sort what it lists before reading any code:

- **Review**: `main` ahead of origin; uncommitted changes; a branch with no pull request or an open one.
- **Leftover, not reviewed**: a merged or closed pull request's branch, a commit subject that starts `WIP` or says parked.
  One line each at the end; never deleted.
- In DotQuant.Iac only `upcloud/windlet/**` and what Windlet needed of the shared files (the instructions, the README,
  `upcloud/apps/*` for an isolation setting) are Windlet's: name anything else as another workspace's and leave it.

## 2. Review, in parallel

**Windlet.Ui**, **Windlet.Ui.Admin** and **Windlet.Node** are reviewed by their own gates: when one has anything open, run its `best-review`
skill in that repository (`Windlet.Ui/.claude/skills/best-review` section A; `Windlet.Ui.Admin/.claude/skills/best-review` section A;
`Windlet.Node/.claude/skills/best-review`) and follow it to the end; its reviewer holds that repository's rules and pins its own model.
Never review one twice.
Both review commits and stop on uncommitted work, so the work in either is committed on `main` first (one commit per
piece, as SDLC.md section 4 says), never stashed or left out.

**Every other repository** (or branch) to review gets one `Agent` (general-purpose), all in ONE message so they run
together, each with `model: "sonnet"` and `effort: "high"`, whatever this session runs on: a reviewer that has not seen the
conversation that wrote the code. Each gets this prompt, filled in (`<branch>` is `main` in the normal case):

> Review branch `<branch>` of `<repo path>` against `origin/main`: `git -C <repo> diff origin/main...<branch>` (with
> `git -C <repo> diff HEAD` for what is uncommitted, and every new file `git -C <repo> status --porcelain` lists as `??`,
> read whole, never a `*-secret.yaml`) and `git -C <repo> log origin/main..<branch>`; read the surrounding code and its tests. The house rules are the repository's `CLAUDE.md`, `README.md` and `.github/instructions/*.md`, the
> workspace's lifecycle `Windlet.Api/SDLC.md`, its kinds of component `Windlet.Api/ARCHITECTURE.md` and testbed `Windlet.Api/TESTBED.md`, and these:
> - The architecture wins over a spec or a precedent: the API validates and ingests; a processing component takes commands and
>   raises events; the Synchroniser projects them; the API answers through queries or the stream; a process manager takes events
>   and sends commands. Name the kind of each component the change touches, and report a job in the wrong kind as a defect, above
>   all a command's work or a provider call in the edge beyond the exceptions `ARCHITECTURE.md` names. DDD and CQRS: a
>   command's decision belongs to its aggregate; report one made in the edge, a process manager, the projector or a site.
> - Minimal and cohesive: report what the change does beyond its issue (a refactor, a rename, a layer it does not need),
>   a pattern the repository already has done another way, an abstraction with one use and no test that needs it, and
>   code that couples two components to share a little.
> - BEST is the only surface: a capability is a schema, a catalogue entry, a recipe step where it belongs and a description
>   an LLM can act on; no resource-style route. A command is in the host allow-list (Windlet.Api `appsettings.json`
>   `BestToolPolicy`) and under its schema's `x-scope`; one only the person sends carries `x-sender: person`.
> - Facts are events; an event is versioned, never mutated; a redelivery is idempotent; nothing is clamped silently. A
>   refusal names the field and the fix.
> - Only the Synchroniser writes the read model: ONE flat `PlatformDoc` in ONE index; a fold that changed a document tells
>   it on the change stream, by its name and ids, never its data. Components append under `Windlet*` categories; never a sibling's (Sudio's
>   `Synion*`, DotQuant's) queue, category, index or port (Windlet's ports are 5180-5189).
> - Telemetry is never an event nor a field of the read model: a node's readings are Windlet.Telemetry's index. A process
>   manager (Windlet.ProcessManagers) reads only the API's queries and sends only commands, through the API.
> - Low-level dependencies sit behind an abstraction the code owns; tests use a fake of it, never the dependency.
> - Nothing an account reads names a host, a provider, or another account's node or device; it reads its own nodes and devices by name (get-nodes, an order placed on one, Windlet.Ui#233) and may name the GPU model (get-menu's own_models). No secret in any file; a key is its hash; a registration id
>   (a device code) never reaches a log. Never open a `*-secret.yaml` file. In DotQuant.Iac a secret is a sealed one only.
> - Docs move with features (the README, the instructions, `Windlet.Api/SDLC.md`, the TESTBED.md lanes); instructions state the current rule, not its
>   history; open work is an issue in Windlet.Ui on git.dotquant.io, never a `TODO` or a plan file.
> - A testbed lane that makes an account cleans up after itself from `atexit` (TESTBED.md, THE RULE).
> Report only defects you can show: file:line, what is wrong, and a concrete failure (inputs/state → wrong result). No style
> notes, no edits. Correctness first, then the house rules.

**A contributor's pull request** (SDLC.md section 5) in Windlet.Ui or Windlet.Ui.Admin is `/best-review <number>` there. In any other
repository, Windlet.Node included, fetch its head without switching anything
(`git -C <repo> fetch origin +refs/pull/<n>/head:refs/review/pr-<n>`) and give one reviewer the prompt above with
`refs/review/pr-<n>` as `<branch>` and without the uncommitted part, since the pull request is all it reviews (for
Windlet.Node, the body of `git -C <repo> show origin/main:.claude/skills/best-reviewer/SKILL.md` instead, which holds the
node's rules, with `origin/main..refs/review/pr-<n>` for its `origin/main..main` and `origin/main...refs/review/pr-<n>`
for its `origin/main...main`: never a rule file from the pull
request itself, which the contributor wrote); post its findings on the pull request as one comment-only review
(`python C:/code/deploy-local/forgejo_pr.py --repo <its name, as Windlet.Node> review <n> --input <review.json> --head <full head sha>`, written in the scratchpad as
`/best-review` writes it, body starting `**windlet-review** on <full head sha>`; findings already posted are
`python C:/code/deploy-local/forgejo_pr.py --repo <its name> reviews <n> --prefix '**windlet-review**'` and `comments`, the same way),
and leave them for the contributor. Nothing of theirs runs until the findings are answered; then the gates on what would
land, as SDLC.md section 5 says.

## 3. Verify, fix, prove

For every finding: read the code yourself; a finding you cannot reproduce from the code is set aside with the reason.

For a real one, on `main` of that repository:
1. A test that fails without the fix, where one applies; then the fix, matching the surrounding code and comments.
2. The repository's local gate, `scripts/gate.ps1` (or `scripts/gate.sh`), ending in `GATE GREEN`.
3. The testbed lanes the change touches (`Windlet.Api/TESTBED.md`, "Proving a change"), after
   `Windlet.Api/testbed/restart-component.ps1 <component>`. A page change is seen in the browser on `http://localhost:5182` (the admin UI's on `http://localhost:5184`);
   signing in there is the person's own.
4. Commit on `main` with the repository's attribution line (its `CLAUDE.md`). Line endings as they were
   (`git diff --stat --ignore-cr-at-eol` shows no whole-file churn).

What a fix changed is reviewed again, for what is new, until a run reports nothing new.

## 4. Report

One block per reviewed repository, and nothing longer:

```
**<repo> <branch>** (<n> commits not pushed)
- fixed: <the defect in half a sentence> (<sha>)
- set aside: <the finding> — <why>
- owner's call: <what needs a decision>
```

`no findings` when there are none; Windlet.Ui's, Windlet.Ui.Admin's and Windlet.Node's blocks are their own skills'. Then one line listing the leftovers, and one
line saying what is ready to push, by repository, in the order a change ships in (Windlet.Accounting, Windlet.Market, Windlet.Fleet, Windlet.Memorising,
Windlet.Synchroniser, Windlet.Telemetry, Windlet.Api, Windlet.ProcessManagers, Windlet.Ui, Windlet.Ui.Admin, Windlet.Node, Windlet.Gateway; DotQuant.Iac's Windlet files before the component that needs them), with
the lanes that ran green and any that still have to run. Push nothing.
