# The architecture: the flow, the kinds of component, and the events they write

Every design and every implementation in Windlet adheres to this document, and it wins over a spec, a precedent in the
code or a habit. A spec or an existing shortcut that conflicts with it is raised with the owner before anything is built.
It is DDD and CQRS: commands are decided by aggregates in processing components, results are read from read models, and
nothing else decides a command.

## The flow

1. **The API ingests.** A command is validated against its JSON schema and refused in words at the edge, then routed to
   its component's queue. The edge does none of its work.
2. **A processing component listens for COMMANDS.** It handles each one and raises domain events as the result.
3. **The Synchroniser listens for those events** and projects them into the read model.
4. **The API returns results** through queries over the read model, or on the stream when live updates are needed, both
   on the BEST surface. The command's own answer is an acknowledgement, not its result.
5. **A process manager listens for EVENTS.** It wakes up when one happens and decides to send commands for further
   processing, through the API, so they enter the flow at step 1.

A processing component and a process manager are mirror images, never one thing: commands in and events out; events in
and commands out.

**The edge's exceptions are named here, and none is a precedent for another.** Each appends nothing and each answers what
cannot wait for a read model. Anything else that looks like one of them follows the flow.

- A provider's hosted page: `start-top-up` saves the account's customer at the payment provider and asks it for a page's link,
  `open-payment-portal` asks it for the portal's, each answered in the 201 (`PaymentCommands`), the way DotQuant's API opens Checkout and its portal. Opening a
  page changes nothing on the platform: money moves only when the provider's signed notification comes back through the flow.
  Moving money (a refund) is a processing component's work, and so is every provider call not named here.
- A signed notification from a provider: the edge verifies its signature, reads from the provider which payment it is about when
  the notification does not say, brings it to the platform's terms (cash before tax) and sends commands to the component, and
  the fact is the component's event. It records nothing itself, and refuses what does not verify.
