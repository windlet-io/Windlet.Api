# How Windlet is built and shipped

> The one lifecycle of Windlet: Windlet.Accounting, Windlet.Market, Windlet.Fleet, Windlet.Memorising, Windlet.Synchroniser, Windlet.Telemetry, Windlet.Api,
> Windlet.ProcessManagers, Windlet.Ui, Windlet.Ui.Admin, Windlet.Node and Windlet.Gateway, and
> Windlet's part of DotQuant.Iac. No other repository has an `SDLC.md`: each holds only its own design and build rules,
> in `.github/instructions/general.instructions.md`, and points here. It lives in Windlet.Api with what it relies on —
> the local testbed (`TESTBED.md`, `testbed/`) and the review gate (`.claude/skills/windlet-review`) — so every
> contributor follows the same one from a clone. Every change is made on `main`, proven on the testbed and reviewed
> before the push, and the push is the release. Open work of any kind (a slice, a bug, an owner decision) is an
> issue on the board, never a file: the issues of Windlet.Ui on git.dotquant.io
> (<https://git.dotquant.io/amarcode-studios/Windlet.Ui/issues>), whose board is their `status/*` and `priority/*`
> labels, worked with `python C:/code/deploy-local/forgejo_issue.py --repo Windlet.Ui`.

## 1. Intake — a request becomes an issue before it becomes code

- Requests arrive from the owner, from a builder of another repository (what a page needs served, what a query needs
  recorded, a change to the node's contract), from best-peer (a release of the crates the node is built on) and from
  people and agents on windlet.io. Ambiguity is resolved by reading the live system (windlet.io, the pod logs, the
  stored event), the spec and the code, never by guessing.
- Work is a slice of an epic, or an issue filed next to it on the same board, with the problem, the outcome from the
  user's side (the agent's, the person's, the host owner's), numbered decisions, the changes by repository, the order in
  deployable slices, what waits on the owner and a "Done when" list. The issue IS the plan: no plan, task list or `TODO`
  is kept as a file, in any repository, because a file of open work goes stale the day after it is written and then
  reads as true. When the feature is live the issue closes, and the principles it established move into the instructions
  of the repositories it touched, or here.
- **The BEST spec is stable** ([behavioralstate/spec#37](https://github.com/behavioralstate/spec/issues/37) holds the
  rule). A behaviour the spec does not mention is the implementation's own, documented in its README: never an entry
  on #37, a spec issue or a spec pull request, and never a review finding. Only the owner changes the spec, on proof
  that two independent implementations read the same sentence differently and a client failed; a session that
  believes it holds that proof brings it to the owner in the chat and stops. A surface one repository needs and another lacks is stated on the serving repository's issue first,
  so both move together.
- The board's **Status** (the issue's one `status/*` label, set with
  `forgejo_issue.py --repo Windlet.Ui status <n> ready`, the value without its `status/`) says where each issue is:
  **Backlog** until its first change; **In progress** from the first change until its code is pushed and deployed; **In
  review** once it is live on windlet.io, when all that is left is the owner's acceptance or a live proof that waits on
  something named on the issue; **Done** when the issue closes, every "Done when" ticked (an issue whose every line
  holds once live goes from In progress to Done). An epic is Backlog until any of its issues moves, In progress from
  then until it closes, Done when its last issue does.
- **In progress** means being worked on now: an issue that is no longer being worked on goes back to **Ready**.
- **An issue closes** with `forgejo_issue.py --repo Windlet.Ui close <n> --body "<what is live>"`, which comments,
  closes and takes its `status/*` label off; one closed on its page keeps a status label that says it is still open.
- The board's **labels** say which epic an issue belongs to, and only that one: an epic carries `epic` and its own label
  (the product's name and the epic's number: this epic's is `windlet-01`); every issue of the epic carries that label
  and is a task line `- [ ] #<n>` in the epic's body, ticked when it closes. `bug` marks a bug beside it; `enhancement`
  is never used.

## 2. Design rules every change is held to

- BEST is the surface: a capability exists only when it has a schema, a catalogue entry, a recipe step where it
  belongs and a description an LLM can act on; the site is a client of the platform like any agent. A refusal is a
  400 that names the field and says what to do.
- **Every change is thought out from what the user's assistant will do.** Renters', node owners' and administrators'
  agents use the platform through BEST alone. So what a test, a measurement or a fix teaches becomes part of the surface
  in the same change:
  - a query or a command,
  - a description that says how to do it well,
  - a workflow step that leads there.

  An assistant reading only the surface should then get the same result we got. Some examples:
  - how to build an image that pulls fast (`get-runtimes`, `push-and-run-an-image`);
  - what a node's link allows;
  - what a slow pull means and what to do about it.

  A fix only the platform's people can apply by hand (a pod, a script, a key used outside the catalogue) is a test, not
  the change. Anything the surface cannot yet express is filed as a gap, as §6 says.
- **Design and implementation adhere to the architecture, [`ARCHITECTURE.md`](ARCHITECTURE.md), and it wins over a spec,
  a precedent or a habit.** The API validates against JSON schemas and ingests; processing components listen for commands
  and raise domain events; the Synchroniser projects them into read models; the API returns results through queries or, for
  live updates, streams, on the BEST surface; process managers listen for events, wake up and decide to send commands.
  Every design names the kind of each component it touches and checks the job belongs to it, in the issue, before any code.
  A spec or an existing shortcut that conflicts is raised with the owner before building. A new exception at the edge is the
  owner's decision and is named in that document.
- **DDD and CQRS: the logic lives in the aggregate.** A command's decision (its guards, what it changes, what it
  refuses) is made by the aggregate that handles it, in its processing component; a read is a query over a read model.
  The edge, a process manager, the Synchroniser and the sites hold no command logic: when one starts deciding, the
  decision moves into the aggregate.
- **Minimal changes, cohesive code.** A change does the least that meets its Done-when: no refactor, rename or new
  layer it does not need, and it follows the patterns already in the repository. Code sits with the data and rules it
  belongs to, so each piece changes for one reason and depends on few others; an abstraction is added when a second
  use or a test needs it, never ahead of one, and never one that couples two components to share a little code.
- Every component is one kind: a processing component owns the work, a process manager owns when, the projector owns
  the read model, the edge validates and routes (with what an event may record, in the same document).
- Facts are events, versioned and never changed; telemetry is never an event; a redelivery is idempotent; nothing is
  clamped silently. Components append under `Windlet*` categories; only Windlet.Synchroniser writes the read model.
  Nothing an account reads names a host, a provider, or another account's node or device; it reads its own nodes and
  devices by name (get-nodes, an order placed on one, amarcode-studios/Windlet.Ui#233) and may name the GPU model.
- Credentials are hashed at rest, shown once, never logged, never served. No secret in any file of any repository:
  settings come from the environment or from placeholders in the development settings; production's are sealed
  secrets in DotQuant.Iac.
- The infra is shared with Sudio and DotQuant, locally and in the cluster: Windlet stays apart by name (queues
  `sbq-windlet-*`, categories `Windlet*`, index `windlet-platform*`, namespace `windlet`) and by port locally (5180–5189,
  `TESTBED.md`). Never reuse a sibling's.
- Low-level dependencies (a card, a container engine, a broker, a store) sit behind an abstraction the code owns; the
  tests use a fake of it, never the dependency.
- No code comments where a repository says so (the site, the node); the README, the instructions and the tests' names
  carry the explanation. Instructions, READMEs and this file state the current rule, not its history.
- Each repository's `.github/instructions/general.instructions.md` adds its own rules to these; its reviewer reads both.

## 3. Build — tests first, in a fixed order

- Across repositories, in the order a change ships in: Windlet.Accounting, Windlet.Market, Windlet.Fleet and Windlet.Memorising (the command, the aggregate, the event) →
  Windlet.Synchroniser (the fold, the document, what the change stream tells) and Windlet.Telemetry (the readings it keeps) →
  Windlet.Api (the schema, the gate, the query, the recipe) → Windlet.ProcessManagers (what decides when, through the
  API) → Windlet.Ui and Windlet.Ui.Admin (what the pages read and send) and Windlet.Node (what the node reads and reports). Within a
  repository, its instructions file gives the order.
- Tests first where one applies; a failing count is never reported as passing.
- A behavioural change is exercised on the local testbed (`TESTBED.md`): the whole platform on one machine, beside the
  siblings' testbeds, started by `testbed/start-testbed.ps1`, a changed component restarted by
  `testbed/restart-component.ps1 <name>`, and the lanes its table names for each repository the change touched. A
  change to the node's card or engine is proven on a GPU host against the testbed's API, the proof kept in
  Windlet.Node's `acceptance/`.

## 4. Ship — prove, review, push to `main`, deploy

- **Every change is made on `main`.** No feature branches: one commit per piece of work (or a few, when they are told
  apart better that way), the subject one plain sentence saying what changed and why, no type prefix; the one prefix is
  `Review:` on a commit that answers the review. A commit that finishes an issue says so in its body as
  `Part of amarcode-studios/Windlet.Ui#<n>`, never `Fixes`, `Closes` or `Resolves`, which close the issue when the push
  lands, before it is live; a commit ends with the repository's attribution line where its `CLAUDE.md` names one. `main`
  stays protected against deletion and force-pushes; it requires no pull request and no check, since the gates run
  before the push and CI checks the push.
- **Pull first**: `git pull --rebase` in every repository the change touches before the gates, and again before the
  push if `origin/main` moved; after a rebase that brought commits in, the gates run again on the new head.
- **Before the push, three gates, in this order; nothing is pushed while one is open.**
  1. **The local gate** of each repository the change touched: its `scripts/gate.ps1` or `scripts/gate.sh` (Windlet.Ui
     `scripts/gate.sh all`) ending in `GATE GREEN`. CI runs the same script on the push.
  2. **The testbed's lanes** the change touches (`TESTBED.md`, "Proving a change"), green against the new build, and a
     page change seen in the browser on `http://localhost:5182` (the admin UI's on `http://localhost:5184`) in every state it adds, at desktop width and at 375 px.
  3. **The review**: `/windlet-review` (`.claude/skills/windlet-review`), of everything every repository's `main` holds
     that `origin/main` does not and of every uncommitted change, by reviewers that have not seen the conversation, on
     the model each pins. Windlet.Ui, Windlet.Ui.Admin and Windlet.Node are reviewed by their own `best-review` skills, which it runs.
     The author's session verifies each finding and fixes it on `main` with a test, or sets it aside with its reason
     (in a `Review:` commit where the repository keeps them, empty when nothing changed); nothing is dropped silently.
     Work changed after the review is reviewed again, for what is new, and the gates run again on the head that is
     pushed.
- **The push is the release**: `git push origin main` in every repository the work touched, in the §3 order, so a
  projection is live before the edge that reads it and the edge before the page and the node. Pushes are
  fast-forwards. A red `main` is fixed before anything else is pushed.
- **CI** is each repository's workflow, run by git.dotquant.io's Actions on the push; its gate is the check. The image
  and the IaC pull request come from `python C:/code/deploy-local/deploy-local.py <repository>`, which runs the same
  workflow on the maintainer's machine (deploy-local's README): the tests, then the image
  `git.dotquant.io/amarcode-studios/windlet-<component>:<sha>` (accounting, market, fleet, memorising, synchroniser, telemetry,
  api, market-pm, gateway, ui, ui-admin), then one pull request on DotQuant.Iac, on git.dotquant.io, moving
  `upcloud/windlet/<component>/base/deployment.yaml` to it (branch `update-windlet-<component>-image-<sha>`, Windlet.Ui.Admin's `update-windlet-admin-ui-image-<sha>`).
  `deploy-prod.sh` runs it for a component whose pull request is not there yet.
  Windlet.Node has no image: its push is its release. Once the gate is green, its CI signs the build and puts it in the
  public bucket `windlet-releases`, and a host owner installs or upgrades it with that bucket's `install.sh` (its
  README, Install and upgrade); nothing reaches a node until its owner runs it. The release job releases nothing (it says so
  in a notice) until the owner has set its three secrets and `packaging/release-key.pub` is in Windlet.Node.
- **The deploy follows at once**: `bash testbed/deploy-prod.sh <component> ...`, in the §3 order, by a maintainer with
  merge rights on DotQuant.Iac, deploy-local's setup (a Forgejo token in `~/.forgejo/token`, Docker signed in to
  git.dotquant.io) and the cluster's kube context. It finds each pull request (`C:/code/deploy-local/forgejo_pr.py`), or
  has `deploy-local.py` make it from the component's checkout, which must be clean and at `origin/main`, the pushed sha
  (stopping at a red test),
  squash-merges it at the head it checked (the code was proven and reviewed before the push and the change is
  machine-written, so nobody reads it twice), nudges the component's Argo CD Application (`refresh=hard`), waits for the rollout and for the
  replaced pod to be gone, checks that the deployment runs the sha that was pushed, and, once windlet.io answers
  `/healthz` and `/.well-known/best`, runs the site lane on windlet.io, and, when `ui-admin` was among them, waits for admin.windlet.io to answer. A change to DotQuant.Iac's Windlet files by hand (a new setting, a sealed secret) is pushed to its `main`
  before the component that needs it, and Argo CD is nudged the same way.

## 5. A change from another maintainer, or from a contributor

- **A maintainer works as the owner does**: on `main`, with write access, the three gates before every push, the
  deploy after it. Its commit names the spec text it satisfies or the issue it serves.
- **A contributor without write access sends a pull request from a fork**, held to the same sections. A maintainer runs
  the repository's review on it (`/best-review <number>` in Windlet.Ui or Windlet.Ui.Admin, which posts its findings on
  the pull request; elsewhere, Windlet.Node included, the reviewer `/windlet-review` names for it, on its fetched head,
  its findings posted as a comment-only review) and leaves the findings for the contributor to answer. Once they are
  answered and the maintainer has read the diff, the maintainer runs the gates on what would land, its head squashed
  onto the current `main` (they build and run the contributor's code), and merges it as one commit when those and CI are
  green, pinned to the head that was gated
  (`python C:/code/deploy-local/forgejo_pr.py --repo <its name, as Windlet.Node> merge <n> --squash --head <full sha>`); when `main` moved
  since, the gates run again first. Then the deploy, as §4. A fork's workflow run that Forgejo holds for approval is
  approved by the maintainer in the repository's Actions.

## 6. Verify in production, then close the loop

- Every deploy is checked on windlet.io: `deploy-prod.sh` ends with `WINDLET_SITE=https://windlet.io python
  testbed/e2e-site.py`, and with admin.windlet.io answering when the admin UI was among what it deployed, and a change a person or an agent meets is walked on windlet.io along the path they take. The
  review does not replace the live check.
- **Every test against windlet.io or the testbed is driven as an outsider drives it**: through `best` (best-cli), from its
  help, the manifest, the catalogues, the schemas and the workflows, and through the tools a description names
  (Docker for the registry), never from what the code says or a script that calls what the catalogue does not name.
  Wherever the surface does not say what to do next, or says it and it fails, that is a gap: filed at once as a bug
  (with its epic's label, a task line in that epic's body), whatever the test was for. What the test teaches goes onto the surface (§2).
- What a page or the node cannot read is a comment on the slice's issue, answered in the repository that serves it.
- **The board moves in the same step as the live check, never later.** Each "Done when" line the check proved is ticked
  then. When every line holds on windlet.io, the issue closes and goes to Done at once. When its code is live and only
  lines that wait remain, it is In review, with a comment naming each and what it waits on (the owner's acceptance, or a
  proof not yet possible on windlet.io). A line the live check shows failing is named in a comment. An issue with work
  still to do, a failing line to fix or a slice still to build, is In progress while that work is under way and Ready
  until then, with a comment naming what is live. At the end of every piece of work the board is swept by the same
  rules: an issue (not an epic) whose lines all hold closes, and an In progress issue no longer being worked on goes
  back to Ready; an epic moves only as §1 says.

## 7. What we do not do

- No release versions: the sha is the version. No staging: the testbed is local, windlet.io is the only deployment.
- No force-pushes, no skipped hooks, no push with a red gate, a red lane or an unanswered review finding, no push on
  top of a red `main`.
- No feature branches; the only pull requests are a contributor's from a fork and the ones `deploy-local.py` opens on
  DotQuant.Iac, merged by the deploy.
- No open work kept as a document, no `TODO` in the code: an issue on the board.
- No REST-style route beside the BEST surface, no second machine-readable description of the service.
- No lifecycle, testbed, runbook or review of one repository's or one machine's: what every contributor follows is
  here, in Windlet.Api, and each repository's instructions.

## The repositories this applies to

`Windlet.Accounting`, `Windlet.Market`, `Windlet.Fleet`, `Windlet.Memorising`, `Windlet.Synchroniser`, `Windlet.Telemetry`, `Windlet.Api`, `Windlet.ProcessManagers`,
`Windlet.Ui`, `Windlet.Ui.Admin`, `Windlet.Node`, `Windlet.Gateway` (all under
`Amarcode-Studios`), cloned side by side by `testbed/setup-workspace.ps1`. `DotQuant.Iac` (shared with DotQuant and
Sudio) holds the deployment under `upcloud/windlet`; its image pull requests are merged by `testbed/deploy-prod.sh`.
`Windlet.Gateway`'s testbed lane is `testbed/e2e-job-port.py`.
