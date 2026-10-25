# Windlet.Api

The API of **Windlet**, the platform of Amarcode-Studios that sells GPU workloads by the second: a job is ordered by a
size from the menu, runs on a machine the person is told nothing about, scales to zero and is billed for the seconds it
ran. Agent-first, exposed through the [BEST protocol](https://behavioralstate.io/) in the shape of Sudio's and
DotQuant's `Api.Baas` (behavioralstate/spec#55, decisions 7 and 8): one entry point for commands as CloudEvents, a JSON
schema per command validated before ingestion, the host allow-list and the schema's `x-scope` as the two gates, the
principal from an API key or a Hanko session. The surface is BEST's only: queries, commands, workflows and the event
stream, by name through the catalogues; there is no resource-style route.

The accounts, their agent keys and the agents' registrations are **Windlet.Accounting**'s (behavioralstate/spec#126): the
API sends their commands to its queue on RabbitMQ and reads them where **Windlet.Synchroniser** folds its facts, one
Elasticsearch index. The market (orders by size and the nodes that run them) is **Windlet.Market**'s (spec#127), the
same way: its commands go to its queue, its orders and nodes are read from the same index, and the account's event stream
is the Synchroniser's change stream (`windlet-changes`, a RabbitMQ stream kept a day, spec#124). When an order is placed,
failed or stopped for its deadline, and when a node is up or lost, is decided by the market's process manager (market-pm,
Windlet.ProcessManagers), which follows the market's events and the readings exchange, reads `get-market-board` only to
align, and sends the market's commands here with the platform's credential. It serves the nodes (Windlet.Node, built on best-peer) the same way: a node is an agent of the platform
with a `node`-scoped key. A node's readings are telemetry, never an event: they go to the `windlet-readings` exchange,
**Windlet.Telemetry** keeps each node's latest in its own index (`windlet-telemetry`) and each device's readings in a
history kept 14 days, on a store of its own (`TelemetryElastic_Link`, apart from the read models'), and the reads join them
in. A job's output is telemetry too: its node sends `report-logs` (a piece numbered by `seq`, out or err, its own time), the
API publishes it to the `windlet-logs` exchange under the order's account, and the telemetry keeps it 7 days at least from when it was written; `get-job-logs`
and `get-job-stats` read them back (spec#132). The API pulses on the same exchange every `EdgePulseSeconds` (10), so market-pm can tell a node's silence from the edge's.

```text
Person (Hanko session)  ·  the person's agent (account key)  ·  a node (node key)  ·  the platform's own credential
        │  BEST: GET /.well-known/best · /api/best/tenants/{account}/{commands,queries,workflows,events}
        ▼
┌───────────────────────────────────────────────────────────────────────┐
│ Api        the one host: manifests, the two gates, the device flow,    │
│            the token endpoint, the Hanko session, the event stream     │
│ Services   the plumbing (validator, schema catalogue, ingestion), the  │
│            router (an account's command to Accounting, the market's    │
│            to Windlet.Market, each validated and refused in words      │
│            first) and the queries                                      │
│ Contracts  the seams: IDataReader, IAccountStore, IMarketStore,        │
│            ICommandBus, IReadingsBus, ILogsBus, ITelemetryReader,      │
│            IEventFeed, the models                                      │
│ Bus.RabbitMq        ICommandBus: the components' queues; IReadingsBus, │
│                     ILogsBus: the readings and logs exchanges;         │
│                     IEventFeed: the Synchroniser's change stream       │
│ DataReader.Elastic  IAccountStore, IMarketStore: the Synchroniser's    │
│                     index, with the telemetry's readings joined in;    │
│                     ITelemetryReader: the telemetry's logs and history │
│ FakeNode   a node in the small, for the end-to-end run                 │
│ Tests      NUnit over the real pipeline                                │
└───────────────────────────────────────────────────────────────────────┘
```

## The spaces

**The public space** (no credential): the root manifest at `/.well-known/best`, the public surface at
`/api/best/public` with `get-menu` (the sizes, their floors and prices, from `src/Api/menu.json`) and
`get-onboarding-info`, and sign-in: a person signs in with Hanko on the site; an agent registers by the device flow
(`POST /api/best/auth/device`, the person approves on the site, the key from `POST /api/best/auth/token`).

**The authenticated space** (`/api/best/tenants/{account}`; the account is the person's tenant, the Hanko user id):

| Kind | Name | Who sends it |
|---|---|---|
| query | `get-account`, `get-orders`, `get-workloads`, `get-usage`, `get-nodes`, `get-node` (`node=`), `get-menu`, `get-registration` (`userCode=`) | the account's key, the person's session |
| query | `get-job-logs` (`order=`, `after=` a seq, `from=end` for a tail, `limit=`, `wait_seconds=` up to 25 to follow), `get-job-stats` (`order=`, `points=`: run and billed seconds, the cost, the device's readings in the job's window, summarised and as a series), an order of another account answering `ORDER_NOT_FOUND` | the account's key, the person's session |
| command | `run-job`, `stop-job`, `revoke-api-key` | the account's key, the person's session |
| command | `approve-registration`, `deny-registration`, `generate-api-key`, `register-node`, `revoke-node-key` | the person's session only (`x-sender: person`) |
| command | `report-readings`, `report-logs` (to the telemetry, never the market's queue; logs only for an order placed on that node, live or ended within 5 minutes), `report-facts` | a node's key only (`x-scope: node`) |
| command | `place-job`, `fail-job`, `stop-overdue-job`, `end-unconfirmed-stop`, `mark-node-up`, `mark-node-lost` | the platform's credential only (`x-scope: platform`): the market's process manager |
| query | `get-market-board` (every account's live orders with their floors, the host memory one included, every node with its state, latest readings and the host memory its jobs share, the telemetry's pulse), on the platform's tenant | the platform's credential only |
| events | `GET /events/stream` (SSE, `id` on every event, `Last-Event-ID` resumes), `GET /events` (the newest) | all of them; a node reads the stream filtered to itself |

The stream tells `JobQueued, JobPlaced, ImagePulling, ImagePulled, JobStarted, JobFinished, JobFailed, JobStopped`
under the order's correlation, with best-peer's data (`peer` is the node's name), `JobStopping` when the platform asks a
node to stop a job, and `NodeStateChanged { node, state }` for the account's nodes. The market's process manager places
an order on a node that holds a key, is up and has a free device meeting the size's floors; the node advances it by the
facts it reports. An order no node takes in time ends with `JobFailed`; a node heard is brought up, and one silent past
the bound (while the telemetry is current) is lost and its orders end with `JobFailed`. `get-menu` says a size is
offered when some keyed node meets its floors.

Every caller is held to a sliding window a minute long (`RateLimit`): an account's people and agents together
(`GlobalPermitLimit` 120, its writes `WritePermitLimit` 120), the platform's credential apart. A node talks every few
seconds (readings every 5, logs every 2 while a job writes, its facts, one long-lived stream, about 45 a minute), so each node key
counts on its own (`NodePermitLimit` 240) and never against its siblings or its account's people and agents, and an
account's nodes together count again (`AccountNodesPermitLimit` 2400); a refusal by either spends nothing of the other.
A node's two are token buckets given back in equal parts of the window (a sixth each 10 seconds at these limits), so a
refused node's 429 says in its `Retry-After` when its next permit comes (11 seconds here), well inside the 90 seconds of silence that mark a node
lost; every other refusal says the window.

Nothing of Windlet is a workspace, and nothing an account reads names the hardware: an order names a size, and the
receipt names the size and its price.

## Run it

```bash
cd src
dotnet build Windlet.Api.slnx
dotnet test Windlet.Api.slnx
dotnet run --project Api        # http://localhost:5180 — GET /.well-known/best
```

The tests need nothing: they run the real pipeline over fakes of the components and what the Synchroniser folds of them
(`Tests/FakeAccounting.cs`, `Tests/FakeMarket.cs`, `Tests/FakeEventFeed.cs`, behind `ICommandBus`, `IAccountStore`,
`IMarketStore`, `IReadingsBus` and `IEventFeed`; `Tests/FakeTelemetry.cs` behind `ILogsBus` and `ITelemetryReader`), and the
Elasticsearch adapters against a fake Elasticsearch (`ElasticAccountStoreTests`, `ElasticMarketStoreTests`,
`ElasticTelemetryReaderTests`). The host needs what the testbed runs (`TESTBED.md`): RabbitMQ, Elasticsearch, KurrentDB,
Windlet.Accounting, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry and market-pm. The Development settings hold the testbed's local defaults for them
(`BUS_LINK`, `ElasticSearch_Link`, `ElasticSearchUsername`, `ElasticSearchPassword`, `PlatformElasticSearchIndex`
`windlet-platform-dev`, `TelemetryElastic_Link` the telemetry's store on `:5188`, its username and password empty there;
an empty link reads the telemetry from the main store), placeholders for Hanko (`JwtSettings`: the project's issuer, audience and JWKS endpoint; fill
them from your Hanko project, or set them as environment variables `JwtSettings__Issuer` and so on), a dev-only platform
credential (`PlatformApiKey`) and a dev-only `BestAuth:TokenSigningSecret`, which signs the device codes too. Without
Hanko settings the host has no sessions; keys and the device flow work regardless. No secret is ever committed:
production gets its values from the environment.

A door that sends Accounting a command a caller waits on answers once its effect shows in the store, within
`SettleSeconds` (20 by default), and 503 past it: the device endpoint (the registration and the code Accounting
minted), a person's first call (the account it opens), generate-api-key and revoke-api-key (the key), approve- and
deny-registration (the decision). The token endpoint mints ONE key for a registration and answers `authorization_pending`
past the bound: a later poll collects that same key once the account opens with it, so no second claim is ever sent. A
store that cannot be read is a 503 with a retry, never a verdict on a key.

The fake node, end to end (starts the API if none answers, registers a node on a dev account with the platform's dev
credential, orders as the account a large job that fails unplaced, since the node's jobs share 32 GiB of host memory, and
two medium ones, which run on its two devices one after the other through the real entry point):

```bash
pwsh scripts/fake-node.ps1
```

The local gate, the one CI runs: build, test, best-validate on the manifest and the tenant surface of the real pipeline a
test serves over the fake of Windlet.Accounting (`BestValidateTests`), ending in `GATE GREEN`:

```bash
pwsh scripts/gate.ps1        # or scripts/gate.sh
```

## How it is built and shipped

[`SDLC.md`](SDLC.md) is the lifecycle of the whole Windlet workspace, the eight repositories together: every change on
`main`, proven on the local testbed ([`TESTBED.md`](TESTBED.md), `testbed/`, set up from a clone by
`testbed/setup-workspace.ps1`) and reviewed (`/windlet-review`) before the push, then deployed by `testbed/deploy-prod.sh`.
This repository's own rules are [`.github/instructions/general.instructions.md`](.github/instructions/general.instructions.md); [`CLAUDE.md`](CLAUDE.md) is the
assistant's reading of both.
