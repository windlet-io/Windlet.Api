# CLAUDE.md

How Windlet is built and shipped is [`SDLC.md`](SDLC.md): the one lifecycle of the twelve Windlet repositories, kept
here with the local testbed ([`TESTBED.md`](TESTBED.md), `testbed/`) and the review gate (`.claude/skills/windlet-review`);
this repository's own rules are
[`.github/instructions/general.instructions.md`](.github/instructions/general.instructions.md). Read both before changing
anything, and keep them the current rule when a change moves the process. What the API is and how to run it on the
fakes is [`README.md`](README.md). In short:

- Every change is made on `main`, one commit per piece of work, the subject one plain sentence saying what changed and
  why, with no type prefix; the one prefix is `Review:` on a commit that answers the review. Commits end with the
  `Co-Authored-By` line of the assistant that wrote them, the model it ran on. No branch,
  no pull request. Open work is an issue in windlet-io/Windlet.Ui on GitHub, on the organisation's board (worked with
  `gh`, Windlet.Api/SDLC.md section 1), never a plan
  file or a `TODO`.
- Two gates before every push, in this order: the local gate, `scripts/gate.ps1` (or `scripts/gate.sh`), must
  end in `GATE GREEN`; then the review, `/windlet-review`, every finding fixed on `main`
  with a test or set aside with its reason. The gates run again on the head that is pushed. After the push and a green
  CI, the `image:` line of `api/deployment.yaml` in Windlet.Deploy moves to the pushed sha, Argo CD rolls it out, and the
  change is tested end to end on windlet.io with best-cli (SDLC.md sections 4 and 6); the testbed's lanes are no gate.
- The surface is BEST's only: queries, commands, workflows and the event stream, by name through the catalogues, as
  Sudio's and DotQuant's `Api.Baas` expose them. Never add a resource-style route. A command is a schema under
  `src/Api/Schemas/<name>/1.0/` with `x-scope` (and `x-sender: person` when only the signed-in person sends it), an
  entry in the host allow-list (`BestToolPolicy` in `appsettings.json`), the component that takes it (an account's:
  Windlet.Accounting, its fields in `AccountingCommands.Fields`; a market's: Windlet.Market, its fields in
  `MarketCommands.Fields`) and a test. A query is one registration in `Services/Queries` and one line in
  `Program.cs`. A recipe step references a live operation by its dataschema.
- The administrators' lane is the platform tenant's route (`/api/best/tenants/platform-001`, `/.well-known/best/admin`): an
  administrator's session (every person of the `AdminJwtSettings` project) or their agent's admin key, the admin
  lane's queries and `x-scope: admin` commands, and the Synchroniser's admin feed on its events (`admin-001`, never an account's
  id). `FleetTenantId` says which account owns the platform's nodes. Never an order's args, an email or a key's hash on it.
- No secret in any file: Hanko and the platform credential come from the environment or from the placeholders in
  `appsettings.Development.json`; a key is hashed at rest, shown once in a 201's `answer`, and never logged or served.
  No release and no version bump unasked.
- The accounts, keys and registrations are Windlet.Accounting's, the orders and nodes Windlet.Market's (sent through
  `ICommandBus`, read through `IAccountStore` and `IMarketStore` from the Synchroniser's index, the events off its change
  stream through `IEventFeed`), never kept in memory; a node's readings are Windlet.Telemetry's (`IReadingsBus`, never a
  stream), and so is a job's output (`ILogsBus`, read back through `ITelemetryReader`). Keep the seams (`IDataReader`,
  `IEventFeed`, `IMessageSenderFactory`, `ICommandBus`, `IReadingsBus`, `ILogsBus`, `IKeyUseBus`, `ITelemetryReader`, `IAccountStore`,
  `IMarketStore`)
  and the wire shapes the UI reads (snake_case, windlet-node's where they match, no other account's node on an order).
