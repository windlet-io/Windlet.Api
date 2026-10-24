# Windlet.Api: the rules every change is held to

Windlet.Api is the platform's edge: the BEST surface agents and the site read and send through, colocated with the site
on windlet.io. How a change gets from a requirement to production, for the five Windlet repositories together, is the
workspace's lifecycle, [`SDLC.md`](../../SDLC.md) in this repository; these are the rules of this repository's own that it
holds every change to.

## Design rules

- BEST is the surface, and the only surface: a capability exists only when it has a schema (`x-source`, `x-scope`,
  `x-sender` where only the person sends it), a catalogue entry, a recipe step where it belongs, and a description an
  LLM can act on. No resource-style route, ever: the UI reads the manifest and the catalogues, not paths. A refusal is
  a 400 in the BEST error shape that says what to do.
- A command is a schema under `src/Api/Schemas/<name>/1.0/`, an entry in the host allow-list (`BestToolPolicy` in
  `appsettings.json`), a handler in the in-memory platform (`Services/Platform/PlatformCommands.cs`) and a test. A query
  is one registration in `Services/Queries` and one line in `Program.cs`. A recipe step references a live operation by
  its dataschema.
- Two deny-by-default gates in front of every command: the host allow-list and the schema's scope against the
  credential. A person's act (approving an agent, minting a key, registering a node) is sent by the person's session,
  never by a key. A node speaks for itself alone: the node a node command names is the key's own.
- Facts are events on the account's stream, under the order's correlation, with an id that is their place in the
  stream. A node's facts are re-told verbatim. Nothing an account reads names the hardware; an order names a size.
- Credentials are hashed at rest, shown once, never logged, never served. Hanko and the platform credential come from
  the environment or from the placeholders in `appsettings.Development.json`.
- The API serves from an in-memory platform behind the seams a real one will fill (`IDataReader`, `IEventFeed`,
  `IMessageSenderFactory`); a change keeps the seams and the shapes the UI reads (snake_case, best-peer's where they
  match, the hardware never on an order).

## Build

- Contracts (the seam, the model) → Services (the platform, the queries) → Api (the schema, the gate, the controller,
  the recipe) → Tests → README.
- `scripts/gate.ps1` (or `scripts/gate.sh`) builds and tests in Release, starts a host of its own on 5181 and runs
  `best-validate` on its manifest with a tenant key, and ends in `GATE GREEN`. CI runs the same script.
- A behavioural change is exercised on the workspace testbed (`TESTBED.md`): the fake node's run
  (`scripts/fake-node.ps1`) and the site lane.
- A failing count is never reported as passing.
