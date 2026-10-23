# CLAUDE.md

How this repository is built and shipped is [`SDLC.md`](SDLC.md), the one place the lifecycle is written down; read it
before changing anything, and keep it the current rule when a change moves the process. What the API is and how to run
it on the fakes is [`README.md`](README.md). In short:

- Every change is made on `main`, one commit per piece of work, the subject one plain sentence saying what changed and
  why, with no type prefix. Commits end with `Co-Authored-By: Claude Fable 5.1 <noreply@anthropic.com>`. No branch,
  no pull request. Open work is an issue on the Behavioralstate board (behavioralstate/spec, epic #55), never a plan
  file or a `TODO`.
- Two gates before every push, both mandatory and in this order: the local gate, `scripts/gate.ps1` (or
  `scripts/gate.sh`), must end in `GATE GREEN`; then the review, `/workspace-review` with this repository as its
  argument, every finding fixed on `main` with a test or set aside with its reason. The local gate runs again on the
  head that is pushed. Nothing is pushed until both are done; the first push of this repository is on the owner's word.
- The surface is BEST's only: queries, commands, workflows and the event stream, by name through the catalogues, as
  Sudio's and DotQuant's `Api.Baas` expose them. Never add a resource-style route. A command is a schema under
  `src/Api/Schemas/<name>/1.0/` with `x-scope` (and `x-sender: person` when only the signed-in person sends it), an
  entry in the host allow-list (`BestToolPolicy` in `appsettings.json`), a handler in the in-memory platform
  (`Services/Platform/PlatformCommands.cs`) and a test. A query is one registration in `Services/Queries` and one line in
  `Program.cs`. A recipe step references a live operation by its dataschema.
- No secret in any file: Hanko and the platform credential come from the environment or from the placeholders in
  `appsettings.Development.json`; a key is hashed at rest, shown once in a 201's `answer`, and never logged or served.
  No release and no version bump unasked.
- The in-memory platform is the spike's stand-in for the components behind a real one; keep its seams
  (`IDataReader`, `IEventFeed`, `IMessageSenderFactory`) and the wire shapes the UI reads (snake_case, best-peer's
  where they match, the hardware never on an order).
