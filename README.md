# Windlet.Api

The API of **Windlet**, the platform of Amarcode-Studios for a group's own GPUs, shared with people they know and run by them and
their agents: a machine joins an account or a workspace as a node, and a job ordered by its card runs only on those machines,
at no price (spec#289). Agent-first, exposed through the [BEST protocol](https://behavioralstate.io/) in the shape of Sudio's and
DotQuant's `Api.Baas` (behavioralstate/spec#55, decisions 7 and 8): one entry point for commands as CloudEvents, a JSON
schema per command validated before ingestion, the host allow-list and the schema's `x-scope` as the two gates, the
principal from an API key or a Hanko session. The surface is BEST's only: queries, commands, workflows and the event
stream, by name through the catalogues; there is no resource-style route.

The accounts, their agent keys and the agents' registrations are **Windlet.Accounting**'s (behavioralstate/spec#126): the
API sends their commands to its queue on RabbitMQ and reads them where **Windlet.Synchroniser** folds its facts, one
Elasticsearch index. The market (orders and the nodes that run them) is **Windlet.Market**'s (spec#127), the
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
and `get-job-stats` read them back (spec#132). So is an agent key's use: the API publishes it to the `windlet-key-uses` exchange at most once for a key in `KeyUseSeconds` (60), under a hash of the key's hash, the telemetry keeps it 90 days, and `get-account` reads each key's newest back as its `last_used_at`; no event and no write of the read model comes of a request (spec#245). A use is a request with the key, a stream it holds open, its exchange for a token, a docker login or a connection through a job's port; a token's own requests are not. A read that fails or takes past `KeyUsesReadSeconds` (2) makes `last_use_known` false, and the account still answers. The API pulses on the same exchange every `EdgePulseSeconds` (10), so market-pm can tell a node's silence from the edge's.

```text
Person (Hanko session)  ·  the person's agent (account key)  ·  a node (node key)  ·  the platform's own credential
Administrator (Hanko session, admin project)  ·  the administrator's agent (admin key)
        │  BEST: GET /.well-known/best · /api/best/tenants/{account}/{commands,queries,workflows,events}
        │        GET /.well-known/best/admin · /api/best/tenants/platform-001/{commands,queries,workflows,events}
        ▼
┌───────────────────────────────────────────────────────────────────────┐
│ Api        the one host: manifests, the two gates, the device flow,    │
│            the token endpoint, the Hanko session, the event stream     │
│ Services   the plumbing (validator, schema catalogue, ingestion), the  │
│            router (an account's command to Accounting, the market's    │
│            to Windlet.Market, each validated and refused in words      │
│            first) and the queries                                      │
│ Contracts  the seams: IDataReader, IAccountStore, IMarketStore,        │
│            ICommandBus, IReadingsBus, ILogsBus, IKeyUseBus,            │
│            ITelemetryReader,                                           │
│            IEventFeed, the models                                      │
│ Bus.RabbitMq        ICommandBus: the components' queues; IReadingsBus, │
│                     ILogsBus, IKeyUseBus: the readings, logs and key   │
│                     uses exchanges;                                    │
│                     IEventFeed: the Synchroniser's change stream       │
│ DataReader.Elastic  IAccountStore, IMarketStore: the Synchroniser's    │
│                     index, with the telemetry's readings joined in;    │
│                     ITelemetryReader: the telemetry's logs and history │
│ Payments.Stripe     IPaymentProvider: the payment page, the portal,   │
│                     what a signed notification says                   │
│ Analytics.Google    ISiteAnalytics: windlet.io's visits from GA4      │
│ FakeNode   a node in the small, for the end-to-end run                 │
│ Tests      NUnit over the real pipeline                                │
└───────────────────────────────────────────────────────────────────────┘
```

## Buying cash

Spec#203's second slice. `start-top-up` and `open-payment-portal` are answered here (`PaymentCommands`), through `IPaymentProvider`, whose adapter `Payments.Stripe` is the only code
that names the provider: the surface says `url`, `payment_ref` and "the payment page". A payment is known by its Checkout Session's id from the 201 onward. The billing identity
is the only source of what an invoice names: every top-up copies it to the account's one customer, and the page takes no other. Tax is added on top at purchase, and the balance counts the amount before tax.

Cash moves on the provider's word alone: `POST /api/best/webhooks/payments` (`PaymentWebhookController`), anonymous, on no catalogue, opened by its signature and nothing else. A signature
that does not hold is a 400 and appends nothing. A signed `checkout.session.completed` that is paid sends `record-cash-bought`; `refund.created` and `charge.dispute.funds_withdrawn` send
`record-cash-taken-back`, their cents brought back to the cash before tax in the proportion the payment paid, rounded down; `charge.dispute.funds_reinstated` and `refund.failed` send it and `record-cash-restored`,
so what comes back is taken once whatever order the provider tells it in. Each is taken once by the provider's own reference, so a redelivery appends nothing. What it does not take is logged and answered 200; a bus or a provider that
does not answer is a 503, so the provider sends it again.

Configuration: `Payments__ApiKey` (a restricted key: Checkout Sessions, Customer Portal sessions and Customers) and `Payments__WebhookSecret`, from the environment, sealed in production. Without the key the payment commands and `set-billing-identity` leave the
allow-list, `get-cash` and `get-cash-history` are not served, the recipes on them go with them (a host that charges nothing shows no cash, spec#295) and the webhook answers 404. With it and no secret the host refuses to start, and a development host refuses a key that is not test-mode. Windlet.Accounting holds its own key, for refunds. The endpoint subscribes to
those five events. `Payments__AutomaticTax=false` turns the provider's tax off, for an account it is not set up on.

## The spaces

**The public space** (no credential): the root manifest at `/.well-known/best`, the public surface at
`/api/best/public` with `get-menu` (nothing while `market.own_nodes_only` holds, spec#295; else the sizes, their floors and prices, and the disk an order may buy past its size's, `max_disk_bytes` and
`extra_disk_price_per_gib_second`, from `src/Api/menu.json`, each size at the price of its `price.*` platform settings and with the disk of its `size.<name>.disk_bytes` once an administrator has set one, spec#241; and the catalogue, spec#251: `offers`, one per GPU model
pooled across every host's cards of it, matched by the device names a node reports (`device_names` in `menu.json`, a card selling as the one offer
that names it), each with its model, title, floors and its price per second and
per hour (no speed, which the host and the job decide), and `filters`, floors with no price that accept every offer meeting them, with their price range, each with the room a size has; an administrator sets both with `set-offers`, each list whole, read back with the device names on `get-offers`, spec#257; the size settings `size.*` and `price.*` reach only an order by size, spec#274),
`get-onboarding-info` and, on a host with a registry signing key, `get-runtimes` (spec#161: the runtimes the nodes keep,
each its public `from` to build on and the platform's copy a node pulls when it starts unless its owner turned that off,
and how to layer an image so a node pulls it fast: every layer about 1 GB but a model its engine reads as one file, a node downloading 8 at once where its
installer set Docker so, 3 elsewhere), and its events stream, `/api/best/public/events/stream` (spec#278: the menu as `get-menu` answers it with no credential, so nothing while `market.own_nodes_only` holds, never the counts, as `Menu` telemetry with no id when it opens and each time it changes, read by the same feeder as the accounts' streams; no fact and no `Last-Event-ID`, its `GET /events` always empty; at most `EventStreams.PublicPerAddress` open from one address, an IPv6 address counted by its /64, and `PublicOnHost` on the host), and sign-in: a person signs in with Hanko on the site; an agent registers by the device flow
(`POST /api/best/auth/device`, the person approves on the site, the key from `POST /api/best/auth/token`).

**The registry's tokens** (spec#144): `registry.windlet.io` (CNCF Distribution) sends a client to
`/api/best/auth/registry-token`, Docker token authentication: the account id and its key as Basic credentials (`docker
login`, GET) or as an OAuth2 password grant (containerd, POST). It answers an ES256 token for the registry's service alone,
its key named by its RFC 7638 thumbprint, granting pull and push on the repositories under `<account id>/` and nothing else
asked: another account's repository and the catalog are left out, so the registry refuses them. `Registry:SigningKeyFile`
is the key's PEM (a sealed secret mounted on the cluster; the testbed's is made by `testbed/registry-key.ps1`); without it
there is no registry route and no `get-registry`, and a key file that is missing stops the host at its start.
The registry checks a token by its signature and expiry alone, so a token works for its whole `Registry:TokenSeconds`
(15 minutes): one issued before its key was revoked still pushes and pulls until then. A node's pull token works for
`Registry:NodePullTokenSeconds` (6 hours, the node's default `WINDLET_PULL_LONGEST`), since the engine asks for each layer as
it starts it, cannot ask for a new token, and starts a pull it gives up again from nothing (spec#175). So one issued while
its order was live outlives the order by as long, pulling that one repository alone. Every account's quota there is the platform setting `registry.quota_bytes` (50 GiB until an administrator sets it), or the account's own when an administrator gave it one with `set-account-setting` (spec#148), which
`get-registry` states; what an account keeps is not measured yet, so no push is refused for it. `Registry:CleanUp` says when the untagged images go. `run-job` takes an image
on `Registry:Host` only under the ordering account's id (the testbed's registry on localhost is the platform's, not a
local one). It sizes such an image from its manifest first (`IImageSizes`, `RegistryImageSizes`: a pull of that repository signed
for the API itself, the layers summed, an index read through its linux/amd64 manifest; spec#163), records it on the order
(`ImageBytes`) and refuses one no node on the market that serves the size pulls, naming both sizes; the node the order is placed on asks `get-pull-credential` for a pull of that repository alone, while the
order is live; the recipe `push-and-run-an-image` leads an agent from the login to the job's logs.

**The stacks** (spec#154): ready images, each a runner with an open model baked in, kept by the platform under
`<Registry:Host>/stacks/` and listed in `src/Api/stacks.json`, each pinned by its digest, so what runs is what was
reviewed; a new push under a stack's tag changes nothing until the catalogue moves. `get-stacks` lists them to a signed-in
account alone (the account's key or the person's session; never the public lane), with the model, the licence of its
weights, the smallest size it runs on and that size's price, and how to give it prompts. `run-job`'s `Land` (spec#218) gives a job a writable `/land` with no network: its node stores each file it renames there as the account's object `landed/<order>/<name>` through the node commands `begin-job-landing` and `complete-job-landing`, one presigned PUT per file that stays with the node, and `ResultLandedV1` records it on the order, whatever its end, told on the stream as `ResultLanded` and counted on `get-job-output`'s `landed`; a node says it offers this with its readings' `JobLand`, `get-menu` tells `job_land`, and `jobs.landed_per_order` bounds the files. `run-job`'s `Network: sites` (spec#211) lets a job download over https from the sites the platform setting `jobs.allowed_sites` holds, exact hosts and never a wildcard, written onto the order when it is taken and told to get-menu as `job_network`, and goes only to a node whose readings say `JobNetwork` (`Placement.GivesNetwork`, the same as market-pm's `Fit`); a node of the fleet has it on from its startup script. It must name `DiskBytes`, since what it downloads goes under `/work`. `run-job`'s `Port` makes a job answer callers at `https://<order>.<Gateway:Url's host>` (`Windlet.Gateway`), with its account's key, down a tunnel its node opens: no port opens on the node. It goes only to a node whose readings say `JobPort` (`Placement.GivesPort`, the same as market-pm's `Fit`), must name `DiskBytes`, is refused while the API names no gateway, and is capped at the platform setting `jobs.relay_gib_per_order`. `endpoint` appears on `get-orders` and the stream only from the node's `JobListening` until the order ends. The relay reads `get-gateway-route` and `get-gateway-node` on the platform lane; `get-gateway-route` takes a caller's key as its `key_hash` or an order token from `issue-order-token` whole in the `X-Order-Token` header, never in the address, one or the other, and a token routes only its own order while it runs and before it expires. `run-job` takes an image under
`stacks/` only when it is exactly one the catalogue lists, and the node an order of one is placed on is given a pull of
that stack's repository alone by `get-pull-credential` (`STACK_NOT_LISTED` once the catalogue no longer lists it). An image
under `playground/`, the Playground's templates and servers built from Windlet.Training, is taken and pulled the same way,
only when a template or server of the catalogue names it exactly (`PLAYGROUND_NOT_LISTED` once none does). No
account is ever granted anything under `stacks/` or `playground/` at the token endpoint, so the weights are pulled by a node for an order
and never downloaded by anyone. Only an administrator pushes there: `docker login <Registry:Host> --username platform-001
--password-stdin`, their agent's admin key piped in, is granted pull and push on `stacks/<repository>` and `playground/<repository>` and nothing else,
an account's namespace included. The stacks' Dockerfiles and their runner are `stacks/` (its README says how one is built,
proved and listed); the recipe `run-a-model` leads an agent from the stacks to the answers in the job's logs; with no stack in the catalogue `get-stacks` answers an empty list and `run-a-model` is not published, in the workflows or a page's context (`StackCatalogue.Leads`, spec#345).
`stacks.json` also lists the runtimes the nodes keep (spec#161): each the platform's copy, under `stacks/`, of the
public image the stacks are built on, by the same digest (an administrator copies it, `crane copy <from>
<Registry:Host>/stacks/<name>:<tag>`, tagged so the clean-up keeps it), so a node that pulled it when it started downloads
only a stack's own layers, and so does an account's image built `FROM` that public reference. `get-runtimes` tells anyone
which, and `push-and-run-an-image` leads an account's agent to build on one.

**The workflows a caller reads** are those it can take every step of. One it cannot drive only for where it stands or its
role there, as a workspace's member who may not change a node's settings, is named in the route's entry (`GET /api/best/tenants/{account}`, its
`note`) with the words its command is refused with, and `GET /workflows/{id}` answers 403 with the same words (spec#337): the
caller learns it exists and who drives it. The index itself keeps BEST's shape, which takes no other member. A recipe of
another lane is not named.

**The authenticated space** (`/api/best/tenants/{account}`; the account is the person's tenant, the Hanko user id). A command
sent there may leave `TenantId` out, and none of its schemas requires it: the route writes its account (`BestController`, spec#306,
spec#309), a blank one too, and one that is not text is refused. The platform credential gets the same for an account's own
command (`x-scope: tenant`); a `tenant-or-admin` one it leaves `TenantId` out of stays the fleet's:

| Kind | Name | Who sends it |
|---|---|---|
| query | `get-account`, `get-orders`, `get-order` (`order=`: one order as `get-orders` shows it, however old; another account's reads as none), `get-workloads`, `get-usage`, `get-nodes`, `get-node` (`node=`), `get-menu`, `get-registration` (`userCode=`) | the account's key, the person's session |
| query | `get-page-context` (`view=`, with `order=` or `node=`, and `tab=`): a page of the account's site in one read: what it shows in short (states and figures, never an email, a key's hint or a job's logs), the actions it offers now with the inputs already known, what only the person does there, the reads that go deeper and the workflows that fit it. The Console reads it on every turn from the path the page sends (`Services/Console/PageContext.cs`, matched against the site's routes), as a tool's answer it does not keep; a new page of the site gets its view here | the account's key, the person's session |
| query | `get-registry` (spec#144): the account's image registry, its namespace (the account id), the `docker login` with the key on standard input, how long a token works, the quota and when untagged images are deleted; served only on a host with a registry signing key | the account's key, the person's session |
| query | `get-templates`: ready starting points for an order, each with its title, image, arguments and deadline, the disk its run needs (`disk_bytes`, run-job's `DiskBytes` on an order by `Model`, so an order on an own card does not take the platform's 50 GiB default, and left out on one by `Size`, `Offer` or `Filter`, whose disk is at least its own; spec#331), and the arguments the person may change, each explained with its default and range (an `input` one is a file under `/input`, its key in run-job's Inputs, and it may name an example to try it with: a pinned https address, its size and SHA-256, uploaded under the default's key): the catalogue's `templates` (`Windlet.Node/acceptance/first-order.md` proves `hello` and `nvidia-smi` on a node; `couch`, `planted-bugs` and the `couch-gpt` server have no recorded proof yet, spec#345) and its stacks with their smallest size; and `servers` (spec#329), the catalogue's model servers, each `{ name, title, description, image, loads, args, port, deadline_seconds, disk_bytes }`: the file name it loads, args with a literal `{file}` once for that file's path under `/input`, ordered with run-job by `Model` on the account's own card, its `Port`, `DiskBytes`, `DeadlineSeconds` and `Inputs` naming the file; each held by `ServerTemplate.Fault` (pinned by digest, a port run-job takes, `{file}` once, a positive deadline and disk) (`couch-gpt`, Windlet.Training's `gpt-serve`). Every template and server names `contract`, the version of the image contract it meets (spec#356; null on a stack), and a template that continues an earlier run names `resume`, args added after its own with `{dir}` once for `/input/orders/<id>` (couch's is `--resume {dir}`, Windlet.Training's `train.py` from 0.2.0; null when it cannot) and `resume_file`, the file an earlier output must hold for it to be continued, which `get-storage`'s `files_named` finds (couch's `last.pt`); `Fault` refuses an entry with no args, no contract the platform serves, a `resume` without `{dir}` exactly once or setting a flag its args already set, a `resume` without a `resume_file` or the reverse, a `resume_file` that is not one file's name, and `{dir}` in args, and `StackCatalogue.Load` refuses a catalogue holding any such entry, naming every fault, so the host never serves it. A signed-in account reads it; run-a-job offers it as an optional step |
| query | `get-contract` (spec#356): the image contract by `version` (one of the versions served, the latest without it; any other is a 400 naming them): `versions`, `training` (`line_prefix` `windlet-training/1 `, `line_max_chars` 4096, `line` the JSON Schema of the object after the prefix, `resume` with its `{dir}` placeholder and `/input/orders/`) and `serving` (`path` `/v1/chat/completions`, `request` and `response` JSON Schemas). The schemas are `src/Api/Contract/<version>/*.schema.json` (2020-12), read once as the host starts (`TemplateContract.LoadAll`, a missing one stops it) and built in a registry of their own (`TemplateContract.Built`), since each names its `$id`. A signed-in account reads it; `ARCHITECTURE.md` "The image contract" says what it binds |
| query | `get-stacks` (spec#154): the platform's stacks, each with its image pinned by digest, its model and the licence of its weights, the smallest size it runs on with that size's price, how to give it prompts and what it prints; served only on a host with a registry signing key | the account's key, the person's session |
| query | `get-job-logs` (`order=`, `after=` a seq, `from=end` for a tail, `limit=`, `wait_seconds=` up to 25 to follow), `get-job-stats` (`order=`, `points=`: run and billed seconds, the cost, the device's readings in the job's window, summarised and as a series), an order of another account answering `ORDER_NOT_FOUND` | the account's key, the person's session |
| command | `run-job` (by `Offer`, one GPU model, or `Filter`, every offer meeting its floors, with an optional `MaxPricePerSecond`; or by `Size` while the pages order by it: the order records what it asked for and the offers it accepts at their queued prices, spec#252, and is placed only on a card of an accepted offer, the cheapest first, at that offer's price, spec#253), `stop-job`, `revoke-api-key` (`KeyId`: the person names any of the account's keys, an agent leaves it out and ends its own, and may end no other) | the account's key, the person's session |
| command | `issue-order-token` (`Order`: the 201's `answer` holds `token`, `wot_` and a stateless HMAC of the account, the order and when it expires, under a signing purpose of its own, so it never reads as a read-only token nor one as it, and `expires_at`, the platform setting `jobs.order_token_seconds` from now, five minutes by default; it reaches that order's port through the gateway, which sends it to `get-gateway-route` in the `X-Order-Token` header, never in an address, and opens nothing on the platform; nothing is kept, and nothing but its expiry or the order's end stops it; refused 404 in the same words when the order is missing, another account's or ended, and 409 when the order has no `Port`; offered only where `BestAuth:TokenSigningSecret` is set; spec#329) | the account's key, the person's session, a person in its workspace on the workspace's route |
| query | `get-cash` (served only with the payment key, spec#295: what the account holds, on the route of a person or a workspace alike: `currency`, `balance`, `available`, `changed_at`, in whole millionths of the menu's currency, 0 for an account that never held any; an order that ended draws what its metering billed, `CashDrawn`, and none holds cash yet, so `available` is the balance; spec#203), `get-cash-history` (`from=`, `to=` both included, `after=` the page before's `next`, `limit=`: every fact newest first, its `type`, `ref`, `payment_ref`, `bought_by`, `amount`, below zero when it took cash, the `balance` it left, `reason`, `at`; never who sent it, which `get-account-cash` alone reads) | the account's key, the person's session, a workspace's people |
| command | `submit-feedback` (`TenantId`, `FeedbackId` your own UUID, `Message`, `Page` a path and nothing after it, `Context` plain key/value strings, `Trail`: on the person's own route, a workspace's refused naming it; what cannot be used of the moment is dropped, never the message; the same id and words answers as the first did, other words a 400 naming `FeedbackId`, past 20 unanswered a 400 in words; answered once `get-support-thread` reads it; spec#230) | the account's key, the person's session |
| query | `get-support-thread` (`limit=`: the conversation, oldest first, each with `id`, `author` user or support, `message`, `page`, `at`, and `last_message_at`, `last_author`; never who answered) | the account's key, the person's session |
| command | `set-billing-identity` (allowed only with the payment key, spec#295; `TenantId`, `LegalName`, `AddressLines`, `Country`, `BillingEmail`, `RegistrationNumber`, `PostalCode` and `State` when it has them, whole: the legal entity the account is invoiced as, read back as `billing_identity` on `get-account`; refused naming the field for what an invoice could not carry, the same identity again sends nothing, answered once `get-account` reads it; on a workspace its owner, spec#203) | the account's key, the person's session |
| command | `start-top-up` (`TenantId`, `Amount` whole millionths before tax, a whole cent, within `funding.min_top_up` and `funding.max_top_up`: the 201's `answer` holds `url`, the payment page, `payment_ref`, also the 201's `correlationId`, `amount`, `currency`, `expires_at`; appends nothing, the same command id opens the same page, tax is added on the page; refused naming `billing_identity` without one; any of a workspace's people, spec#203) | the account's key, the person's session |
| command | `open-payment-portal` (`TenantId`: the 201's `answer` holds `url`, a short-lived link to the account's invoices and saved card; appends nothing; refused in words before any purchase; on a workspace its owner, spec#203) | the account's key, the person's session |
| query | `get-settings` (the account's own settings, `Services/Platform/TenantSettings.cs`: each with its `values`, `value`, `default`, `is_default`, and `set_by`, `set_at` once set; `node.upgrades`, `manual` by default or `automatic`, is how the nodes it hosts move to a newer build, spec#134) | the account's key, the person's session |
| command | `set-setting` (`TenantId`, `Name` a setting of the catalogue, `Value` one of its values, else a 400 naming the field; recorded on the account's stream in Windlet.Accounting and answered once `get-settings` reads it; who set it is the command's sender, spec#148 decision 9) | the account's key, the person's session |
| query | `get-storage` (`prefix=`, `after=`, `limit=`: the account's objects, listed from its facts with `used_bytes` (objects and outputs), `open_uploads_bytes` (apart from it, on the first page, null when the store cannot say), `quota_bytes`, `over_quota`, `next` and, on the first page, `outputs`: the orders whose output is stored, the newest order first (by `placedAt`, a date in every index), each `{ order, bytes, files, files_truncated }`, spec#344; with `files_named=` (file names, comma-separated, at most 16, each 1 to 256 UTF-16 code units with no space at its ends) `files` lists each output's files of those names and `files_truncated` says its node's list was cut, both null without it, so one read finds every stored checkpoint, spec#357), `get-open-uploads` (the account's open uploads with their ids, for a client that lost one), `get-object-url` (`key=`, a short-lived GET), `get-upload-parts` (`upload=`, `from=`, `limit=`, fresh part URLs of an open multipart upload), `get-job-output` (`order=`: `state` none, pending, stored, failed or forgotten, `bytes`, `files`, `files_truncated`, `reason`, and once stored a download `url`) (spec#150); served only on a host with `Storage:Endpoint` and `Storage:Bucket` | the account's key, the person's session |
| command | `request-upload` (`Key`, `Bytes`, `Shape: single`), `complete-upload` (`Upload`, `Parts`; past `StorageCommands.FinishWait`, 20 seconds, its answer is `UNAVAILABLE` saying to send it again, and asking again joins the move under way), `abort-upload`, `delete-objects` (`Key` or `Prefix`), `forget-job-output` (`Order`), and `run-job`'s `Inputs` (keys, prefixes ending in `/`, `orders/<order>/`, expanded at ingest by the account's facts and recorded on the order; refused by field `Inputs`) and `DiskBytes` (the order's disk past its size's, up to the menu's `max_disk_bytes`, each GiB past the size's priced into the receipt's price per second; refused by field `DiskBytes`) (spec#150, spec#190) | the account's key, the person's session |
| command | `approve-registration`, `deny-registration`, `generate-api-key`, `register-node`, `revoke-node-key` | the person's session only (`x-sender: person`) |
| command | `set-node-setting` (`Node`, `Name`, `Value`; spec#273: one of a node's settings, or `null` for the machine's own, the account's person or agent; the list, each one's unit and bounds are `Services/Platform/NodeSettings.cs`) | the node's account, its owner in a workspace: refused past its bounds, when pinned, or on a build that takes none |
| query | `get-node-settings` (`node=`: each setting with its group, meaning, unit and bounds, `value` as the node runs it, `set` as the account set it, `pinned` and `refused`; `takes_settings` and `waiting`; the recipe `change-a-node-setting`. A node's readings are answered with `settings`, what its account set as its env file would hold it, and say `Settings`, told live as get-node's `settings_said`) | the node's account |
| query | `list-workspaces` (where the person works: their own account and every workspace they are in, with their role), `list-invitations` (the invitations waiting for their address), both on their own route; `list-workspace-members` (its people and the invitations waiting), on a workspace's | the person's session or agent's key |
| command | `create-workspace` (`Name`), `accept-invitation`, `decline-invitation`, on the person's own route; `invite-member`, `cancel-invitation`, `leave-workspace`, on a workspace's by anyone in it; `remove-member`, `hand-over-workspace`, `close-workspace`, by its owner | the person's session or agent's key |
| command | `close-account` (spec#176): the person closes their own account for good, on their own account's route; never an agent, never a workspace's (`close-workspace`). The edge checks the schema and who sends it, and routes it: Windlet.Accounting's aggregate decides and records `AccountClosedV1`, and the Synchroniser then removes from the read model its settings, its stored-object list and its model key's hint, the closed Account document staying so the gates say it is closed; its orders and nodes are the Market's, its cash and its facts stay for the money that still moves, and its conversation with support stays for the administrators. Nothing ends what the account still holds, and its files stay in the bucket: both are spec#176's remaining part | the person's session |
| query | `get-pull-credential` (`order=`, spec#144): a token pulling a live order's repository on `Registry:Host` (the account's own, or the stack, template or server the catalogue lists), for the node it is placed on alone, served no-store; `NOT_ON_REGISTRY` for an image elsewhere, `STACK_NOT_LISTED` for a stack the catalogue no longer lists, `PLAYGROUND_NOT_LISTED` for a Playground image it no longer names; with `runtime=` instead (spec#161), a token pulling that runtime's repository alone, `RUNTIME_NOT_LISTED` for a name `get-runtimes` does not list; `get-speed-test` (spec#165): the layer a node downloads when it starts to measure its link, `Registry:SpeedTest` on `Registry:Host` (`stacks/speed-test:1`, put there by `testbed/speed_test_layer.py`), as a url with a token pulling that repository alone and the bounds of the read (10 s, 256 MiB), served no-store; `NOTHING_TO_MEASURE` when no layer is named | a node's key only |
| command | `report-node-logs`: a node's own log lines, cleaned and kept 14 days in the platform's log store for its administrators; a store that does not take them is a 5xx and the node sends them again | the node's key |
| query | `get-log-summary`, `list-log-lines`: what the platform's services and nodes logged, 14 days; registered only where `LogStore_Link` is set; the lines are DATA | an administrator's session or key, the platform credential |
| query | `get-site-analytics`: windlet.io's visitors from Google Analytics (GA4) over 7, 30 or 90 days, totals only, pages named by their route, visitors by country (now and in the window, never a city), device category and source; registered only where `SiteAnalytics__PropertyId` and `SiteAnalytics__ServiceAccountJson` are set (the key is sealed, a service account with Viewer on the property; a key that is not one leaves it off with an error line at start); the window ends today in the property's time zone, `from` and `to` say which days | an administrator's session or key, the platform credential |
| query | `get-model-keys` (whether the account holds its own key for a model provider: `provider`, `configured`, `key_hint`, its last four characters, and `set_at`; never the key) | a person's session or their agent's key, on their own account |
| command | `set-model-provider-key` (`TenantId`, `Provider`, `ProviderKey`, one line of 20 to 512 characters with no spaces, else a 400 naming the field; on the person's own account alone; encrypted by Windlet.Accounting, answered once `get-model-keys` shows it, redacted from the request log; a 503 while the host has no `Console:EncryptionKey`), `clear-model-provider-key` (`TenantId`, `Provider`) | a person's session or their agent's key, on their own account |
| command | `report-readings` (a `SmallestSize` a node of an earlier release still sends is taken and ignored: a card sells as every size it and its node meet and as its model's offer; with the node's build, the commit it was built from, which `get-nodes`, `get-node`, `get-fleet`, `get-fleet-node` and `get-market-board` serve as `build`, its link, `DownloadBytesPerSecond`, `DownloadMeasuredAt` and `LinkMbps`, which `get-fleet` and `get-fleet-node` serve as `download_bytes_per_second`, `download_measured_at` and `link_mbps`, and `get-nodes`, `get-node` and the node's readings on its account's stream serve its owner as `download_bytes_per_second` and `download_measured_at`, which a size's link floor holds it to (spec#287); `link_mbps` is the administrators' alone, and a renter reads no node's, and `Draining`, true while it drains to upgrade itself, which `get-nodes`, `get-node`, `get-fleet-node` and `get-market-board` serve as `draining` and `get-menu` counts nothing free on, `Contract`, the node's contract its build speaks (`Services/Platform/NodeContract.cs`: the platform serves 2 and 1, a node naming none speaks 1 when it names its `Build` and 0 when not, and one below is held: `get-nodes`, `get-node` and `get-fleet-node` serve `contract` and `held`, why in words its owner acts on, `get-market-board` and the readings exchange `held`, which market-pm places by, and `get-menu` counts nothing free on it), and `FailedBuild`, the last build its installer put back, which `get-nodes`, `get-node` and `get-fleet-node` serve as `failed_build`, and `Fetching`, the inputs its orders are fetching, each order's `Objects`, `ObjectsFetched`, `Bytes` and `TotalBytes`, told on the stream as `InputsFetching` for an order placed on it and left out otherwise, never stored; its 201 answers `wanted_build`, the build Windlet.Node's release store (`NodeReleasesUrl`) names `latest`, read at most every 5 minutes, null when it cannot be read, and `upgrades`, the node's account's `node.upgrades`, held 30 seconds per account and forgotten by its `set-setting`, `manual` when its settings cannot be read, and `held`, as on `get-node`, null while it is served, spec#134), `report-logs` (to the telemetry, never the market's queue; logs only for an order placed on that node, live or ended within 5 minutes), `report-facts` | a node's key only (`x-scope: node`) |
| query | `get-job-inputs` (`order=`: the inputs of an order placed on this node and not started, a JSON array of `{key, bytes, url, unpack}`, served no-store, each URL a presigned GET under the ordering account's prefix), `get-job-output-part` (`order=`, `part=` 1 to 10000: one presigned PUT of the output upload, asked part by part) (spec#150) | a node's key only |
| command | `begin-job-landing` (`Order`, `Name`, `Bytes`: one presigned PUT for one finished file of an order that asked `Land`, at most 5 GiB; answers `upload`, `url` and `expires_at`; asked again for the same name, it replaces the earlier try), `complete-job-landing` (`Order`, `Upload`, `Sha256`: finishes it as any object at `landed/<order>/<name>` and records it on the order) (spec#218), `begin-job-output` (`Order`: opens the multipart upload of the output after the run ended, within `storage.output_seconds`; answers `upload`, `part_bytes` and `output_seconds`), `complete-job-output` (`Order`, `Parts` [{`Number`, `ETag`}], `Files` [{`Path`, `Bytes`}], `FilesTruncated`, `Seconds`), `fail-job-output` (`Order`, `Reason`: one of three; also the platform's, which market-pm sends for an output pending past its window) (spec#150) | a node's key only, and only for the order placed on it |
| command | `place-job`, `fail-job`, `stop-overdue-job`, `end-unconfirmed-stop`, `mark-node-up`, `mark-node-lost`, `mark-node-idle` (a node open and up with nothing placed on it for longer than `market.idle_node_seconds`, told once for the stretch, spec#333: `get-nodes` and `get-node` then give its `idle_since`), `mark-node-active` (an order placed on it ends the stretch) | the platform's credential only (`x-scope: platform`): the market's process manager |
| query | `get-market-board` (every account's live orders with their floors, the host memory one included, an order by an offer or a filter with its `accepted` offers, their prices and the device names market-pm places it by (spec#253), which no account's view serves, every node with its state, latest readings, the build it runs and the host memory its jobs share, the telemetry's pulse), on the platform's tenant | the platform's credential only |
| events | `GET /events/stream` (SSE, `id` on every fact, `Last-Event-ID` resumes; beside the facts, telemetry with no id: `Menu`, `get-menu`'s answer on opening and on each change, read again at once after a fact on the admin feed, the platform index refreshed first, and a second after a reading that changes what a node offers, then once more; `InputsFetching`, an order's inputs as its node fetches them, to its account and the admin lane; and `OrderReadings`, the device a started order runs on as `get-job-stats` charts it, at most once a second an order, to its account alone, never naming the node or the device; `NodeReadings` on an account's stream, each of its own nodes' readings as `get-node` shows what they give of its node, sizes among them, at most once a second a node and again when a menu moves its sizes, never its state or status, spec#280; `OrderLogs`, an order's new log lines as `get-job-logs` reads them, to its account alone as they land, each seq once, and to a stream with 8 of them waiting only `missed_through`, the highest seq it missed, spec#281; `KeyUsed`, one of the account's agent keys used, its id and `last_used_at`, read back off the key uses exchange by `IKeyUsesFeed`, at most once a minute a key, spec#284), `GET /events` (the newest facts, read to the end of the stream or a 503 saying it could not) | all of them; a node reads the stream filtered to itself, with no menu |

**The admin space** (spec#129; `/api/best/tenants/platform-001`, the platform tenant's route, its manifest at
`/.well-known/best/admin`): the route picks the lane and the credential opens it. An administrator is every person of the administrators'
Hanko project (`AdminJwtSettings`: its issuer, audience and JWKS endpoint; none, no admin lane), which takes no sign-up; in
production a project of their own, apart from the people's, and on the local testbed the people's: their own session on this route, or their agent's
admin key, opens the admin lane, and opens no account's route (a session of the administrators' project opens nothing
else, and a person's session is never an administrator's once the administrators have a project of their own); an account's key or session never opens this one, and the
platform's own credential reads every lane. An administrator's agent registers by the admin device flow
(`POST /api/best/admin/auth/device`, signed apart from an account's device codes; the administrator approves on the
admin site, `Onboarding:AdminVerificationUri`; the key from the same `POST /api/best/auth/token`), and its key, one per
administrator, is recorded on the administrator's own stream in Windlet.Accounting. It opens the admin lane until it is
revoked or replaced: by its holder (`revoke-admin-key`), or, for someone taken out of the administrators' project, with
`forget-apikey` (`User` = their Hanko user id or email), which an administrator in person or the platform's credential sends
as a CloudEvent to the lane's `/commands` (from Postman, say); it is no recipe's, and no agent's. An email two key holders
share is refused: name the user id. An agent they approved whose device code is still live (fifteen minutes from its
request) can still claim a key, so send it again once that code has expired: an approval unclaimed by then mints nothing.

`get-fleet` serves each node with its `node_id` (a node's name is one account's, so an id is how it is told apart), its
`owner` (`{kind: "fleet"}` when its account is `FleetTenantId`, compared trimmed and ignoring case as the Synchroniser reads a
partition, else `{kind: "hosted", account}`), its `status`, `on_market`, `holds_key`, `state`, its `idle_since` (since when it has been open and up with nothing placed on it, spec#333; null while it is not), `driver`, devices as the node
reported them, `free_disk_bytes`, `image_bound_bytes` and `image_room_bytes` (its latest readings': the room for order disks, the most an order's image may take on it, spec#163, and the room left for images past its disk floor on the disk its engine pulls to, which may be another disk, spec#215), `sizes` (what each device is sold as and, for the next size up, every
floor that stops it: `device_memory`, `compute`, `host_memory` or `disk`, with what it takes and what there is; what the host
space's `get-node` serves too) and `orders`, the orders placed on it and not ended (`order`, `account`, `size`, `phase`, `device`,
`started_at`; a placed order not yet pulling is `queued`). `get-fleet-node` takes `node=` as the node's id or its name (the
fleet's, or with `account=` a node registered on an account) and adds its `orders` (the node's newest 200), its `jobs` (every
live order first, then the node's newest 200 orders, newest first by `queued_at`: `order`, `account`, `size`, `phase`,
`device`, `image`, `queued_at`, `placed_at`, `started_at`, `ended_at`, `outcome`, `reason`), `jobs_truncated` (true only when
an ended order is left out) and `key` (`label`, `created_at`, `last_used_at`, `revoked_at`; null for a node that never held
one). Neither answers an order's args, an email or a key's hash.

**The admin feed**: the Synchroniser appends, on the reserved tenant `admin-001` of the change stream (never an account's id),
an admin copy of every order fact and node change across accounts, each with `account` and `node_id` and never `args`;
`NodeRegistered` (`node_id`, `node`, `owner`); `NodeStatusChanged` (`node_id`, `node`, `status`: `onboarding`, `onboarded`,
`open`, `closed` or `retired`) for the lifecycle; `PlatformSettingSet` (`name`, `value`, `set_by`) when an administrator
sets a platform setting; `AccountPriceSet` (`account`, `name`, `value`, `set_by`) when one overrides a price for an account or ends it; `AccountSettingSet` (the same) when one gives an account its own value of a platform setting or ends it; `AdminKeyIssued` (`admin`) when an administrator's agent is given its key and `AdminKeyRevoked` (`admin`) when it ends; `AdminRegistrationChanged` (`status`, `agent`, `event`, correlated by the administrator, never the registration's id or code) when an administrator's agent registration is approved, denied or claimed (spec#284); and `CashGranted` (`account`, `grant_id`, `amount`, `balance`, `reason`, `granted_by`) when one gives an account cash, which the account's own stream tells without `account` and `granted_by`; `CashBought` (`account`, `payment_ref`, `amount`, `currency`, `balance`, `kind`, `bought_by`), which the account's own stream tells with `customer_ref` and `invoice_ref` for `account`, `CashTakenBack` (`ref`, `payment_ref`, `amount`, `balance`, `reason`), `CashRestored` (`ref`, `amount`, `balance`, `reason`) and `CashDrawn` (`ref` the order, `kind`, `amount`, `currency`, `balance`, which can be below zero), the feed's with `account`; `FeedbackSubmitted` and `SupportReplyPosted` (`message_id`, `author`, never the words or who answered), which the account's own stream tells without `account`; `SupportReplyEmailed` and `SupportReplyEmailRejected` (`account`, `message_id`, `email`); `SupportThreadClosed` (`account`) when the account of someone waiting closes, which takes its thread off `list-open-support-threads`, on the feed alone. An administrator's session or agent key reads it on the lane's events
(`GET /api/best/tenants/platform-001/events/stream` and `/events`; the manifest advertises the capability): no account's
credential does, the platform's own included, and every account route refuses `admin-001` as a tenant. At most four streams
are open per administrator, session and agent together; a session's stream closes when its sign-in ends, and an
agent's when its key is revoked. A reading is never a fact on it: every node's readings come on the stream as telemetry,
`NodeReadings` (as `get-fleet-node` shows them, at most once a second a node), with no id and never in `/events`, beside the
menu (`Menu`, as on an account's stream) and the inputs being fetched (`InputsFetching`, as on the account's, naming no account),
and the platform's own new log lines (`PlatformLogs`, spec#281): what its services and nodes logged, each line as
`list-log-lines` answers it, as the log collector sends them to the log store. The collector publishes a copy to the
broker's direct exchange `windlet-platform-logs` (`PlatformLogsExchange`, routing key `otlp_logs`, OTLP JSON), which the API
declares and reads back through `IPlatformLogsFeed`. A stream with 8 of them waiting is told only `missed`, and reads
`list-log-lines` again. The admin Logs page follows them, with no timer.

| Kind | Name | Who sends it |
|---|---|---|
| query | `get-administrators` (who holds an admin key, its label and when, `self`; never the key nor its hash), `get-admin-registration` (`userCode=`) | the administrator's session, their agent's admin key |
| command | `revoke-admin-key` (the caller's own key; the AdminId is the credential's) | the administrator's session, their agent's admin key |
| query | `get-platform-settings` (every platform setting of the catalogue, `Services/Platform/PlatformSettings.cs`: its `category`, `value`, `default`, `unit`, `minimum`, `maximum`, `is_default`, and `set_by`, `set_by_self`, `set_at` once set; spec#148) | the administrator's session, their agent's admin key |
| command | `set-offers` (`Offers`, `Filters`, or both, each list whole: refused naming the problem when an id is reused, an offer names no device, a device name is on two offers or a filter accepts no offer; recorded as the platform settings `menu.offers` and `menu.filters`, spec#257; its 201's `answer.dropped` names, as `{offer, filter}`, each offer still on the menu that a filter it was in no longer accepts, with a `note`, and a 503 not confirmed yet names them in its words, spec#274) | the administrator's session, their agent's admin key |
| query | `get-offers`: the offers with their device names, the filters with the offers they accept and their price range, who set each list and when, and `unsold`, the device names the nodes the market can place on (open and up) report that no offer names; each offer's `cards` counts the same nodes | the administrator's session, their agent's admin key |
| command | `set-platform-setting` (`Name` a setting of the catalogue, `Value` a whole number in its unit within its bounds, a top-up's bound a whole cent that never crosses the other, else a 400 naming the field; recorded on Windlet.Accounting's platform stream and answered once `get-platform-settings` reads it; who set it is the command's sender, never a field: spec#149). A setting holds at once for every account but one that holds its own value (`set-account-setting`), with no deploy: the registry quota is what `get-registry` serves, and each size's `size.<name>.disk_bytes` (spec#241, category Sizes, 1 GiB to the menu's `max_disk_bytes`, menu.json's until set) is the disk it includes, laid over menu.json with the price amounts by `Menu.SetBy` for every reader of it: `get-menu`, placement and its counts, `run-job`'s default disk, its refusal and its extra-disk price, the fleet's and the host page's next-size stops and the streams' menu; an order taken keeps its disk | the administrator's session, their agent's admin key |
| query | `get-account-prices` (`account=`: each amount `set-account-price` can override, with its `global` value, the account's `override` or null, the `value` that holds, its bounds, and `set_by`, `set_by_self`, `set_at`; spec#201) | the administrator's session, their agent's admin key |
| command | `set-account-price` (`TenantId`, `Name` an amount of `PlatformSettings.AccountPrices`, `Value` a whole number in its unit within its bounds, or `default` to end the override; else a 400 naming the field. The fleet takes none: its amounts are the platform's settings. Recorded as `TenantSettingSetV1` on the account's stream by a name `set-setting` does not take, so the account neither sets nor reads it; answered once `get-account-prices` reads it; told as `AccountPriceSet` on the admin feed; spec#201) | the administrator's session, their agent's admin key |
| query | `get-account-settings` (`account=`: each platform setting `set-account-setting` can give one account its own value of, the registry quota first, with its `global` value, the account's `override` or null, the `value` that holds, its bounds, and `set_by`, `set_by_self`, `set_at`; spec#148 decision 8) | the administrator's session, their agent's admin key |
| command | `set-account-setting` (`TenantId`, `Name` a setting of `PlatformSettings.AccountOwn`, `Value` a whole number in its unit within its bounds, or `default` for the platform's again; else a 400 naming the field. Recorded as `TenantSettingSetV1` on the account's stream by a name `set-setting` does not take, as `set-account-price` records a price; answered once `get-account-settings` reads it; told as `AccountSettingSet` on the admin feed. `get-registry` serves the account's own `quota_bytes`, every other account the platform's; spec#148) | the administrator's session, their agent's admin key |
| command | `submit-support-reply` (`TenantId`, `ReplyId` your own UUID, `Message`: on the person's stream in Windlet.Accounting, the administrator its sender, answered once `get-account-support-thread` reads it; the same id and words answers as the first did, other words a 400 naming `ReplyId`; an account not open or a workspace's a 400 naming `TenantId`; emailed by the process manager, whatever comes of which it stands; spec#230) | the administrator's session, their agent's admin key, the platform's credential |
| query | `list-open-support-threads` (`limit=`: who waits, the longest first, `account`, `waiting_since`, `last_message_at`, `last_message`, `page`, `messages`, `unanswered`, and `waiting` in all), `get-account-support-thread` (`account=`, `limit=`: the conversation with `context`, `trail`, `answered_by`, `answered_by_self`, `email` sent, refused, closed or null), `list-feedbacks` (`account=`, `limit=`: every message, newest first). No email address on any of them | the administrator's session, their agent's admin key |
| command | `send-support-reply-email` (`TenantId`, `ReplyId`), with the query `list-unsent-support-replies` (`limit=`: posted in the last seven days, neither sent nor refused, on an account still open) | the platform's credential: the support email process manager, market-pm |
| command | `send-idle-node-email` (`TenantId`, `Node`, `Since`; spec#333): market-pm sends it for each idle stretch the market told, and again until Windlet.Accounting records what came of it, on the node's account's route; the edge routes it and Windlet.Accounting emails the account's people, a workspace's owner and admins or the person of a person's own account, recording each as `IdleNodeEmailedV1` or `IdleNodeEmailRejectedV1` | the platform's credential only (`x-scope: platform`) |
| command | `draw-cash` (`TenantId`, `Ref` the order, `Kind` `compute`, `Amount` whole millionths, `Currency`, `At` its end: `CashDrawnV1` on the account's Funding stream in Windlet.Accounting, once per `Ref`, open or closed, below zero if it must), with the query `list-undrawn-runs` (`limit=`: every account's orders billed more than nothing and not drawn, newest end first; an order its node ended after its start is billed nothing and never listed; spec#203) | the platform's credential: the funding process manager, funding-pm |
| command | `grant-cash` (`TenantId`, `GrantId` your own id, `Amount` whole millionths of the menu's currency, `Reason`, which the account reads: on the account's Funding stream in Windlet.Accounting, the administrator its sender, answered once `get-cash` and `get-cash-history` read it. The same `GrantId` and `Amount` again sends nothing, with another `Amount` a 400 naming `GrantId`; an account not open or the fleet's a 400 naming `TenantId`; spec#203) | the administrator's session, their agent's admin key, the platform's credential |
| query | `get-account-cash` (`account=`, with `from=`, `to=`, `after=`, `limit=` as `get-cash-history` takes them: what `get-cash` answers the account and its facts, each grant with `granted_by`, the administrator who gave it, and `granted_by_self`; a closed account read too, an unknown one or the fleet's a 400 naming `account`; spec#203) | the administrator's session, their agent's admin key |
| command | `refund-cash` (`TenantId`, `RefundId` your own id, `PaymentRef` the `payment_ref` on `CashBought`, `Amount` whole millionths before tax, left out for all that is left, `Reason`, which the account reads: Windlet.Accounting asks the provider on its own key, on an account open or closed; answered as sent, `CashTakenBack` says it worked. A payment the account did not buy with a 400 naming `PaymentRef`, more than is left a 400 naming `Amount`; spec#203) | the administrator's session, their agent's admin key, the platform's credential |
| command | `forget-apikey` (`User` = any administrator's Hanko user id or email: their admin key ends; refused, naming `User`, when they hold none) | the administrator's session, the platform's credential; never an agent |
| command | `approve-admin-registration`, `deny-admin-registration` (the approver is the credential, the code counted per administrator as a person's is) | the administrator's session only (`x-sender: person`) |
| query | `get-fleet` (every node, the fleet's and those registered on an account: its `node_id`, `owner`, account, status on the market, state, key held, hardware as last reported, its free disk, the `sizes` each device is sold as and the floors that stop the next, and its `orders` not ended), `get-fleet-node` (`node=` its id or its name, `account=` with a name of a node registered on an account; with its readings, its orders and `jobs`, `jobs_truncated` and `key`) | the administrator's session, their agent's admin key |
| events | `GET /events/stream` (SSE, `Last-Event-ID` resumes; `type`, `correlationId`, `source`), `GET /events` (the newest, filtered before the page is cut): the admin feed below | the administrator's session, their agent's admin key |
| command | `onboard-node` (`Name`, and `DiskFloorGiB`, `ImageBoundGiB` and `JobMemoryGiB` for a machine the node's defaults do not fit; answers the machine's startup script once, and `needs`: for each offer on the menu, the machine's disk and memory, the image bound and the link a node needs to take its orders with no `DiskBytes` past the offer's own, spec#272, and first, on an account's route, `own`: what any card of the account's own needs for `run-job`'s `Model`, whatever its model, spec#310), `open-node`, `close-node`, `retire-node` (`Node`, `TenantId` only for a node registered on an account) | the administrator's session, their agent's admin key; the same four on an account's route, spec#292 |

**The fleet** (spec#129): the platform's own nodes are onboarded on the reserved account `FleetTenantId` (`fleet-001`),
held by no person: no session or agent key opens its route, only its nodes' keys, and Accounting holds no account for it.
`onboard-node` mints a one-time token, sends only its hash and its expiry (`NodeOnboardingMinutes`, 60) to Windlet.Market,
and answers once a startup script holding the token: it writes `/etc/windlet-node/env` (`WINDLET_URL`,
`WINDLET_ACCOUNT`, `WINDLET_NODE`, `WINDLET_ONBOARDING_TOKEN`, `WINDLET_DATA`, what of `WINDLET_DISK_FLOOR` and `WINDLET_IMAGE_BOUND` the command names, and `WINDLET_JOB_MEMORY` as the command names it or as the machine's
`MemTotal` less `NodeOnboarding.ReservedGiB`, 8 GiB, since a fleet machine runs nothing but the node, spec#157), downloads Windlet.Node's signed installer
and runs it, which starts the node as its service (spec#156); the answer and the `onboard-a-node` workflow say what the
machine needs. Sent again while the node is onboarding, the new
token replaces the old. The machine makes its own key and claims the onboarding at
`POST /api/best/auth/node-onboarding` (`{account, node, token, key_hash}`, anonymous, per-address limited): the edge sends
`claim-onboarding` (platform scope, never on the allow-list) once the token is the node's, unspent and unexpired, and
answers once the key opens the node; the same token and hash again answer the same, anything else a 401 that names
nothing. A node of the fleet takes orders only once `open-node` opened it; `close-node` stops placement (the orders on it
run to their end), and `retire-node`, only for a node off the market (closed, or never opened) with no live order, ends its key or token for good, and its name
then registers nothing. A node
registered on an account is on the market until an administrator closes it (`TenantId` = its account). Recipes:
`onboard-a-node`, `take-a-node-off-the-market`.

The stream tells `JobQueued, JobPlaced, ImagePulling, ImagePulled, JobStarted, JobFinished, JobFailed, JobStopped`
under the order's correlation, with best-peer's data (`peer` is the node's name), `JobStopping` when the platform asks a
node to stop a job, `RunMetered { order, seconds, billed_seconds, cost, currency, cause }` when an order's end is metered (spec#201: `get-usage` and the bill read it; `cause: node`, its node lost or failing it after its start, bills nothing), `NodeStateChanged { node, state }` for the account's nodes, `NodeChanged { node, event }` when one of them changes but its state (registered, a key replaced or revoked, onboarding started, onboarded, opened, closed, retired, said idle or no longer idle, spec#333; never its key) or another account's order moves on it (placed, a node fact, a stop, an end, requeued off it; never the order nor its metering), on which `get-node` reads it again, `OrderChanged { order, event }` when an order changes with no fact of its own (its inputs resolved, its output's list grown), on which `get-order` reads it again, `RegistrationChanged { status, agent, event }` when an agent's registration is decided or its key taken (never its id nor its code), on which `get-account` lists the key it took by its label, `StorageChanged { event }` when an object is stored or deleted (never its key), on which `get-storage` reads it again, and `AccountChanged { event }` when the account itself changes (`event` names the change without its version, never its data), on which a page or an agent reads again what it moved: `get-account` for its billing identity or a key issued or revoked (its close or its forgetting ends its keys and the stream, and leaves nothing to read); `get-settings` and `get-registry` (its own registry quota) for `TenantSettingSet`; `get-model-keys` for a model provider key (spec#246); and `WorkspaceChanged { workspace, event }` when a workspace's people move (opened, an invitation made, answered, withdrawn, emailed or refused, a member joined, removed or gone, a hand-over, a close; never an email), told on the workspace's stream, on which `list-workspace-members` reads it again on the workspace's route, and on the own account's stream of each person it concerns and of the account an invitation is for, on which `list-workspaces` and `list-invitations` do on that account's route. The admin lane carries and offers none of these change events. The market's process manager places
an order on a node that holds a key, is up, is on the market (opened, or registered on an account and not closed) and has a free device meeting the size's floors (its device memory 3% short of the floor at most, which the driver keeps: a 32 GB card is a large one); the node advances it by the
facts it reports. An order no node takes in time ends with `JobFailed`; a node heard is brought up, and one silent past
the bound (while the telemetry is current) is lost and its orders that started end with `JobFailed`. An order its node fails before its
job starts, for the node's reason (the node lost, stopped or restarted, its engine, device, disk or link), is placed again
on another node, never the same one, as attempt 2 and then 3: the stream tells `JobQueued` again with the `attempt` and the
`reason`, `get-orders` lists the earlier `attempts` (why and when, never the node), and while an order waits for a node its `waits_for`, why, in `get-menu`'s words, on the nodes it has not tried (`not_offered`, `network`, `port`, `land`, `image`, then `short_of`'s reasons; spec#272) and `get-market-board` the `tried_nodes`
and `requeued_at`, from which its deadline counts. `get-orders` and `get-job-stats` say what a finished job exited with (`exit_code`). `get-orders`, `get-order` and `get-workloads` say what each order ran (`image`, never its args) and who placed it (`ordered_by`, a member's id that `list-workspace-members` names, `ordered_by_kind`, `ordered_by_key`, `ordered_by_key_label`), as the read model holds them (spec#369). `get-menu` gives each size the range of the
last speed tests of the nodes that are up and serve it (`download_bytes_per_second`, null when none measured one) the window an
order's image and inputs share (`input_seconds`) and, to a caller a door authenticated, the largest image the nodes it can be placed on pull now, rounded down to `market.menu_step_bytes` (`image_most_bytes`), and says a size is
offered when some keyed node on the market sells it and meets its floors, by the same rule (`Placement`), and how much
of its room is free (`free_share`): of the devices serving it on the nodes that are up, the share that could start it at
once, a card counted in every size it meets and its node's host memory and disk held to one more job each, and why a size
with none free has none (`short_of`, by `Placement.ShortOf`: reasons only, no node or figure). Signed in, it
also counts them (`devices`, `devices_free`) and says the most disk an order of the size can get now, rounded down to `market.menu_step_bytes` and
never past what the menu sells (`disk_most_bytes`), as each offer and filter does too, a filter by what its orders are placed by, its own floors on a card one of its offers names (`Menu.FloorsOf`); the public surface never does. `job_network`, `job_port` and `job_land` list the sizes, the offers and the filters a node giving each serves now with their disk free, as `short_of` counts disk (spec#267, spec#272). `get-nodes` and
`get-node` tell the node's owner, by device, the sizes it sells as and the next size up with every floor that stops it
and by how much (`sizes`), what the host space shows, and each size's node floors against the node's own figures (`floors`, spec#287).

A size's node floors (spec#287) are platform settings, `size.<size>.image_room_bytes` and `size.<size>.download_bytes_per_second`, by
default the image room of a size's own weights and the link that brings it in within the hour an order has to start (small 20 GiB
and 6 MB/s, medium 30 GiB and 9 MB/s, large 50 GiB and 15 MB/s, xlarge 80 GiB and 24 MB/s), 0 being none: the least image a node must pull (the lower of its image bound and the room on its
engine's disk, past its disk floor) and the least speed its link measured to the registry. A node under either is not offered at
the size, on get-menu, in the edge's placement and in market-pm's (the order carries them, `JobQueuedV10` and `V11`), checked on
every reading; a node that said none meets none, and while an order runs on a node its image room holds as it was. An offer or a
filter takes the floors of the size its device memory makes it (`Menu.SizeFor`). `get-menu` states each size's, offer's and filter's
(`image_room_floor_bytes`, `download_floor_bytes_per_second`), a node page's `next` names the one it misses (`image_room`,
`download`), and `onboard-node` refuses an `ImageBoundGiB` (25 GiB when left out) under every size's image room floor, a size with none selling to any bound, and its answer names the offers the bound it writes sells none of.

Every caller is held to a sliding window a minute long (`RateLimit`): an account's people and agents together
(`GlobalPermitLimit` 120, its writes `WritePermitLimit` 120), the platform's credential apart. A node talks every few
seconds (readings every 5, logs every 2 while a job writes, its facts, one long-lived stream, about 45 a minute), so each node key
counts on its own (`NodePermitLimit` 240) and never against its siblings or its account's people and agents, and an
account's nodes together count again (`AccountNodesPermitLimit` 2400); a refusal by either spends nothing of the other.
A node's two are token buckets given back one permit each window/limit (every quarter second for a node here), so a
refused node's 429 says in its `Retry-After` when its next permit comes (1 second here), well inside the 90 seconds of silence that mark a node
lost; every other refusal says the window. A 429's body says the same in words, and to pace what follows.

Nothing an account reads names a host, a node or a device. It may read the GPU model, which get-menu's offers name (spec#249); an
order names a size, an offer or a filter. An order by size's receipt names the size and its price; an order by an offer or a
filter's names what it asked for and the offers it accepts at their prices, and once placed the offer and model its card sells as at
that offer's price (spec#254), which `get-usage` bills it at and names on its job. The spend cap holds a queued one at its highest
accepted price and a placed one at its offer's. Each job of `get-usage` says in `held` what it still holds of the cap (the rest of its
deadline at its price while it runs), so a page moves what a running order costs from held to spent as it runs (spec#283). An order placed on a node of its own account's costs nothing however it was ordered (spec#293, `Views.ChargedPerSecond`): its receipt's price, `get-usage`'s cost, held and spent are 0 and its seconds still count, as the market meters it.

### Workspaces

A workspace (spec#200, Sudio's pattern) is an account of its own that several people work in: `create-workspace` on a person's
own route opens one, with a name alone, and they own it. Its route is `/api/best/tenants/{workspaceId}`, and everything on it is
the workspace's: its orders are on its bill, its images in its namespace, its data in its storage. It holds no key of its own: each
person opens it with their own session or their own agent's key, and what they do is recorded as theirs (`get-usage` names who
ordered). `get-usage` is also the team view (spec#294), from the orders that ran, never readings: `nodes`, each of the account's own
nodes with each card's run time in the window, whoever's job it was (another account's never named), and its `busy_share` of
`window_seconds`, read only for a window with a `from`; and `members`, who ran the account's jobs, by `member_id` and the email `list-workspace-members`
gives, a person on a page apart from their agent, and each agent key apart by its `key` and `key_label` (spec#311: the key door's claims name the key, the components record its id and label in the order's metadata, so a revoked key still reads by its label; an order taken before reads as an agent row with no key). What it cannot read is null, and the bill still answers. The doors read the person's Member document at every call, so someone removed is refused from their next call (401 for a
key, 403 for a session, as on any other account's route), their open stream ends at its next keepalive and the registry stops
giving them tokens. A workspace whose account reads closed opens for nobody, from when `close-workspace` is answered. With best-cli a person works there on their own connection: `best --tenant <workspaceId> query <connection> get-orders`.

Where a command may be sent is its schema's `x-workspace`, which the catalogue applies too, so nobody is offered what would be
refused: absent, on an own account and in any workspace; `personal`, on an own account only (keys, approving an agent, answering an
invitation); `workspace`, on a workspace by anyone in it (inviting, leaving); `owner`, on an own account or a workspace by its owner
(settings, nodes); `workspace-owner`, by its owner only (removing, handing over, closing). A schema's `x-permission` names the key that
opens it on a workspace instead (spec#292, Remundo's pattern): the keys and the roles that hold them, `owner`, `admin` and `member`, are
code (`Services/WorkspacePermissions.cs`), the owner sets a member's role with `set-member-role`, it holds from their next request and for
their agents' keys, `list-workspace-roles` is generated from the schemas, a refusal names the roles that hold the key, and a person's own
account holds every key. Anyone in a workspace holds `NodesBringOn`, which `onboard-node`, `open-node`, `close-node` and `retire-node` name:
a member sends the last three, and `onboard-node` again for a name still onboarding, only for a node they brought on (`brought_on_by`, the
Synchroniser's fold of the first onboard-node's sender), and the owner and admins, who also hold `NodesManage`, for any (spec#360). On an
account's route the node is that account's, the claim opens it, and `register-node` refuses a name that was onboarded. The edge writes who acted and every id from
the credential, whatever was sent, and refuses in words what Accounting would silently drop: at most 10 workspaces owned, 50 people,
50 invitations waiting, 20 invitations a day per person and workspace; an invitation is answered only by the account holding the
address it went to; a workspace does not close while an order of its is running. Each answers once what it changed reads so.

Windlet.ProcessManagers' invitation process manager reads `list-unsent-invitations` and sends `send-invitation-email`, and
Windlet.Accounting sends it through Mailgun and records what came of it, which `list-workspace-members` shows as `emailed`.

## The Console

The `>_` panel of the account pages: an assistant on the page, already signed in as the person, with the person's own model key
when they hold one (`set-model-provider-key`) and otherwise the platform's
(`POST api/console/tenants/{tenantId}/turns`, a person's session only, answered as server-sent events). Every tool call is an
ordinary BEST call on this host with their session, so the surface judges it as it judges them, and a command with an impact
waits for their Allow. The commands that hand out or take away credentials, and the recipes around them, stay out of its reach
(`NeverSent`, `NeverAsked`, `NotForThePage` in `WindletConsole`). Each person has the platform setting `console.turns_per_day`
turns a day, whichever key pays, counted in memory against the person and not the route; the model is the platform setting
`console.model`, both read per turn. An own key is decrypted per turn with `Console:EncryptionKey` (Windlet.Accounting's
`ENCRYPTION_KEY`) and lives only in that turn's client; the provider refusing it tells the person so, and one that cannot be read
falls back to the platform's with a sentence saying so. A host with no `Console:OpenAiApiKey` answers 503 to a person with no key
of their own: set it in the environment (`Console__OpenAiApiKey`) or in user secrets, never in a file. A turn sends the
conversation and what its tools read to the model's provider, with storing off.

## Run it

```bash
cd src
dotnet build Windlet.Api.slnx
dotnet test Windlet.Api.slnx
dotnet run --project Api        # http://localhost:5180 — GET /.well-known/best
```

The tests need nothing: they run the real pipeline over fakes of the components and what the Synchroniser folds of them
(`Tests/FakeAccounting.cs`, `Tests/FakeMarket.cs`, `Tests/FakeEventFeed.cs`, behind `ICommandBus`, `IAccountStore`,
`IMarketStore`, `IReadingsBus` and `IEventFeed`; `Tests/FakeTelemetry.cs` behind `ILogsBus`, `ILogsFeed`, `IKeyUseBus`, `IKeyUsesFeed` and `ITelemetryReader`), and the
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
deny-registration (the decision; approving at 10 agent keys is refused, saying to revoke one). The token endpoint mints ONE key for a registration and answers `authorization_pending`
past the bound: a later poll collects that same key once the account opens with it, so no second claim is ever sent. An
account that holds 10 keys by then is told in `access_denied`, saying to revoke one, and the registration stays approved. A
store that cannot be read is a 503 with a retry, never a verdict on a key.

The fake node, end to end (starts the API if none answers, registers a node on a dev account with the platform's dev
credential, orders as the account a large job that fails unplaced, since the node's jobs share 24 GiB of host memory, two
medium ones, which run on its two devices one after the other through the real entry point, and a small one, which
market-pm places on its 10 GiB MIG instance, the smallest device that fits):

```bash
pwsh scripts/fake-node.ps1
```

The local gate, the one CI runs: build, test, best-validate on the manifest and the tenant surface of the real pipeline a
test serves over the fake of Windlet.Accounting (`BestValidateTests`), ending in `GATE GREEN`:

```bash
pwsh scripts/gate.ps1        # or scripts/gate.sh
```

## How it is built and shipped

[`SDLC.md`](SDLC.md) is the lifecycle of the whole Windlet workspace, the eleven repositories together: every change on
`main`, proven on the local testbed ([`TESTBED.md`](TESTBED.md), `testbed/`, set up from a clone by
`testbed/setup-workspace.ps1`) and reviewed (`/windlet-review`) before the push, then deployed by `testbed/deploy-prod.sh`.
This repository's own rules are [`.github/instructions/general.instructions.md`](.github/instructions/general.instructions.md); [`CLAUDE.md`](CLAUDE.md) is the
assistant's reading of both.

**The account's storage** (spec#150). One platform credential, held by this host alone (`Storage:Endpoint`, `Storage:Bucket`,
`Storage:AccessKey`, `Storage:SecretKey`, from the environment, sealed in production, never a platform setting), over an S3 bucket behind
`IObjectStore` (`Services/Storage`: `S3ObjectStore` signs with SigV4 by hand, path-style by default, and presigns PUT, part and GET URLs; the
tests use `FakeObjectStore`). An account's objects are under `<account>/<key>`; a key is A-Z a-z 0-9 . _ - / only, at most 256 bytes and 32
segments, no empty, `.` or `..` segment, no leading or trailing `/`, and never under `orders/`, the platform's: an order's output is
`<account>/orders/<order>/output.tar.gz`. `request-upload` picks the shape from the declared bytes: one presigned PUT up to 1 GiB (5 GiB with
`Shape: single`), above that a multipart plan with `part_bytes = max(64 MiB, ceil(Bytes / 10,000))` and the first thousand part URLs (the rest
by `get-upload-parts`). An open upload is a record under `_uploads/open/<account>/` and its bytes go to `_uploads/stage/<upload>` in the bucket, outside every account's prefix, with the declared size signed into the URL; completing reads the staged size, re-checks the quota (open uploads count) and copies it into place, so a failed completion never destroys a stored object; `Storage:CreateBucket` (on in Development) makes the API create the bucket when it starts; completing reads the object's
size, which must be the declared `Bytes` or the object is deleted, and is idempotent (`ObjectStored` is recorded once per upload, with the bytes
a replaced key held). `UploadSweeper` aborts an upload left open `Storage:AbortAfterHours` (24). It also deletes a staged object older than `storage.url_seconds` plus five minutes that no open upload waits for, and an output upload only past `storage.output_seconds`. An account may have `storage.max_open_uploads` (100) uploads open; each reserves its declared bytes of the quota until completed, aborted or swept, a completed one counts through its fact alone, so two uploads completed in the same moment can pass the quota together, as "store, then block" accepts. The account's storage is listed and counted from
the facts (Accounting's `ObjectStored`, `ObjectDeleted`, the market's `OutputsStored`, `OutputForgotten`), never from the bucket: store, then
block: over `storage.quota_bytes` an account is refused uploads (`QUOTA_EXCEEDED`) and orders by name, and an output is always stored. The node's
output is begun, asked for part by part and completed through the API alone; the market records `OutputsStored` or `OutputFailed` on the
platform's credential, and a node never reports either. The settings `storage.quota_bytes`, `storage.url_seconds`, `storage.output_seconds`,
`storage.input_seconds`, `storage.max_open_uploads` and `jobs.landed_per_order` are in the catalogue. So is `market.own_nodes_only` (spec#290, the private fleet; 0 by default, 1 on windlet.io): while it holds, a node takes only orders of the account it is registered on, a person's or a workspace's. market-pm places by it, from `get-market-board`'s `settings.market_own_nodes_only` when it aligns, then folds each `PlatformSettingSetV1` of it from the event's own value. An account's `get-menu`, its stream's `Menu`, `short_of`, `job_port`, `job_network`, `job_land` and `waits_for` count only its own nodes (`Placement.Own`), and so does `run-job`'s image check. `market.menu_step_bytes` (spec#298; 5 GiB by default, 0 on windlet.io) is the step `get-menu`'s `disk_most_bytes` and `image_most_bytes` round down to and the stream's `Menu` moves by (`Menu.StepBytes`), so a renter reads no other account's order off a node's disk on the marketplace; 0 tells the exact figures. An account's `get-menu` also lists `own_models` (spec#291), the cards on its own nodes by the name they report, whatever the setting; `run-job`'s `Model` orders one, written as the reserved accepted offer `own` (`Placement.OwnOffer`) at no price and placed only on the account's own nodes (`Placement.For`, market-pm's `BoardOrder.ByOwnCard`), with the disk its `DiskBytes` names, which may be less than the default and is at most `max_disk_bytes`, or else the one `own_models` states and counts by (`Placement.OwnDisk`): `market.own_disk_bytes` (spec#308, 50 GiB by default), never a size's disk, which can be more than a freshly onboarded machine has free; each `own_models` entry says why none of its cards is free (`short_of`, as a size's) and the most disk an order may name now (`disk_most_bytes`), so a free card on a node short of that disk does not read as busy (spec#346); set above `max_disk_bytes`, an order that names no `DiskBytes` is refused naming the setting (`MarketCommands.OwnCardDefaultDisk`), never clamped. Its job holds `market.own_job_memory_bytes` (spec#312, 4 GiB by default, what a node gives a job whose order names none) of its node's job memory: the order records it as its `HostMemoryBytes`, the node gives it, and `own_models`, `waits_for` and market-pm count it as any order's, so a node whose job memory is taken waits instead of failing the job. When every node of the account with the card gives its jobs less than that, run-job refuses the order, naming the setting and set-node-setting's `job_memory_bytes`, instead of letting it wait out its deadline; onboard-node's note says so when its `JobMemoryGiB` is under it. The admin lane reads every node; the public surface's `get-menu` and its stream list nothing while it holds, no size, offer, filter or currency (spec#295). Every `get-menu` and stream `Menu` answers `charged` (spec#315): false while it holds, since every order then runs on its account's own nodes at no price (spec#293), so the descriptions, `run-job`'s warning and the pages tell no price; every price it lists is then 0 (spec#318), and an unread setting answers true. While it holds, the command catalogue and `run-job`'s schema serve its impact as `operations`, the job's alone, with a warning that says so and that best-cli with no terminal takes `--yes` (`RunJobImpact`); otherwise the schema file's `financial`. `get-market-board` carries the orders' `disk_bytes` and `placed_at`, each node's
`free_disk_bytes` (its readings' `FreeDiskBytes`) and `image_bound_bytes` (its readings' `ImageBoundBytes`), each order's `image_bytes`, the `outputs` still pending and the two storage windows, for market-pm. The recipe
`train-on-your-data` leads an agent through the loop. Closing an account is Windlet.Accounting's `close-account`, which this API does not
expose, so nothing calls `StorageCommands.DeleteAccountStorageAsync` yet: a close surface waits on the owner's decision.
