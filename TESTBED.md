# Windlet local testbed — the runbook

The whole Windlet platform runs here before a change is pushed: it is where a change is proven (the gate before the push
is "seen working here", [`SDLC.md`](SDLC.md) section 4). One command starts it, one checks it, one stops it, one restarts what
changed. It runs side by side with Sudio's and DotQuant's testbeds on the same docker infra. Every contributor runs the
same one: it is this repository's `testbed/`, never a file of one machine's.

## Setting up a workspace

```powershell
git clone git@github.com:Amarcode-Studios/Windlet.Api.git <workspace>/Windlet.Api
pwsh <workspace>/Windlet.Api/testbed/setup-workspace.ps1      # clones the other ten beside it, writes the workspace CLAUDE.md
```

Then the infra, once per machine, as docker containers with the names the scripts know (on a machine that runs Sudio's or
DotQuant's testbed they are there already): `elasticsearch9` (one node, security off, `:9200`), `kurrentdb-node` (insecure,
`:2113`, admin/changeit) and `rabbitmq` (`rabbitmq:4.3.6-management`, `:5672` and `:15672`, guest/guest). Windlet's
own telemetry store, `windlet-telemetry-es` (Elasticsearch 9.2.0, one node, security off, `:5188`), and its registry,
`windlet-registry` (`registry:3`, `:5187`) and its object store, `windlet-storage` (RustFS, `:5189`), the start script makes when they are not there. .NET 10, Node 24,
Python 3 and PowerShell 7 on the path (on Linux or macOS, bash, curl and jq instead, for the two scripts that have a `.sh` beside them). A session started in the workspace folder has `/windlet-review` (this repository's
`.claude/skills`) and each repository's own skills.

## Running it

Every command runs from the workspace folder.

```powershell
pwsh Windlet.Api/testbed/start-testbed.ps1               # detached processes, survive Claude sessions
pwsh Windlet.Api/testbed/check-testbed.ps1               # ports, the queue's consumer, the manifest, the site
pwsh Windlet.Api/testbed/restart-component.ps1 api       # after a change: accounting, market, synchroniser, telemetry, api, market-pm, ui
pwsh Windlet.Api/testbed/stop-testbed.ps1                # kills what the start script started, nothing else
```

Logs: `Windlet.Api/testbed/logs/<name>.log`; PIDs: `Windlet.Api/testbed/pids.txt` (both git-ignored). The component table
(directories, commands, ports, the Hanko project) is `Windlet.Api/testbed/components.ps1`, read by every script.

On Linux or macOS the components run however the contributor starts them, on the same ports and with the same settings as
`components.ps1` gives them; `bash Windlet.Api/testbed/check-testbed.sh` is `check-testbed.ps1` and
`bash Windlet.Api/scripts/fake-node.sh` (`--keep` for `-Keep`) is `fake-node.ps1`. The Python lanes run as they are.

## What runs where

