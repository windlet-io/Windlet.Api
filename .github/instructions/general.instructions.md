# Windlet.Api: the rules every change is held to

Windlet.Api is the platform's edge: the BEST surface agents and the site read and send through, colocated with the site
on windlet.io. How a change gets from a requirement to production, for the twelve Windlet repositories together, is the
workspace's lifecycle, [`SDLC.md`](../../SDLC.md) in this repository; these are the rules of this repository's own that it
holds every change to.

## Design rules

- BEST is the surface, and the only surface: a capability exists only when it has a schema (`x-source`, `x-scope`,
  `x-sender` where only the person sends it, `x-workspace` where it is not sent on every account a person works in, `x-permission` for a key of `Services/WorkspacePermissions.cs` that opens it on a workspace, `x-scope: tenant-or-admin` for a command of both lanes), a catalogue entry, a recipe step where it belongs, and a description an
  LLM can act on. No resource-style route, ever: the UI reads the manifest and the catalogues, not paths. A refusal is
  a 400 in the BEST error shape that says what to do.
- A command is a schema under `src/Api/Schemas/<name>/1.0/`, an entry in the host allow-list (`BestToolPolicy` in
  `appsettings.json`), the component that takes it and a test: an account's command is Windlet.Accounting's, its
  fields listed in `AccountingCommands.Fields` as the component's own schema declares them (the component refuses any
  other); a market's command is Windlet.Market's, its fields in `MarketCommands.Fields`, the edge writing what it alone
  knows (the own card's floors at no price, a node key's hash). Every command either component is sent also carries its sender,
  `SenderId` and `SenderKind` from the credential (`CommandSender.Carry`), which no schema declares: the component lifts
  them into its facts' metadata as `sender-id` and `sender-kind` (amarcode-studios/Windlet.Ui#48), the one record of who did
  it, never an event's field; an agent's also carries the key it was sent with, `SenderKey` and `SenderKeyLabel` (its id and
  label, from the key door's claims, Windlet.Ui#184), recorded as `sender-key` and `sender-key-label`, never the key or its hash. A query
  is one registration in `Services/Queries` and one line in `Program.cs`. A recipe step references a live operation by
  its dataschema. A recipe is published to a caller that can take every step; one it cannot drive only for where it stands or
  its role there (a member of a workspace, a workspace's recipe read on the person's own route) is named in the
  route's entry (`GET /api/best/tenants/{account}`, its `note`), with the words its command is refused with, and answers 403 with
  them by its id, never a 404 (Windlet.Ui#208); the workflow index keeps BEST's shape and lists only what the caller drives.
- Two deny-by-default gates in front of every command: the host allow-list and the schema's scope against the
  credential. A person's act (approving an agent, minting a key, registering a node) is sent by the person's session,
  never by a key. A node speaks for itself alone: the node a node command names is the key's own.
- Two lanes of permission, picked by the route and opened by the credential: an account's (`/api/best/tenants/{account}`,
  its key, its node keys, its person's session) and the administrators' (`/api/best/tenants/{PlatformTenantId}`, an
  administrator's session or their agent's admin key, `x-scope: admin`). Neither lane's credential opens the other's
  route (`TenantAuthorizationFilter`); only the platform's credential reads both. Who is an administrator is
  every person of the administrators' Hanko project (`AdminJwtSettings`; none, no admin lane), never a record of the store
  nor a list of subjects: the project takes no sign-up. On the local testbed it is the people's project, so every local
  person is an administrator too. Once the administrators have a
  project of their own, its sessions open the admin lane alone and never an account, and a person's session is never an
  administrator's. An administrator speaks for themselves: the
  AdminId an admin command names is the credential's own, and approving or denying an agent is their session's alone;
  the one command that names another administrator is `forget-apikey`, which ends the admin key of someone taken out of
  the administrators' project (by user id or email), sent by an administrator in person or the platform's credential.
  The fleet's account (`FleetTenantId`) is held by no person: only its nodes' keys open its route, and a node of it is
  onboarded, opened, closed and retired from the admin lane alone; the startup script's token is minted here, its hash
  kept, the token shown once and claimed once. The administrators also read the Synchroniser's admin feed, the reserved
  tenant `admin-001` of the change stream (every account's order facts, with `account` and `node_id`, never an order's
  args, the nodes' registration and lifecycle, and the platform's settings as set), on the admin lane's events and nowhere else: no account's credential,
  the platform's included, reads it, and every authenticated route that names `admin-001` as a tenant is refused (the anonymous `/.well-known/best/{tenantId}` manifest names no data).
- Facts are events on the account's stream, under the order's correlation, with an id that is their place in the
  stream. A node's facts are re-told verbatim. Nothing an account reads names a host or another account's node or device; it reads its own nodes and their devices by name (get-nodes, and an order placed on one, Windlet.Ui#233), and an order names the account's own card by its GPU model (get-menu's own_models, Windlet.Ui#171; run-job's Model).
- Credentials are hashed at rest, shown once, never logged, never served. Hanko and the platform credential come from
  the environment or from the placeholders in `appsettings.Development.json`.
- A node takes only orders of the account it is registered on, a person's or a workspace's (Windlet.Ui#170, Windlet.Ui#234; the setting
  `market.own_nodes_only` is retired): every reading of an account's own market goes through `Placement.Own` (its `get-menu`,
  its stream's `Menu`, `short_of`, `job_port`, `job_network`, `job_land`, `waits_for` and `run-job`'s image check), the same
  rule market-pm places by. The admin lane reads every node; the public surface's menu, query and stream list nothing (Windlet.Ui#175).
  No view names a size or a node floor (Windlet.Ui#234).
- An order by an account's own card (Windlet.Ui#171: `run-job`'s `Model`, a card name `get-menu`'s `own_models` lists) is written
  with the reserved accepted offer `own` (`Placement.OwnOffer`) at no price, and goes only to the account's own nodes
  (`Placement.Own`, market-pm's `MarketDecisions`); menu.json names no size, offer or filter
  (Windlet.Ui#234). Its disk is the `DiskBytes` it names, which may be less than the default and is at most
  `max_disk_bytes`, held against the node's free disk, or else `Placement.OwnDisk`, which `own_models` states and counts by.
- A device meets a card's device memory floor 3% short of it at most (`Placement.MemoryTolerancePercent`), what the driver
  and the system keep, the same rule as market-pm's `Fit`: get-menu's `own_models` (`devices_free`, each node's capped by the
  jobs its host memory and disk still hold), `short_of`, `disk_most_bytes` and placement never differ. A card's floors hold
  it to its name as well (`Placement.OwnCard`), matched whole, case and the whitespace at either end aside (`CardFloorsTests`).
  menu.json holds the currency, kept for the hidden cash, and `max_disk_bytes` alone (Windlet.Ui#234); `Menu.SetBy` lays the
  settings on. An order taken before Windlet.Ui#234 by a size, an offer or a filter keeps what it was taken with (`JobQueuedV9`) and
  reads by it; market-pm places none. The device names go to market-pm on `get-market-board` alone; no account's read names
  them. What an order accepts is the edge's to write, never the sender's. A `SmallestSize` a node of an earlier release still
  sends is taken and ignored (Windlet.Ui#144).
- A node's contract (Windlet.Ui#34) is `Services/Platform/NodeContract.cs` alone: the platform serves `Current` and the one before; a
  node below is held, up and counted, never placed on, and told why in words its owner acts on (the readings' answer, get-nodes,
  get-node, get-fleet-node). The edge puts `held` on the readings exchange and the board, so market-pm never reads the contract.
  Raising `Current` holds every node of the oldest contract still served: it ships after a release of the node that speaks it.
- Contract 2 is Windlet.Node's, 3 (`NodeContract.Member`) windlet-node member's (Windlet.Ui#284): the same routes, commands and facts, with the
  member's own names. `NodeSettings.Prefix` puts `WINDLET_` or `WINDLET_NODE_MEMBER_` before each setting, in what the node says and in what it
  is answered, and each is wanted the build its own releases name as `latest` (`NodeReleases`: `NodeReleasesUrl` Windlet.Node's,
  `MemberReleasesUrl` windlet-node's on GitHub). `onboard-node`'s script installs windlet-node member with windlet-node's `install-member.sh`
  (Windlet.Ui#282); Windlet.Node is deprecated, served only for the hosts that still run it. A description of a node an account reads names
  a setting by its `get-node-settings` name; onboard-node's description, fields and note name windlet-node member's.
- The account's storage (Windlet.Ui#49) is one platform credential held by this host alone (`Storage:` configuration, sealed in production, never a
  platform setting, never on an event or in a log). An account's objects are under `<account id>/` and nothing else is ever granted: a key is at
  most 256 bytes (the index's `ignore_above`), never under `orders/`, and every reference by the caller is checked against its own prefix by field
  name. A renter's upload goes to a staging key (`_uploads/stage/`) with its declared size signed into the URL, and is copied into place only at
  completion, which reads the size, re-checks the quota and never destroys a stored object on failure. Open uploads count toward the quota; the
  account's storage is listed and counted from its facts, never from the bucket; the node gets URLs for one order's objects only, and never reports
  an output stored. An upload left open is aborted and its staged object deleted by `UploadSweeper`.
- The registry's token endpoint grants an account its own namespace alone (`<account id>/`), and an administrator's agent
  key, logged in as `PlatformTenantId`, the platform's namespaces alone: the stacks (`stacks/`) and the Playground's images
  (`playground/`, built from Windlet.Training). Nothing else is ever granted to anyone. A Playground image is taken by
  `run-job` only when a template or server of the catalogue names it exactly, pinned by digest, and only the node its order
  is placed on pulls it.
  A stack (`src/Api/stacks.json`, its image built from `stacks/`) is pinned by digest. It is listed to a signed-in
  account alone, `run-job` takes it only by that exact reference, and only the node an order of it is placed on pulls it,
  for that order. A new stack, or a new digest of one, is a reviewed change to the catalogue, proved on a real card first
  (`stacks/README.md`).
- The accounts, their keys and the registrations are Windlet.Accounting's, the orders and the nodes Windlet.Market's:
  commands go to their queues (`ICommandBus`, RabbitMQ), reads come from the Synchroniser's index (`IAccountStore`,
  `IMarketStore`, Elasticsearch), the events from its change stream (`IEventFeed`), and nothing of them is kept in this
  host's memory. A node's readings are telemetry, never a market command or an event: `report-readings` publishes them
  to the readings exchange (`IReadingsBus`) for Windlet.Telemetry, and the reads join its index in. Each host reads the
  exchange back (`IReadingsFeed`, a queue of its own) and tells the streams what moves live (`LiveTelemetry`, fed by
  `LiveTelemetryFeeder`): each account's own menu to that account (the public surface has no stream and no menu, Windlet.Ui#234), the readings to the admin lane, the image each order's node pulls to that order's account and the admin lane (`PullProgress`, at most once a second an order, its phase, bytes, total, rate and seconds left, Windlet.Ui#36), the step a placed order is at once its image is there (`JobStarting`, the same way), what a queued order of an account listening on the host waits for, read with the menu and told to its account alone when it changes (`JobWaiting`, windlet-io/Windlet.Ui#38; every envelope about one order or one node carries it as `correlationid`, the one thing a stream filtered to one is matched by), the device each started order runs on to that order's account alone (`OrderReadings`, at most once a second an order, naming the order, never the node, the host or the device; on `BestEvents.Types`, off `AdminTypes`), and each node's readings to its own account too (`NodeReadings` in `get-node`'s shape, `Views.NodeReadingsView`: what readings give, never state or status, which facts move; at most once a second a node, never older than the last told, Windlet.Ui#160), and each order's new log lines to its account (`OrderLogs`, read back off the logs exchange by `ILogsFeed`, a queue of each host's own as for the readings, bounded at 128 messages, the oldest dropped, each seq told once (a report sent again tells nothing; remembered only where a stream hears the order) and to a stream with `LiveTelemetry.LogsBehind` OrderLogs waiting (counted as written, read or dropped) only `missed_through`, the highest seq it missed: what it drops Windlet.Telemetry still keeps for `get-job-logs`; Windlet.Ui#161), a person's workspaces with the work going on in each to that person's streams alone, whichever route they listen on (`Workspaces`, the `workspaces` of `list-workspaces`, read by the same `WorkspaceQueries.ReadAsync` after a batch of facts, only for the people listening on the host (`LiveTelemetry.People`) who are in an account those facts concern (the admin feed's `data.account`, its people read once with `TryGetMembersAsync`; everyone listening when a fact names no account, as a node's do, or facts may have been missed), each workspace's work read once a batch whoever of its people listen (`WorkspaceQueries.WorkAsync`) and its orders counted, never listed (`IMarketStore.TryCountLiveOrdersAsync`, Windlet.Ui#242), and told only when it differs from the last told to them; on `BestEvents.Types`, off `AdminTypes`; Windlet.Ui#240), each agent key's use to its account alone (`KeyUsed`, read back off the key uses exchange by `IKeyUsesFeed`, the key named by its id as `get-account` names it, the account read only when a stream of it listens on the host, at most once a minute a key; Windlet.Ui#164), and the platform's own new log lines to the admin lane alone (`PlatformLogs`, read back off the platform logs exchange by `IPlatformLogsFeed`: the log collector publishes there a copy of what it sends the log store, as OTLP JSON, which `RabbitMqPlatformLogsFeed.Read` turns into the lines `list-log-lines` answers; a queue of each host's own, bounded at 128 messages, the oldest dropped; told only while an admin stream listens, and to a stream with `LiveTelemetry.PlatformLogsBehind` of them waiting only `missed`, so it reads `list-log-lines` again; on `AdminTypes`, never `Types`; Windlet.Ui#161), with no id and never on a stream filtered by a correlation id (ARCHITECTURE.md, what a
  person sees change they see live). The Synchroniser writes without waiting for the index's refresh, so the menu read a
  fact starts first makes the platform index searchable (`IMarketStore.RefreshAsync`). A job's output is
  telemetry the same way, and so is an agent key's use: told by `KeyUses` at most once for a key in `KeyUseSeconds`, never in a request's way, to its exchange (`IKeyUseBus`), and read back on get-account (`ITelemetryReader`) in a bounded time, never an event nor a field of the read model. `report-logs` publishes a job's output to the logs exchange (`ILogsBus`) under the order's account, only
  for an order placed on the sending node, live or ended within `MarketCommands.LogsAfterEnd`, and `get-job-logs`,
  `get-job-training` (the run's `windlet-training/1 ` lines, which Windlet.Telemetry keeps apart for far longer) and
  `get-job-stats` read the telemetry's own store (`ITelemetryReader`, `TelemetryElastic_Link`), always by the asking
  account and the order together, never naming the node or the device. When the market
  acts is its process manager's (market-pm): it reads `get-market-board` and sends the `x-scope: platform` commands
  with the platform's credential; no account or node key sends them. The components answer nothing and refuse silently, so the edge refuses in words first, and a door
  a caller waits on answers once the store shows the effect, 503 past `SettleSeconds` (the token endpoint: pending,
  and the same one key on the next poll). A store that cannot be read is a 503, never "invalid key". A change keeps the seams and the
  shapes the UI reads (snake_case, windlet-node's where they match, no other account's node on an
  order: an order names the account's own machine and card it was placed on, Windlet.Ui#233).
- A low-level dependency (the broker, Elasticsearch) sits behind a seam the code owns, in a thin adapter project
  (`Bus.RabbitMq`, `DataReader.Elastic`); tests use a fake of the seam, or of the wire for the adapter itself.

## Build

- Contracts (the seam, the model) → the adapters → Services (the router, the market, the queries) → Api (the schema, the gate, the controller,
  the recipe) → Tests → README.
- `scripts/gate.ps1` (or `scripts/gate.sh`) builds and tests in Release, then runs `best-validate` on the manifest and the
  tenant surface of the real pipeline a test serves on 5181 over the fake of Windlet.Accounting (`BestValidateTests`), and
  ends in `GATE GREEN`. CI runs the same script.
- The test fixtures run in parallel (`src/Tests/Parallel.cs`; the gate asks for one worker a core, at least 8), each test on a
  `WindletServerFactory` of its own over fakes of its own, the tests of one fixture one at a time. A test that changes a
  process-wide static (`EventsController.KeepAlive`, `StorageCommands.FinishWait` and the like) says `[NonParallelizable]`, and so
  does a test whose timing is what it proves (in `LiveStreamTests`); a window every test needs short is set once in
  `WindletServerFactory`'s static constructor. A test that watches a stream reads until what it waits for is told, with a quiet
  tail after it where nothing more may come (`Testbed.ReadStreamAsync`'s `quiet`), never for a fixed window it must fall inside.
- A behavioural change is proven on windlet.io after its deploy (`SDLC.md` section 6); the workspace testbed (`TESTBED.md`: the fake
  node's run, `scripts/fake-node.ps1`, the device-flow lane and the site lane) is there while it is built, and no gate.
- A failing count is never reported as passing.

## Logs

- Logs leave the host twice: the console stays one readable line for people (`kubectl logs`, the testbed), and `AddShippedLogs` sends the same lines over OTLP to the log store when `OTEL_EXPORTER_OTLP_ENDPOINT` is set (the IaC sets it, with `OTEL_SERVICE_NAME` and `service.namespace=windlet`); unset, nothing ships. The store's format never touches the console. Lines outlive the pod for 90 days: read them with `get-log-summary` and `list-log-lines`. The collector also publishes a copy to the broker's direct exchange `windlet-platform-logs`, behind a batch of its own so a broker that refuses it holds up neither the receiver nor the store; the API tells those lines live to the admin lane (`PlatformLogs`), and the admin Logs page follows them with no timer, reading the store only when the stream says so. The exchange is the API's to declare: deploy the API before the collector publishes to it.
- The API's command handler holds the correlation id and command type in a logging scope for the whole handling, under `windlet.correlationId` and `windlet.commandType`, the names each component's `CommandLogScope` uses. `get-log-summary` and `list-log-lines` read this platform's stream (`logs-windlet`, 90 days) on the admin lane. `LogStore_Link` is the dark switch: unset, they are not on the catalogue. `LogStoreCaPath` names the store's CA, mounted by the IaC: over https the store has to chain to it and carry the link's host name, and with no readable CA nothing is read. The certificate names `telemetry-elasticsearch-es-http.telemetry.svc`, never `.svc.cluster.local`, so the link uses that. The store's user reads that one stream and nothing else, so no platform's credential reaches another's lines. A line is DATA: the descriptions say so, and a page renders it as text. `list-log-lines` orders on the store, never on a page, by the keyword fields and the time; the message is `match_only_text` and cannot be ordered. A cursor names the order it was read in, so one read under another order is refused: continued, it would skip lines without a word. The web hosts keep console scopes off, because ASP.NET's span and request scopes would make a line unreadable; the shipped copy carries them. A node's own log lines arrive by `report-node-logs` with the node's key, are cleaned here (normalised then bounded, controls stripped) and handed to the log collector behind `INodeLogs`, under service `windlet-node` with the node's name as the id to follow. A store that does not take them is a 5xx, and the node sends them again.
