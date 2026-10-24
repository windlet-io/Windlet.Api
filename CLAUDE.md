# CLAUDE.md

How Windlet is built and shipped is [`SDLC.md`](SDLC.md): the one lifecycle of the five Windlet repositories, kept
here with the local testbed ([`TESTBED.md`](TESTBED.md), `testbed/`) and the review gate (`.claude/skills/windlet-review`);
this repository's own rules are
[`.github/instructions/general.instructions.md`](.github/instructions/general.instructions.md). Read both before changing
anything, and keep them the current rule when a change moves the process. What the API is and how to run it on the
fakes is [`README.md`](README.md). In short:

- Every change is made on `main`, one commit per piece of work, the subject one plain sentence saying what changed and
  why, with no type prefix; the one prefix is `Review:` on a commit that answers the review. Commits end with `Co-Authored-By: Claude Fable 5.1 <noreply@anthropic.com>`. No branch,
  no pull request. Open work is an issue on the Behavioralstate board (behavioralstate/spec, epic #55), never a plan
  file or a `TODO`.
- Three gates before every push, in this order: the local gate, `scripts/gate.ps1` (or `scripts/gate.sh`), must
  end in `GATE GREEN`; the testbed's lanes for this repository (`Windlet.Api/TESTBED.md`), after
  `Windlet.Api/testbed/restart-component.ps1 api`; then the review, `/windlet-review`, every finding fixed on `main`
  with a test or set aside with its reason. The gates run again on the head that is pushed; after the push,
  `Windlet.Api/testbed/deploy-prod.sh api` deploys it to windlet.io.
- The surface is BEST's only: queries, commands, workflows and the event stream, by name through the catalogues, as
  Sudio's and DotQuant's `Api.Baas` expose them. Never add a resource-style route. A command is a schema under
  `src/Api/Schemas/<name>/1.0/` with `x-scope` (and `x-sender: person` when only the signed-in person sends it), an
  entry in the host allow-list (`BestToolPolicy` in `appsettings.json`), the component that takes it (an account's:
  Windlet.Accounting, its fields in `AccountingCommands.Fields`; a market's: a handler in
  `Services/Platform/PlatformCommands.cs`) and a test. A query is one registration in `Services/Queries` and one line in
  `Program.cs`. A recipe step references a live operation by its dataschema.
- No secret in any file: Hanko and the platform credential come from the environment or from the placeholders in
  `appsettings.Development.json`; a key is hashed at rest, shown once in a 201's `answer`, and never logged or served.
  No release and no version bump unasked.
- The accounts, keys and registrations are Windlet.Accounting's (sent through `ICommandBus`, read through
  `IAccountStore` from the Synchroniser's index), never kept in memory; the market (orders, nodes) is still in memory
  until spec#127. Keep the seams (`IDataReader`, `IEventFeed`, `IMessageSenderFactory`, `ICommandBus`, `IAccountStore`)
  and the wire shapes the UI reads (snake_case, best-peer's where they match, the hardware never on an order).