| Process | Repo / dir | Port | Notes |
|---|---|---|---|
| Elasticsearch, KurrentDB, RabbitMQ | docker, SHARED with Sudio and DotQuant (`elasticsearch9`, `kurrentdb-node`, `rabbitmq`) | 9200, 2113, 5672 (mgmt 15672) | the start script starts a stopped container, never a new one |
| Telemetry Elasticsearch | docker, Windlet's own (`windlet-telemetry-es`) | 5188 | the telemetry's store, as on the cluster: the start script starts it, or makes it once; `check-testbed.ps1` reads the pulse and the data streams' health from it |
| Registry | docker, Windlet's own (`windlet-registry`, its disk the volume `windlet-registry-data`) | 5187 | the account's image registry (spec#144), as `registry.windlet.io` but on its own disk: `testbed/registry/config.yml`, its tokens from the API on 5180 (the realm is `host.docker.internal:5180`, since Docker Desktop's engine pulls from inside its VM), trusted by the JWKS `testbed/registry-key.ps1` makes once into `testbed/registry` beside the API's signing key (git-ignored); an image is `localhost:5187/<account id>/<repository>:<tag>` |
| Storage | docker, Windlet's own (`windlet-storage`, RustFS, its data the volume `windlet-storage-data`) | 5189 | the account's object storage (spec#150): an S3 store the API alone holds the credential of (`Storage:` in the API's Development settings: endpoint `http://127.0.0.1:5189`, bucket `windlet-storage-dev`, placeholder keys); the start script starts it, or makes it once; its bucket is made by `testbed/e2e-storage.py`. Garage is the alternative if a smoke test of presigned PUTs, presigned parts and CORS shows RustFS short of one |
| Windlet.Accounting | `Windlet.Accounting/src/Host` (MUST run from there: it reads `appsettings.Development.json` from the working directory) | — | queue `sbq-windlet-accounting`, category `WindletAccounting`; writes no read model |
| Windlet.Market | `Windlet.Market/src/Host` (MUST run from there, as Accounting) | — | queue `sbq-windlet-market`, category `WindletMarket`; keeps no clock (market-pm decides when); writes no read model |
| Windlet.Synchroniser | `Windlet.Synchroniser/src/Synchroniser` (its launch profile sets `ASPNETCORE_ENVIRONMENT=dev`) | 5185 (`/synchub`, `/health`) | the only writer of `windlet-platform-dev` and of the change stream `windlet-changes`; every start replays the whole history (`CatchUpFrom` 0) into the index and tells the stream from its own checkpoint (`windlet-changes-position`) |
| Windlet.Api | `Windlet.Api`, `src/Api`, profile `http` | 5180 (`/.well-known/best`, `/api/best/...`) | the accounts, keys and registrations are Accounting's: sent to `sbq-windlet-accounting`, read from `windlet-platform-dev`; the orders and nodes are the Market's: sent to `sbq-windlet-market`, read from the same index; the events from `windlet-changes`; so it needs all three running; platform key `dev-only-platform-key-windlet` |
| Windlet.Telemetry | `Windlet.Telemetry/src/Host` | — | on the store on 5188: queue `windlet-telemetry` bound to the API's exchange `windlet-readings`, the only writer of `windlet-telemetry-dev` (a node's latest readings, and the pulse) and of the data stream `windlet-readings-history` (14 days); queue `windlet-telemetry-logs` bound to `windlet-logs`, the only writer of the data stream `windlet-logs` (7 days) |
| gateway | `Windlet.Gateway` (`cargo run`) | 5194 | started on demand, `restart-component.ps1 gateway`, never by `start-testbed.ps1`: the relay (ARCHITECTURE.md): reads `get-gateway-route` and `get-gateway-node` with the platform's dev credential, holds the nodes' tunnels, carries an order's traffic; holds no state a restart loses but the tunnels, which the nodes open again. Its lane alone needs it. On a Windows PC its build needs the MSVC linker on the path, as best-cli's |
| market-pm | `Windlet.ProcessManagers/src/MarketPm` | — | follows the market's events (a live subscription to `WindletMarket-*` on the local KurrentDB) and the readings and the API's pulse (a queue of its own on `windlet-readings`), reads `get-market-board` only to align (2 s after the subscription is confirmed and once 15 s later), and sends the market's platform commands through the API on 5180 with its dev platform key (read from the API's Development settings); dispatch on in Development; up once its log says `market-pm: event-driven on` |
| Windlet.Ui | `Windlet.Ui/frontend` (vite) | 5182 | `MOCK_MODE=false` against the API on 5180; the only Hanko origin Windlet's dev project allows |

Windlet's ports are **5180–5189**: the API 5180, the API gate's own host 5181 (`scripts/gate.ps1`), the UI 5182, the
admin UI 5184 (Windlet.Ui.Admin's dev server, not started by the script: on its fixtures, or against the API on 5180 with
DotQuanto Local, which must allow `http://localhost:5184`), the Synchroniser 5185, the UI on its fixtures 5186, the
registry 5187, the telemetry's store 5188 and the storage 5189, and past the block, since all of it is held, the gateway 5194 (`Windlet.Gateway`, `cargo run`, its domain `localhost`, so an order answers at `http://<order>.localhost:5194`; a yes is remembered 2 seconds here, so a revoked key stops within seconds). Sudio holds 5300/7300, 5164/7275, 5065, 3399, 5173, 5174 (its admin UI), 5176 and 5190–5193;
DotQuant 5041/7220, 5064/7175, 5196/7180, 5055, 5067, 5099, 5198/5199 (its live UIs 5174/5175). Never move a Windlet
process outside its block, a preview in the workspace's `.claude/launch.json` included. One sibling reaches in:
the desktop preview of Sudio's workspace (its `.claude/launch.json`) serves a DotQuant UI on 5183, so Windlet leaves
5183 unused.