- Object storage (`StorageCommands`): the edge signs links and drives uploads and deletes, and what becomes a fact goes on to
  the component as a command. An account that names its own store (`storage.own_store`, Windlet.Ui#288) is the one case the edge
  signs nothing: the node writes the output, and each file its job lands, there, and reads the inputs named there, with a key only the team's machines hold (or, for `local:<node>:/<path>`, on that node's own disk, every order then held to that node), and the
  edge records where it is and what the node says it wrote (its size, SHA-256 and the output's listing), held to the order's disk,
  keeps one record per landed name (under `_landed/`) to hold the order's count and refuse a name twice without
  reading the team's store, and deletes nothing there.
- Signing in by a company's directory (`DirectorySignInController`, Windlet.Ui#41): a browser is waiting, so the edge asks Microsoft or
  Google who signed in, checks the signed token itself and answers a session it signed, which says which directory let the person in. It keeps
  nothing: the browser holds the sealed attempt, and what was learnt, a workspace's directory or someone admitted by it, goes to
  Windlet.Accounting as a command (`connect-directory`, `admit-member`) no caller can send, answered once it reads back. A workspace connected
  to a directory opens to that directory's sessions alone, and its `directory.admits` setting says whether anyone of the directory joins by signing in or only someone invited; an agent's key is not a session.
- A key shown once (`CommandAnswers`): held in memory until the 201 collects it, never read again.
- An order token (`issue-order-token`, `OrderTokenCommands`): the edge signs a short-lived token for one order's port, answered in the 201
  and kept nowhere, so a server calling a loaded model for a signed-in person never holds the account's key. It is checked by its
  signature alone (`get-gateway-route`), and ends with its expiry or the order.
- The Console (`ConsoleController`, `Services/Console`), the way Sudio's and DotQuant's API hosts run theirs: a turn calls the model and
  answers what it says as a stream, which cannot wait for a read model. It appends nothing of its own: every tool call is an ordinary
  BEST call on this host with the person's session, so what it changes goes through the flow, and only a person's session opens it.
  It keeps no conversation (the page sends it whole) and only a count of each person's turns today, in memory, lost on a restart.
  A person's own model key is the one secret it reads: encrypted by Windlet.Accounting, decrypted here for that turn's client alone.
- windlet.io's visitor statistics (`SiteAnalyticsQueries`, `Analytics.Google`): `get-site-analytics`, on the admin lane alone, reads
  Google Analytics' totals of visits to the site with a service account that may only read them, the way DotQuant's admin page reads
  its own. Visits are telemetry, never a platform fact: it appends nothing, reads no read model and keeps nothing, and a figure
  nobody on the platform made cannot come from a projection.

## The kinds of component

Every backend component of Windlet is exactly ONE of the kinds below, never two. These are the rules DotQuant and Sudio
run on (DotQuant's workspace rules, `DotQuant.ProcessManagers`, `Synion.ProcessManagers`, `Synion.Synchroniser`), held
here for the twelve Windlet repositories. Before a component takes on a new job, name its kind and check the job belongs
to it; if it does not, the job is another component's.

## Processing component (Windlet.Accounting, Windlet.Market, Windlet.Fleet, Windlet.Memorising)

A processing component owns the WORK.

- It consumes COMMANDS from its own queue (`sbq-windlet-<name>`), executes each one fully inside the aggregate's command
  handler, and appends domain events to KurrentDB under its own category (`Windlet<Name>-*`). An integration (a provider,
  a mailer) runs inside the handler, through a seam passed to it as a parameter, never stored on the aggregate.
- NO timers, NO polling loops, NO `BackgroundService` that decides *when* work happens. Something due on a clock (a node
  silent too long, an order past its deadline, a placement to try again) is a process manager's command to it.
- A command carries explicit parameters: the component never reads Elasticsearch or another component's read model to
  decide what to do. A redelivered command is a no-op, by deterministic ids and the aggregate's guards.
- It writes no read model: only the Synchroniser does.
- An aggregate exposes its id and its command handlers, nothing else. The Worker tells, it does not ask; tests assert on
  the events a command raised and on what the next command raises or refuses after replay, never on a field. What two
  aggregates share lives in `Domain/Services`, never as one aggregate's public member.
- Whatever a user or an agent can write is hostile until proven otherwise, and the aggregate treats it so even though the
  edge said no first: normalise, then bound; strip what has no business there; an id is a pattern, never a bare string.
  Never log the content.
- A provider answers one of three ways, and the handler treats each differently: accepted is the fact; refused for good is
  a failure event if a client waits on it; transient appends nothing, so the command can come again.
- One consumer family per queue. Queues absorb outages: a component that is down delays its work and loses nothing.
  A host fault (the host cannot run its own code, its store does not answer) never dead-letters a message: the message
  stays unacknowledged, the consumer takes no further delivery so none overtakes it, and the host stops. The dead-letter
  queue is for a message at fault, and it is never replayed.
- A failure event earns its place: raise one only when a client needs the error (a person, an agent waiting on the
  outcome) or when the exact command must stay replayable. A command a process manager sends again while it is still due
  needs neither: log it, acknowledge it, and the process manager's retry is the retry. Operational noise is never domain
  history.

## Process manager (market-pm, Windlet.ProcessManagers)

A process manager owns WHEN. It reacts to EVENTS, to the readings, and to TIME, and its ONLY output is COMMANDS. It never
polls.

- It sends commands through the platform API, the platform's own credential on `/api/best/tenants/{tenant}/commands`
  (`X-Api-Key`), each command on the API's allow-list (`BestToolPolicy`). Never to a queue, a store or an index
  directly, never to a provider.
- Its process state is folded from what it reacts to: a LIVE KurrentDB subscription from the end, filtered on the server
  to the streams it reacts to, with no checkpoint (a handler table keyed by event type; everything else ignored), and,
  where it decides on a node's silence, a queue of its own on the edge's readings exchange, deleted with its connection
  (readings are transient: one sent while it was not there is gone, the node's next says the same).
- It reads the API's queries only to align: once its store subscription is confirmed (on start, after a drop), with what
  arrived since the confirmation folded onto it, and once more a little later in place of the first, the same folded onto
  it, for what the read model had not caught up with, so nothing that happened while it was down or not subscribed is
  lost. It decides nothing until aligned after that confirmation. A readings queue that drops reads nothing: it breaks the
  trust in a node's silence until the queue is live again for the whole bound. Every fold is a set, never a toggle, so an
  event the alignment already showed never resets or doubles what is supervised.
- TIME is a timer to the first moment a bound passes with nothing in between (a silence, a wait, a deadline, a grace),
  never an interval.
- A decision on a node's silence counts only while the readings are trusted: the edge's pulse on the readings exchange
  fresh, its own queue live and its state aligned, for the whole bound. An outage of the edge or of the queue never loses a node.
- It is idempotent: every command it sends has an id made from what it is for, so a second send never makes a second
  order, placement or stop. A dispatch never holds the process manager's loop: it is sent in the background, one order's or
  node's in turn, and its answer comes back as an input. One that fails is logged and counted, and tried again once its
  retry window passes, doubled after each failure in a row up to an hour. There is no dead-letter path.
- Every step names who it is for: the sender of the event that started the flow, read off its metadata; a step nobody
  started names the process manager itself (`system:<name>`), never nothing.
- Count the events a loop CAN append before writing the loop, and bound them at the sender and at the aggregate: a command
  that records nothing is still a command. Whenever absence from a list triggers a command, the list is all-or-nothing:
  a damaged or partial answer is a failed read and sends nothing. What may never arrive is asked for a bounded number of times.
- Its decisions live in pure classes (the process state and its folds, the handler table, the alignment's load, the
  due times), unit-tested with the clock passed in, and the API client is tested against a fake wire. The subscriptions
  and the timer only move bytes between them; the whole loop is proven on the testbed.
- It is its own host: a generic host with no web server, on the runtime image. A schedule is a CronJob that runs, sends and
  exits; something due every few seconds is one resident `BackgroundService` in a Deployment. Its packages are the command
  envelope, hosting and HTTP resilience, `KurrentDB.Client` when it subscribes and `RabbitMQ.Client` when it consumes
  the readings: no Evento, no Elasticsearch, never a store, queue or index written to. It refuses to start without its
  settings, and it ships dark (a `DispatchEnabled` switch, off until cut over).

## Projector (Windlet.Synchroniser)

The projector owns the read model.

- It subscribes to the store's events (`$all`, the `Windlet` prefix) and folds them into ONE flat document class in ONE
  index. It is the only writer of the read model.
- It sends no command, keeps no process state, and consumes nothing but the store's events. Commands come from clients:
  a person, an agent, a node, or a process manager.
- Whatever a projection needs must be ON THE EVENT. A fact the event lacks is a new version of that event, learnt here before
  the component ships it, never a lookup into another read model. It never creates a document for an unknown parent: a phantom
  document is worse than a gap.
- Every fold that changes a document tells its account; a handler stays silent only with the reason written in a comment.
  "The page re-reads on open" is not a reason.
- It tells the change on the change stream once the document has landed (and is searchable, where the page reads by a
  search): the pages open now re-read, and a page opened later reads the index. The pages listen on that stream, which tells a change to the account itself as `AccountChanged`, to one of its nodes as `NodeChanged`, to a workspace's people as `WorkspaceChanged`, to an order with no fact of its own as `OrderChanged`, to a registration as `RegistrationChanged` and to its storage as `StorageChanged` and to a workspace's memories as `MemoryChanged` (their names, never their data), beside the market's facts.
  What it tells on the change stream is a log: like every
  subscriber, the stream resumes from its own checkpoint, so what it tells after a restart starts where telling stopped,
  never "live only".

## Telemetry (Windlet.Telemetry)

Telemetry keeps what is no fact: a node's readings, what its jobs write, and when an agent key was used.

- It consumes its own queue, bound to the edge's readings exchange and bounded (the oldest dropped first), and keeps each
  node's latest in its own index. It appends no event, sends no command, and never writes the Synchroniser's index.
- It keeps a job's output the same way, from a queue of its own on the edge's logs exchange, each piece once by its order
  and number, for a bounded time; its training lines again apart, for far longer, so a run's training outlives its logs; and each device's readings as a history kept for a bounded time. Both live on a store of
  telemetry's own, apart from the read models'.
- It writes a pulse on an interval: when it last ran, and whether it had read every reading by then, served with the
  readings it keeps.
- The edge joins the readings into what it serves; a process manager reads them through the edge's queries to align, and
  live on a queue of its own on the readings exchange.

## The edge (Windlet.Api)

The edge validates and refuses in words, routes each command to its component's queue, serves queries from the read
model and the account's events from the change stream. It says no first: every rule a schema can hold is in the schema, so a
bad payload is a 400 before it touches a queue, and what a caller must not supply (who acted, an amount it derives) the edge
overwrites. It does nothing else with a command but the exceptions named under "The flow". It publishes the nodes' readings on the readings exchange, their jobs' output on the logs exchange, an agent key's use on the key uses exchange, at most once for a key in a minute and never in a request's way, and its
own pulse there on an interval (`EdgePulse`, typed apart from a reading), so whoever consumes the exchange knows a silence
there is the nodes' and not the edge's. It keeps none of the components' state in its memory: what it
serves comes from the read model, and what it holds is its own bookkeeping, lost on a restart: a key shown once until its
answer is collected, the device codes polled and redeemed, refusals counted, the streams open.

## Relay (Windlet.Gateway)

The relay carries a renter's traffic to the port of their running job, down the outbound connection the job's node keeps
open, and owns nothing else. It is what a running job's traffic goes through because the edge may not: the edge does nothing
with a command but route it, and BEST allows no resource-style route.

- It holds no aggregate, consumes no command or queue, appends no event, sends no command and writes no read model.
- It reads the API's queries, with the platform's credential, to know whether a key may reach an order and which node runs
  it. It fails shut: a query that does not answer lets nothing through, a yes is remembered only for a stated bound, and a
  no is never remembered.
- A key reaches the API only as its hash; an order token, which is checked by its signature, reaches it whole in the
  `X-Order-Token` header, never in an address, and is logged nowhere, like a key. Nothing that identifies the caller reaches the job, and no address of a machine
  reaches the caller.
- What it counts, the bytes each order carried, is telemetry. Whether an order is listening is the node's fact, on the
  order's stream.

## The image contract (Windlet.Ui#219)

An order's image is no component of ours: its author builds and pins it, and the platform drives it through a contract
alone, never through what one image happens to do. The contract is versioned and written as JSON Schemas
(2020-12) under `src/Api/Contract/<version>/`, served by `get-contract`; the platform's features read only it.

- **What the platform gives an image.** The files an order names in `Inputs` under `/input/`; an earlier order's stored output,
  named `orders/<id>/`, unpacked under `/input/orders/<id>/`; `/output`, stored when the order ends; for an order with a
  `Port`, that port reached through the relay with a token the gateway checks.
- **Training (1.0).** A line of standard output that is `windlet-training/1 ` and one JSON object
  (`training-line.schema.json`) is charted live and read back by `get-job-logs`, and by `get-job-training` long after the logs are let go: Telemetry keeps those lines apart, for far longer (Windlet.Ui#246). A template that can continue from an earlier
  run declares `resume`: args added after its own, with `{dir}` once, filled with `/input/orders/<id>`, and
  `resume_file`, the file an earlier output must hold to be continued, which `get-storage`'s `files_named` finds; each template that resumes names a file of its own, since a page offers the runs to continue by that name alone. A template says what its lines measure in `measures`: each name with a title, a sentence and which way is better, so a page or an agent reads a run in the template's words, never by knowing the template.
- **Serving (1.0).** A server answers `POST /v1/chat/completions` on its port (`chat-request.schema.json`,
  `chat-response.schema.json`). An image of another shape conforms on its own side, never by a second shape in the platform.
- **The catalogue is the adapter.** `stacks.json` maps each capability onto an image's own flags (`{file}`, `{dir}`), and every
  template and server names the version it meets; `OrderTemplate.Fault` and `ServerTemplate.Fault` name an entry that names
  none, or declares a capability without what it needs (`resume` without `resume_file`, or the reverse), and the catalogue is refused at load while one does.

A candidate image is held to the contract on a card before its digest is committed in `stacks.json`: with the digest put in the checkout's `stacks.json`, `testbed/e2e-image-contract.py` runs it in the box a node gives an order and checks its training lines, its resume and its chat answers against the schemas its entry names (TESTBED.md).

A change that breaks what an image could rely on is a new version beside the old, never an edit of one an entry names. A
feature that knows a template or a server by its name, or speaks a shape the contract does not hold, is a sign of the tangle.

## What a person or an agent sees change, they see live

Anything a person or an agent follows while it changes (an order's facts, the account's own cards free, a node's readings, a job's output,
how fast a pull goes and how long it has left) reaches them pushed on the BEST events capability's stream
(`GET /events/stream`, server-sent), never by a page or an agent reading a query again on a timer. A query answers what
stands when it is read; the stream tells each change after it. Facts go with their place in the stream as their id;
telemetry goes beside them with no id, never kept in the log, so a reconnect resumes from the facts and gets the telemetry
again as it comes. The edge reads the telemetry back from the broker (each host its own queue on the exchange) and tells
each stream what it may see: each account's own menu to that account (the public surface has no stream, Windlet.Ui#234), every node's
readings to the admin lane, and to an account alone
the device each of its started orders runs on, naming the order and never the node, the host or the device (Windlet.Ui#159); and to a person's own streams, on their account's route or a workspace's, their workspaces with the work going on in each, as `list-workspaces` answers them, each time it changes (`Workspaces`, Windlet.Ui#240). A feature that shows a
number that moves (a rate, a remaining time, a share done) names, before it is built, the telemetry that carries it and the
stream that tells it. A timer that reads a query again in a page is a sign of the tangle.

## Events: one aggregate, one stream, only real changes

- An aggregate is one stream. A change to a part of it is one event on that stream about that part.
- An event records a FACT a later decision reads: a node registered, its key replaced or revoked, a node up or lost, an
  order queued, placed, started, ended. A check or a report that finds nothing changed appends nothing.
- Telemetry is never an event: a node's readings, heartbeats, progress and logs go live over the broker to whoever shows
  them (an agent, a page), or to a log store through a consumer of their own. Never onto an aggregate's stream.
- Before building a command, write down the events it appends and to which stream; afterwards, count them on the testbed.
- Events are immutable, named in the past tense with a version (`...V1`); what is on a stream constrains every replay
  forever, so a new shape is a new version, never a change.

Why: the store is shared with Sudio and DotQuant, and every subscriber reads every event. An event that records no fact
costs disk, index memory and CPU on every subscription, until the store is slow.

## Signs of the tangle

A timer in a processing component. A page or an agent reading a query again on a timer. A provider SDK, a poll, or a store or queue written to, in a process manager. A projector that
sends a command or consumes anything but the store. An event for something that did not change. A command's work in the
edge, or a provider called from it beyond the exceptions named under "The flow". A result waited for on a broker reply instead of
read from a query or a stream. Stop when you see one: the job belongs to another kind of component.
