# How Windlet.Api is built and shipped

> Written 2026-10-23, when the API spike (behavioralstate/spec#121) started from a copy of Sudio's API and took Sudio's
> lifecycle with it: every change on `main`, reviewed and proven locally before the push, and the push is the release.
> This is the one place the lifecycle is written down. Open work of any kind (a task, a bug, an owner decision, the plan
> of a feature) is an issue on the Behavioralstate board (behavioralstate/spec, the `windlet-01` epic #55 and its
> slices), never a file.

## 1. Intake — a request becomes a plan before it becomes code

- Requests arrive from the owner, from the UI's builder (what the page needs served, as a comment on the spike's
  issue) and from the node's builder. Ambiguity is resolved by reading the live system and the spec, never by guessing.
- Anything spanning more than one repository gets an issue on the board: the problem; the outcome from the agent's
  side; numbered decisions; changes by repository; the order in slices; what waits on the owner. The issue IS the plan:
  no plan, task list or TODO document is kept as a file, in any repository, because a file of open work goes stale the
  day after it is written and then reads as true. When the feature is live the issue closes, and the principles it
  established move into this file or the README.
- **Status**: Backlog when it cannot start yet; Ready when it can be picked up; In progress once work starts; In
  review from the review pass until the push (§4); Done when it closes.

## 2. Design rules every change is held to

- BEST is the surface, and the only surface: a capability exists only when it has a schema (`x-source`, `x-scope`,
  `x-sender` where only the person sends it), a catalogue entry, a recipe step where it belongs, and a description an
  LLM can act on. No resource-style route, ever: the UI reads the manifest and the catalogues, not paths. A refusal is
  a 400 in the BEST error shape that says what to do.
- Two deny-by-default gates in front of every command: the host allow-list and the schema's scope against the
  credential. A person's act (approving an agent, minting a key, registering a node) is sent by the person's session,
  never by a key. A node speaks for itself alone: the node a node command names is the key's own.
- Facts are events on the account's stream, under the order's correlation, with an id that is their place in the
  stream. A node's facts are re-told verbatim. Nothing an account reads names the hardware; an order names a size.
- Credentials are hashed at rest, shown once, never logged, never served. No secret in any file of the repository:
  settings come from the environment or from placeholders in `appsettings.Development.json`.
- The spike serves from an in-memory platform behind the same seams a real one will fill (`IDataReader`,
  `IEventFeed`, `IMessageSenderFactory`); a change keeps the seams and the shapes the UI reads.

## 3. Build — tests first, in a fixed order

- Contracts (the seam, the model) → Services (the platform, the queries) → Api (the schema, the gate, the controller,
  the recipe) → Tests → README.
- A behavioural change is exercised against the running host: the fake node's run (`scripts/fake-node.ps1`) is the
  spike's testbed lane, and `best-validate` on the manifest is the spec's.
- A failing count is never reported as passing.

## 4. Ship — review, prove, push to `main`

- **Every change is made on `main`.** No feature branches, no pull requests: one commit per piece of work, the subject
  one plain sentence saying what changed and why, no type prefix. A commit that finishes an issue says so in its body
  and ends with the Claude Code attribution line. `main` stays protected against deletion and force-pushes.
- **Before the push, two gates, in this order; nothing is pushed while either is open.**
  1. **The local gate**: `scripts/gate.ps1` (or `scripts/gate.sh`) builds, tests, starts the host on the fakes and
     runs `best-validate` on its manifest with a tenant key, and must end in `GATE GREEN`. CI runs the same script on
     the push.
  2. **The review**: `/workspace-review` with this repository as its argument, a reviewer that has not seen the
     conversation reading everything `main` holds that `origin/main` does not. The author's session verifies each
     finding and fixes it on `main` with a test, or sets it aside with its reason; nothing is dropped silently. Work
     changed after the review is reviewed again, for what is new. The local gate then runs on the head that is pushed.
- **The push is the release**: `git push origin main`, a fast-forward. The first push of this repository is on the
  owner's word.
- CI (`.github/workflows/ci.yaml`) runs the gate on every push to `main`, then builds the image
  `ghcr.io/amarcode-studios/windlet-api:<sha>`, pushes it to GHCR and opens the pull request on DotQuant.Iac that
  moves `upcloud/windlet/api/base/deployment.yaml` to it. The owner merges that pull request and Argo CD deploys it to
  the `windlet` namespace.

## 5. Verify, then close the loop

- After a push the UI spike is run against the live API by its builder; what the page cannot read is a comment on
  the spike's issue, answered here.
- The spike's issue closes when the UI shows everything from this API and `best-validate` is green on the manifest.

## 6. What we do not do

- No release versions: the sha is the version. No staging: the host on the fakes is the testbed.
- No force-pushes, no skipped hooks, no push with an unfixed review finding or a red gate.
- No feature branches, no pull requests on this repository.
- No open work kept as a document, no `TODO` in the code: an issue on the board.
- No REST-style route beside the BEST surface, no second machine-readable description of the service.