Sign-in: **DotQuanto Local** (`acf5d3eb-63f4-4392-af8a-626b0f147687`), the one Hanko project every local app shares; it
allows `http://localhost:5182` for Windlet. The start script hands its URL to the UI (`VITE_HANKO_API_URL`, `HANKO_API_URL`),
the API (`JwtSettings__*` and `AdminJwtSettings__*`, audience `localhost`: every local person is an administrator too) and the Synchroniser's hub (`Hanko*`). Never point a local app at the
Windlet project (`09e6…`): that is windlet.io's.

## Isolation from the sibling platforms on the same infra

Windlet stays apart by NAME: queue `sbq-windlet-*`, event categories `Windlet*` (streams `WindletAccounting-<Aggregate>-<id>`),
one index `windlet-platform-dev` (replicas 0, as every local index). Sudio's synchroniser folds only `Synion*` streams;
DotQuant's skips `Synion` and `Windlet` (`IgnoredStreamPrefixes`, its default). Never reuse a sibling's queue, category,
index or port.

## Proving a change

Restart what changed first (`restart-component.ps1 <name>`: a live host holds its DLLs, so a rebuild beside it does not
take), then the lanes the change touches, all green, before the review and the push.

| Lane | What it proves | Run it after a change to |
|---|---|---|
| `python Windlet.Api/testbed/e2e-site.py` | the site answers, shows every size of the API's menu, gives best-cli's installer and a `best login` naming the API's manifest, serves the device flow's page; the API's manifest. Read-only, seconds. `WINDLET_SITE=https://windlet.io` runs it on production (also www and http landing on https://windlet.io) | Windlet.Ui, Windlet.Api |
| `pwsh Windlet.Api/scripts/fake-node.ps1` | an order end to end on the real path: a throwaway account opened in Accounting, a node registered in the Market, its readings kept by Windlet.Telemetry, each order's job's logs sent by `report-logs` and read back complete by `get-job-logs`, its stats by `get-job-stats`, the node brought up, a large order whose host memory it does not have failing unplaced, two medium orders placed by market-pm one at a time on its two cards, since their jobs share one medium's host memory, and then a small one placed on its 10 GiB MIG instance, the smallest device that holds it, though both cards are free and listed first, read off the change stream, run on the node through the real entry point, their ends read back from the index, the account cleaned up. Seconds | Windlet.Api, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry, Windlet.ProcessManagers |
| `python Windlet.Api/testbed/e2e-device.py` | the account's keys through the API, from Accounting's store: an account opened, a key minted as on the account page, an agent registered by the device flow and approved, its key replacing the first, found by the tenants root, opting the account's nodes into automatic upgrades with `set-setting` (spec#134: read back on `get-settings` as set by the account, one `TenantSettingSetV1` on its stream with the account its sender, none for the same value again, a value it does not take refused), revoked; a forged or reused device code refused. Seconds | Windlet.Api, Windlet.Accounting, Windlet.Synchroniser |
| `python Windlet.Api/testbed/e2e-admin.py` | the admin lane (spec#129): an administrator's agent registered by the admin device flow and approved for the testbed's administrator (`e2e-admin-testbed`, whose approval the platform's dev credential stands in for; every person signed in on DotQuanto Local is an administrator too), its admin key opening the admin lane alone and reading its events, the admin feed's id refused as an account's route, refused an approval; setting the registry quota (spec#148): read back on `get-platform-settings` as set by its administrator, one `PlatformSettingSetV1` on `WindletAccounting-ConfiguringPlatform-platform-001`, its administrator the `sender-id` of its metadata (spec#149), and `PlatformSettingSet` on the admin feed, none for the same value again, a value past the maximum refused, the value the run found set back after; pushing a stack to the registry's `stacks/` (spec#154) and nothing into an account's namespace, the stack removed after; putting the speed test's layer (spec#165, `testbed/speed_test_layer.py`) on the registry, where it stays as the testbed's own; revoking itself; a second agent's key ended by the platform with `forget-apikey`, naming the administrator. Seconds | Windlet.Api, Windlet.Accounting, Windlet.Synchroniser |
| `python Windlet.Api/testbed/e2e-prices.py` | the price's amounts (spec#201): an administrator's agent keyed by the admin device flow sets a size's base and return and the fleet's multiplier, one fact each and none for the same value; `get-menu` and a new order's receipt carry base + return x multiplier, 0 still pays the base, an order placed already keeps its receipt; a price overridden for one throwaway account is one fact on its stream, told on the admin feed alone, neither read nor set by the account, refused for the fleet, and ended, and ending it again is no fact; the disk a size includes (spec#241) set by the agent, served by `get-menu`, given to a new order, which is refused less naming `DiskBytes` and keeps its disk once it is put back; the amounts and the disk put back. Seconds | Windlet.Api, Windlet.Accounting, Windlet.Synchroniser |
| `python Windlet.Api/testbed/e2e-fleet.py` | the fleet (spec#129): a node onboarded on the fleet's account from the admin lane (the platform's dev credential standing in for the administrator), its startup script answered once, claimed by the machine with the hash of a key it made (a wrong token refused, the same claim answered again, the spent token refused for another key), reporting on its own key and marked up by market-pm, its smallest size (spec#153) refused when the menu does not list it and otherwise on market-pm's board as its floor, opened, refused retirement while open, closed and retired, marked lost by market-pm at once since it holds no key, its key and claim then opening nothing and its name not onboarded again; before that, its link (spec#165): the layer `get-speed-test` names downloaded from the testbed's registry within its bounds and checked to be that layer, the rate in its readings and on `get-fleet-node` with when it was measured and the link's speed, and its free disk and image bound (spec#191, spec#163), kept by the telemetry; its readings answered with the wanted build and `upgrades: manual`, `Draining` read on `get-fleet-node` and back, and readings naming no contract held, told why in the answer and on `get-fleet-node` with the build its installer put back, until it reports contract 2 again (spec#134) (the layer is e2e-admin's to put: run it first on a fresh testbed). Seconds | Windlet.Api, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry, Windlet.ProcessManagers |
| `PAID=1 python Windlet.Api/testbed/e2e-fleet-rent.py` | the Verda adapter on real machines (spec#130), by hand and on the owner's word, its time and cost said first: Windlet.Fleet's host on the testbed's store and broker with the owner's credential (`WINDLET_VERDA_CREDENTIALS`, the workspace's `verda-credentials.key` by default, never printed): a type with no capacity refused `no-capacity`, a rent that makes a running machine which ran its startup script, the script in neither the event nor the log, a reconcile leaving a machine the store holds, a release taking the machine, its disk and its script, a create that timed out adopted by its rent, and a machine no rent recorded left inside the grace and taken past it with no fact. Costs one to two euros: the cheapest GPU type to be had, up to `MAX_PER_HOUR`, three machines of some minutes each, billed in steps of ten; eight minutes when one is to be had, up to half an hour when one must be waited for. It starts its own host, so the fleet need not be running; a step the market would not let it prove is named after `LANE GREEN`; its cleanup takes everything under `windlet-testbed-m-` and says NOT REMOVED of what it could not | Windlet.Fleet |
| `python Windlet.Api/testbed/e2e-registry.py` | the account's registry (spec#144): two accounts keyed through the bus; the first reads `get-registry` (its quota the platform's `registry.quota_bytes`), logs in to `localhost:5187` with its id and key, pushes a small image to its namespace and pulls it back, a wrong key refused at login; the second, logged in with its own key, refused pulling it and pushing into the namespace. Then `run-job` refuses the second's namespace and takes the first's image, the order is placed (with the platform's credential, as market-pm would) on a node of the second's registered through the bus and reporting readings until market-pm marks it up, and that node's `get-pull-credential` reads the image's manifest from the registry and nothing else: no other repository, no upload; the account's own key is not given one. Neither account pushes into `stacks/` nor is granted a pull of a stack, `get-stacks` answers the signed-in account alone, and `run-job` refuses a stack the catalogue does not pin (spec#154). Anyone reads `get-runtimes`, which lists only the runtimes on this registry (none here: the shipped one is on `registry.windlet.io`) and how to layer an image; the node's `get-pull-credential` with `runtime=` answers `RUNTIME_NOT_LISTED` for the shipped runtime and an unknown name, and the account's key is given none (spec#161; a listed runtime's pull of `stacks/<its name>` alone is `StackTests`'). The node reports an image bound of one byte (spec#163): `get-market-board` shows it, and the order's `image_bytes` as the registry's manifest sums its layers; with no other node on the market serving small, a second order of the image is refused at `run-job` naming both sizes. Docker on a config of the run's own; the namespace's repositories and their layers removed after. Under a minute | Windlet.Api, Windlet.Accounting, Windlet.Market, Windlet.Synchroniser |
| `python Windlet.Api/testbed/e2e-storage.py` | the account's storage (spec#150): two accounts keyed through the bus and a node of the second's brought up; the first uploads an object with one presigned PUT, completes it and reads it from `get-storage`, which the second cannot read, complete or name as an input (refused by field `Inputs`); the second keeps an object of its own under the same prefix, and each account's listing by prefix and by `after`, its usage, the first's inputs and the first's deletion by prefix read or touch its own objects alone; an order of the first with that Input is placed on the node (with the platform's credential, as market-pm would), which this lane plays with its own key: it reads `get-job-inputs`, downloads the input, is refused for another key, tells `InputsFetched`, `JobStarted` and `JobFinished`, begins the output, PUTs two parts as `get-job-output-part` gives them, completes it, and the first account reads `get-job-output` and downloads the archive; an order that buys 5 GiB of disk past small's (`DiskBytes`, spec#190) carries that disk and its price on the receipt, and one under the size's disk or past `max_disk_bytes` is refused by field `DiskBytes`; a second order resumes from `orders/<order>/`; an order failed by a `JobFailed` saying `output_follows` has its output stored and one that says nothing has none; the output is forgotten and the object deleted; the bucket's CORS answers windlet.io and no other origin, and a URL whose signed expiry was changed opens nothing. Everything under the accounts' prefixes is removed after. A few minutes | Windlet.Api, Windlet.Accounting, Windlet.Market, Windlet.Synchroniser, market-pm |
| `python Windlet.Api/testbed/e2e-requeue.py` | an order its node fails, placed again on another (spec#160): one account keyed through the bus with two nodes of its own up, which this lane plays with their keys; market-pm places its order on one, that node tells `JobFailed` before the start for a node's own reason, the market queues it again as attempt 2, the node that failed it alone is told `JobStopping` (neither the other node's key nor the account's reads it), market-pm places it on the other node, never the same one, which runs it to `JobFinished`; `get-orders` shows it finished on attempt 2 with the first attempt's reason and no node. Under a minute | Windlet.Api, Windlet.Accounting, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry, Windlet.ProcessManagers |
| `python Windlet.Api/testbed/e2e-job-port.py` | an order that answers on a port (spec#211): one account keyed through the bus; `run-job` refuses a `Port` a job cannot bind, a `Port` with no `DiskBytes`, a caller's `Endpoint` and an id in capitals; an order with a port is never placed on a node that does not say `JobPort`, and ends unplaced at no charge; a second node, played by the lane, holds a tunnel to the real gateway at the address the readings' answer names (the lane speaks its yamux); that node alone is given the next order and hears the port and not the address; `JobListening` tells the account the endpoint, on the stream and `get-orders`; through the gateway a caller gets a streamed answer with the account's key, as `X-Api-Key` and as a bearer token, and the key never reaches the node; no key, another account's key and a revoked key are refused, and the address stops when the order ends. Free, about two minutes | Windlet.Api, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry, Windlet.ProcessManagers, Windlet.Gateway |
| `python Windlet.Api/testbed/e2e-job-network.py` | an order that asks for a network (spec#211): one account keyed through the bus; `run-job` refuses `Network: sites` without `DiskBytes`, a `Network` that is not one and a `Sites` of the account's own, each naming the field; with a node up that offers none, an order for sites is never placed and ends unplaced at its deadline at no charge; a node that says `JobNetwork` comes up, `get-menu` names the size it serves, the next order goes to it alone and its `JobPlaced` carries the sites listed when it was taken; an order that asked for nothing reads back as none. Two minutes | Windlet.Api, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry, market-pm |
| `python Windlet.Api/testbed/e2e-job-land.py` | an order that lands its results (spec#218): one account keyed through the bus; an order asking `Land` waits past a node that does not offer it and is placed on the one that says `JobLand`, whose `JobPlaced` says `land`; playing that node, the lane opens one file with `begin-job-landing`, PUTs it to the signed url and sends `complete-job-landing`: it reads back through `get-object-url` while the job runs, `get-job-output` counts it, `ResultLanded` tells it with no url on the event or in the read model; a climbing name, a dot name, a landed name again and another node's key are refused by name; what landed stands after the order fails, and a last file still lands; an order that did not ask is refused. Free, about a minute | Windlet.Api, Windlet.Market, Windlet.Synchroniser, Windlet.Accounting, Windlet.Telemetry, market-pm |
| `python Windlet.Api/testbed/e2e-accounts.py` | an account onboarded, keyed (its hash) and closed by commands straight on the queue, each step read back from the Synchroniser's document. Seconds | Windlet.Accounting, Windlet.Synchroniser |
| `python Windlet.Api/testbed/e2e-workspaces.py` | a workspace's people (spec#200) by commands straight on the queue: two accounts open a workspace, an invitation declined, one withdrawn and one accepted, a hand-over, a removal, one no longer in refused an invitation, a departure and a close with an invitation still waiting, each step read back from the documents the gates will read (the workspace's account, each person's `Member` and `Membership`, the platform's `Invitation`). Seconds | Windlet.Accounting, Windlet.Synchroniser |
| `python Windlet.Api/testbed/e2e-cash-cli.py` | an account's cash through the API with best-cli (spec#203), as outsiders signed in with `best login`, an administrator's agent keyed by the admin device flow: a `grant-cash` shows on the renter's `get-cash` and `get-cash-history`, on `best events` for the account and on the admin feed, and on the administrator's `get-account-cash` with who gave it (the renter refused it, an unknown account or the fleet's refused in words), sent twice it counts once (one event on `WindletAccounting-Funding-<id>`), another amount under the same id and an amount or an account it cannot take are refused in words naming the field, and the renter is never offered it; `set-billing-identity` set by the person's agent and read back on `get-account`, the same again appending nothing, a workspace's member refused and its owner taken, and its people sharing one figure. With `--restart` it restarts the Synchroniser and the balance reads the same, so a replay over the last index adds nothing | Windlet.Api, Windlet.Accounting, Windlet.Synchroniser |
| `python Windlet.Api/testbed/e2e-support-cli.py` | a conversation with the people who run Windlet (spec#230), as outsiders signed in with `best login`, an administrator's agent keyed by the admin device flow: a message read back with its lines, told on the person's stream and the admin feed by its id alone, sent twice once, refused naming the field; the admin lane reading who waits, the longest first, and a thread with what the client attached; an answer read by `support` and never by a name, its metadata alone naming the administrator; the answer waiting on `list-unsent-support-replies`, its email the platform's alone to send, and a closed account ending the waiting. With no provider on the testbed nothing leaves. Under a minute | Windlet.Accounting, Windlet.Synchroniser, Windlet.Api, the search store, `best` |
| `python Windlet.Api/testbed/e2e-payments-cli.py` | buying cash in the provider's test mode (spec#203), with best-cli as outsiders, a headless browser on the payment page with the published test cards, and the Stripe CLI forwarding the notifications and playing the bank: a top-up refused without a billing identity, paid, `CashBought` on the stream with the amount before tax, the invoice naming the identity, a delivery repeated adding nothing, a forged signature refused, a refund, a lost and a won dispute each counted once, a member buying for a workspace and a refund reaching it once closed, and a US address refused without its postal code and opening the page with it and its state, then cleared at the provider when a GB address of one line replaces it. Says what tax the page added. Needs `testbed/set-stripe-test-keys.ps1` (the keys go to accounting and api only, through their environment) and a `stripe login` on the sandbox, which it checks first. A few minutes | Windlet.Api, Windlet.Accounting, Windlet.Synchroniser |
| `python Windlet.Api/testbed/e2e-workspaces-cli.py` | a workspace through the API with best-cli (spec#200, `--tenant`, spec#204), as three outsiders signed in with `best login`: opened by a name alone from the person's own account; an invitation a stranger cannot answer, read and accepted by the person it was sent to; a member neither offered nor let do what is the owner's; the member's image pushed to the workspace's namespace with Docker on their own key, a stranger's key refused; their data in its storage; their job from both, placed by market-pm on the workspace's node (played here with its key), on the workspace's bill and named as who ordered it, with nothing of it on the member's own account; closing refused while it runs; a hand-over and back; the removal ending the member's stream, refusing their next call and registry login; the close. Needs a best-cli that knows `--tenant` (`WINDLET_BEST` names one). A minute or two | Windlet.Api, Windlet.Accounting, Windlet.Market, Windlet.Synchroniser, Windlet.ProcessManagers |
| the browser on `http://localhost:5182` (the admin UI's dev server on `http://localhost:5184`) | a page change in every state it adds, at desktop width and at 375 px; signing in is the person's own (Hanko email or passkey), an assistant drives everything around it | Windlet.Ui, Windlet.Ui.Admin |
| `bash Windlet.Node/scripts/gate.sh` | the node on its fakes: the card, the engine and the platform's surface faked, every order ending in a fact. Its local gate is its lane; no testbed process needed | Windlet.Node |
| the node on a GPU host against the API on 5180 | a change to the card or the engine on a real card: the node registered on a testbed account (`WINDLET_URL=http://localhost:5180`; the API listens on loopback only, so for another GPU host this machine forwards it there, `ssh -R 5180:localhost:5180 <gpu host>`, and nothing of this machine's is left on a rented one), an order run to its fact. The proof goes in `Windlet.Node/acceptance/`, every key, UUID and address redacted. A rented card is the owner's call: say its time and cost first | Windlet.Node (card, engine) |

A lane prints `E2E GREEN` (the fake node `FAKE NODE: the order ran end to end`) or stops red at the first failed check.
Set `PYTHONIOENCODING=utf-8` on Windows.

## Gotchas

- Nothing is kept in the API: the accounts, keys and registrations are Accounting's, the orders and nodes the Market's,
  and they outlive every restart, so every lane that opens one cleans it up (THE RULE below).
- The change stream keeps its own checkpoint (`windlet-changes-position`): what the market decides while the Synchroniser
  is down reaches the stream after its replay, and a restart tells again at most what was confirmed in its last second
  (the checkpoint is saved every second): a reader may read that twice, under two offsets. With no checkpoint yet, the stream
  starts at the store's end as that first start finds it.
- A command on the queue is the worker's own envelope, PascalCase (`Id`, `Time`, `Type`, `Source` = `accounting`,
  `DataSchema`, `DataContentType`, `Data`), as `testbed/e2e-accounts.py` publishes it. The CloudEvents spec's lowercase
  names bind nothing, and the worker fails the message on a null schema.
- `sbq-windlet-accounting` and `sbq-windlet-market` must each show exactly `consumers=1`: two is a second worker (a
  background `dotnet run` from a session), zero is a dead one (read its log).
- A completed background task is not proof a host died: a wrapper can exit while its `dotnet` child keeps the port. The
  scripts stop a component by its log file, its apphost and its port.
- The UI reloads on a source change by itself; a change to its environment needs `restart-component.ps1 ui`. With
  `WINDLET_UI_DIR` set to another checkout's `frontend` (a contributor's squash in a scratch worktree), the start and
  restart scripts serve that one on 5182 instead.
- `scripts/gate.ps1` of the API builds in Release and serves its best-validate host on 5181 from a test, over a fake of
  Accounting, the Market and the stream, so the gate runs while the testbed does and needs none of it.
  Windlet.Ui's gate on Windows: the `.svelte.test.ts` files cannot load there (vite's module runner), so its
  `scripts/gate.sh` runs check, test and build in a `node:24` container from `git archive HEAD`, and the image step on
  the host, by itself: it gates what is committed (Windlet.Ui's README).

## THE RULE: EVERY RUN CLEANS UP AFTER ITSELF

A lane that makes an account makes a real one, in the store every testbed on the machine shares. So:

1. Its cleanup is registered with `atexit` the moment the account exists, never at the end of the happy path: a run that
   dies half way still cleans. `KEEP=1` is the only way to keep it standing.
2. A test account is an `e2e-` id onboarded with an `@example.com` address, and nothing else ever is.
3. The account lives in its streams, not in its document: the cleanup tombstones its `WindletAccounting-*` streams and its
   registrations' (`ES-HardDelete`), then deletes its partition and their documents from `windlet-platform-dev`, and its
   nodes' readings (`windlet-telemetry-dev` and their history) and its jobs' logs from the telemetry's store on 5188 once
   the telemetry's queues are read (the sweep takes those that land later). Until a scavenge drops the events, a
   Synchroniser start within the day folds the run back (the `TestAccounts` rule: older test accounts are skipped), so
   every run first sweeps the index of the `e2e-` accounts whose stream is tombstoned. A cleanup that could not finish
   ends the run red (`CLEANUP RED`), whatever the lane said before. The fake-node lane's `-Keep` keeps its account too.
4. A lane publishes nothing until its consumer is there: a command left in a queue makes its account after the cleanup.
5. A new lane without its cleanup is not finished. `testbed/e2e_support.py` holds it (`require_consumer`, `sweep`,
   `Cleanup`), for a lane in Python by import and for one in another language as `python testbed/e2e_support.py ready`
   before its first command (rule 4 and the sweep) and `python testbed/e2e_support.py cleanup <e2e-account> [<registration id> ...]`
   at its end. A registration a lane opens goes with its account: its label starts with the account's id, so the cleanup
   finds it even when the lane never learned its id, and the sweep finds one that landed after its run.
6. The admin lane makes no account: its cleanup revokes the testbed administrator's key and tombstones its admin
   registrations' streams (`WindletAccounting-AdminRegistering-*`, their label `e2e-admin lane ...`, swept the same way).
   The administrator's own stream (`WindletAccounting-Administering-e2e-admin-testbed`) stays, keyless: it is the
   testbed's one administrator, the same every run, and a tombstoned stream could never be written again. So does the
   platform's settings stream (`WindletAccounting-ConfiguringPlatform-platform-001`): the cleanup sets the registry quota
   back to the value the run found, a fact more on it.
7. The fleet lane makes no account: its node is named `e2e-...` on `fleet-001`, and its cleanup tombstones the node's
   `WindletMarket-Hosting-<node id>` stream, deletes its document, and, once the telemetry's queues are read, its readings
   (the latest and the history, by the node's id); the sweep deletes the documents of earlier e2e fleet nodes whose stream
   is tombstoned, after the sweep every lane runs (rule 3). That one also clears another lane's orders a Synchroniser restart
   folded back with their output pending. market-pm asks the market to fail them, and each ask waits out the API's settle
   time; it sends in the background and backs off an ask that keeps failing, up to an hour, so they hold up none of its
   other decisions and no market-pm restart is needed (spec#189).

## Deploying what was pushed

A maintainer with merge rights on DotQuant.Iac and the cluster's kube context deploys (`SDLC.md` section 4):
`bash Windlet.Api/testbed/deploy-prod.sh <component> ...` (accounting, market, synchroniser, telemetry, api, market-pm, gateway, ui, ui-admin, in that order) after the push.
Windlet.Node has no deployment: its push is its release, which its CI signs and puts in the bucket `windlet-releases`,
and a host owner installs or upgrades it with that bucket's `install.sh` (its README, Install and upgrade).
For each it takes the sha the component's `origin/main` holds, waits for the DotQuant.Iac pull request CI opens for it
(stopping at a red CI run), squash-merges it, nudges the component's Argo CD Application (`refresh=hard`), waits for the
rollout and for the replaced pod to be gone, and prints the image the deployment runs; it ends, once windlet.io answers
`/healthz` and `/.well-known/best`, with the site lane on windlet.io, and, when `ui-admin` was among them, once
admin.windlet.io answers. `<component>=<full sha>`
deploys another sha.
