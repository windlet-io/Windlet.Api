using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Storage;

namespace Windlet.Services.Queries;

/// <summary>The account's reads: itself (Windlet.Accounting's, through the read seam), its orders and workloads, its usage, its nodes (Windlet.Market's, from the index). Every one partitioned by the route's tenant.</summary>
public static class AccountQueries
{
    internal const string OrderSchema = """
        {
          "type": "object",
          "required": ["job", "order", "cloud", "size", "phase", "attempt", "queued_at", "receipt"],
          "properties": {
            "job": { "type": ["string", "null"] },
            "order": { "type": "string" },
            "cloud": { "type": "string" },
            "size": { "type": ["string", "null"], "description": "The size an older order by size names; null on any other, which names asked" },
            "asked": { "type": ["string", "null"], "description": "The offer's or the filter's id an older order (by an offer or a filter) asked for, or own for an order by Model; null on an order by size" },
            "name": { "type": ["string", "null"], "description": "What it is for, in its sender's words, as run-job's Name gave it (Windlet.Ui#281). Null when it has none" },
            "image": { "type": ["string", "null"], "description": "The container image it runs, as run-job named it (Windlet.Ui#230). Null on an order that kept none" },
            "args": { "type": "array", "items": { "type": "string" }, "description": "The args run-job sent the image's command, in order, as the order keeps them (Windlet.Ui#261): what tells one order of an image from another, and what repeats or continues a run. Empty when the image's own CMD ran. Whoever reads the account's orders reads them (in a workspace, its members), so a secret never goes in Args" },
            "inputs": { "type": "array", "items": { "type": "string" }, "description": "What it reads at /input, as run-job's Inputs named them (Windlet.Ui#235): each a key of the account's storage, a prefix ending in / for every object under it, orders/<order id>/ for an earlier order's output, or store:<key> for a file in the account's own store (Windlet.Ui#288). get-storage lists the objects of a key or a prefix and get-object-url downloads one; an earlier order's output is read with get-job-output by that order's id, which names where it is when it is in the account's own store; a store: file is read with the team's own tools. Empty when it named none" },
            "ordered_by": { "type": ["string", "null"], "description": "Who sent the order: a person's own account id, as list-workspace-members names them; null for an order taken before senders were recorded" },
            "ordered_by_kind": { "type": ["string", "null"], "enum": ["person", "agent", null], "description": "person on a page, or their agent" },
            "ordered_by_key": { "type": ["string", "null"], "description": "Kind agent: the id of the agent key that sent it (Windlet.Ui#184); null for a person on a page, and for an order taken before keys were recorded" },
            "ordered_by_key_label": { "type": ["string", "null"], "description": "That key's label when it sent the order, kept once it is revoked; null for a key with no label, which get-account names by its id" },
            "phase": { "type": "string", "enum": ["queued", "pulling", "running", "ended"] },
            "attempt": { "type": "integer", "description": "1, or 2 and 3 once a node failed it before its job started (it stopped, restarted or was lost, or its engine, device, disk or link let it down) and the market placed it again on another node; never on the same node twice. Queued with an attempt above 1, it waits only for a node it has not tried, for the platform's market.queue_wait_seconds counted again from when it was queued again (gives_up_at), then ends at no charge. With one node on the market that may be the whole wait: stop-job ends it now, at no charge, to order it again" },
            "attempts": { "type": "array", "description": "The attempts before this one, oldest first: why each ended and when. Nothing of them was billed.", "items": { "type": "object", "properties": { "attempt": { "type": "integer" }, "reason": { "type": "string" }, "ended_at": { "type": "string", "format": "date-time" } } } },
            "queued_at": { "type": "string", "format": "date-time" },
            "host_memory_bytes": { "type": ["integer", "null"], "description": "The host memory its job holds at most, device memory apart, of its node's job memory: what run-job's JobMemoryBytes named, or else the platform's market.own_job_memory_bytes when it was taken (windlet-io/Windlet.Ui#42). A job that passes it ends with JobFailed saying out of host memory: order it again naming more. Null on an order that kept none" },
            "started_at": { "type": ["string", "null"], "format": "date-time" },
            "ended_at": { "type": ["string", "null"], "format": "date-time" },
            "outcome": { "type": ["string", "null"], "enum": ["finished", "failed", "stopped", "lost", null] },
            "reason": { "type": ["string", "null"] },
            "waits_for": { "type": ["array", "null"], "items": { "type": "string", "enum": ["not_offered", "network", "port", "land", "image", "booked", "owner", "disk", "draining", "contract", "down"] }, "description": "While it waits for a node (queued and not placed), what it waits for, in get-menu's words, from the floors it was queued with, on its own account's nodes it has not already tried: not_offered, no such node on the market serves them; network, port, land or image, no node that serves them gives the network, port or landing it asked for or pulls its image; disk, none of those that are up has its disk free (a node that is not up counts as down); else short_of's reasons why they have no free card (booked, owner, draining, contract, down). Empty when a card could take it now, which happens within moments. Null once it is placed or ended, and on get-job-stats, which does not tell it. It waits until gives_up_at and then ends unplaced at no charge" },
            "gives_up_at": { "type": ["string", "null"], "format": "date-time", "description": "While it waits for a node, when it stops waiting and ends unplaced, failed no-node-in-time: the platform's market.queue_wait_seconds after it was queued, or queued again (Windlet.Ui#278). Its deadline_seconds bounds the run only, from when it starts. Null once it is placed or ended, and on get-job-stats, which does not tell it" },
            "deadline_seconds": { "type": ["integer", "null"] },
            "land": { "type": "boolean", "description": "Whether what the order's job moves into /land reaches the account's storage as it runs" },
            "exit_code": { "type": ["integer", "null"], "description": "What its job exited with, once it finished: 0 is the job's own success, and any other number is the job's own failure, though outcome still says finished and it is billed as run (get-job-logs says why). Null for an order that did not finish, whose reason says why" },
            "billed": { "type": ["object", "null"], "description": "What its end was billed, once the platform metered it (RunMetered on the stream says the same): null until it ends", "properties": {
              "seconds": { "type": "integer", "description": "The seconds billed" },
              "cost": { "type": "number", "description": "In its receipt's currency" },
              "cause": { "type": "string", "enum": ["job", "client", "node"], "description": "What ended it: job (finished or failed on its own), client (stopped, or past its deadline), node (its node lost or failed it after the start: billed nothing)" } } },
            "output_expires_at": { "type": ["string", "null"], "format": "date-time", "description": "When its stored output expires and the platform deletes it (Windlet.Ui#248), by its own value, else the account's or the platform's storage.keep_days; null when it is kept until deleted or none is stored. get-job-output says whose value decides; set-expiry changes it" },
            "output_store": { "type": ["object", "null"], "description": "For a stored output its node wrote to the account's own store (storage.own_store, Windlet.Ui#288): url, the store, key, where the archive is in it, bytes and sha256, as the node reported them. The platform cannot read it there and deletes nothing there; null for an output in the platform's storage, or none", "properties": { "url": { "type": "string" }, "key": { "type": "string" }, "bytes": { "type": ["integer", "null"] }, "sha256": { "type": ["string", "null"] } } },
            "results_set_at": { "type": ["string", "null"], "format": "date-time", "description": "When results were last set on it with set-order-results (Windlet.Ui#271), null when none are; get-order-results reads them, and a change is told as OrderChanged" },
            "results_bytes": { "type": ["integer", "null"], "description": "The size of the results set on it, counted in the account's storage; null when none are. set-order-results with an empty Markdown frees them" },
            "landed_count": { "type": "integer", "description": "How many files of /land are stored, as objects under landed/<order>/" },
            "landed_bytes": { "type": "integer", "description": "Their bytes" },
            "landed_store": { "type": ["object", "null"], "description": "For files of /land its node wrote to the account's own store (storage.own_store, Windlet.Ui#288): url, the store, and prefix, where they are in it, each under its name. The platform cannot read them there and keeps nothing of them on the account's storage." },
            "network": { "type": "string", "enum": ["none", "sites"], "description": "What the order asked to reach: none, or the sites get-menu's job_network lists" },
            "port": { "type": ["integer", "null"], "description": "The one port the order's job answers on; null for none" },
            "endpoint": { "type": ["string", "null"], "description": "The address the order's port answers at, once its job first answered and until the order ends, with the account's key on every request (X-Api-Key or Authorization: Bearer); null otherwise" },
            "node": { "type": ["string", "null"], "description": "The account's own node it was placed on, by its name as get-nodes gives it (Windlet.Ui#233); null until it is placed, and on an older order (by size, an offer or a filter) placed on another account's node" },
            "device": { "type": ["string", "null"], "description": "The card of that node it was placed on, by the device id get-nodes gives it; null whenever node is" },
            "receipt": { "type": ["object", "null"], "description": "Every price here is 0 for an order placed on a node of the account's own, however it was ordered (Windlet.Ui#173). An order by one of the account's own cards (run-job's Model): asked and offer own, the card's model, price 0. An older order (by size, an offer or a filter) reads as it was taken: by size, its size and price; by an offer or a filter, what it asked, the offers it accepted at their prices and, once placed, the offer and model it ran as", "properties": { "size": { "type": "string" }, "asked": { "type": "string" }, "accepted": { "type": "array", "items": { "type": "object", "properties": { "offer": { "type": "string" }, "model": { "type": ["string", "null"] }, "price_per_second": { "type": "number" } } } }, "offer": { "type": ["string", "null"], "description": "The accepted offer the order was placed as (Windlet.Ui#142); null until it is placed" }, "model": { "type": ["string", "null"], "description": "That offer's model" }, "price_per_second": { "type": "number", "description": "0 for an order by one of the account's own cards; an older order (by size, an offer or a filter) carries its size's or offer's price, unless it is placed on a node of its own account's (0)" }, "currency": { "type": "string" }, "disk_bytes": { "type": ["integer", "null"], "description": "The order's disk: what DiskBytes asked for, else the platform's market.own_disk_bytes; an older order by a size, an offer or a filter carries the disk it was taken with" } } }
          }
        }
        """;

    private const string DeviceSchema = """
        {
          "type": "object",
          "description": "windlet-node's get-hardware-state device, as the node reported it, with its availability",
          "properties": {
            "id": { "type": "string" }, "vendor": { "type": "string" }, "name": { "type": "string" },
            "memory": { "type": "object", "properties": { "total_bytes": { "type": "integer" }, "free_bytes": { "type": "integer" } } },
            "compute": { "type": "array", "items": { "type": "object", "properties": { "api": { "type": "string" }, "version": { "type": "string" } } } },
            "temperature_c": { "type": ["number", "null"] }, "power_w": { "type": ["number", "null"] }, "utilisation_pct": { "type": ["number", "null"] },
            "slicing": { "type": "string" }, "isolation": { "type": "string" },
            "energy_j": { "type": ["number", "null"], "description": "The energy the card has used, in joules, as its driver counts it since it started and the node last read it" },
            "availability": { "type": "object", "properties": { "state": { "type": "string", "enum": ["free", "busy"] }, "until": { "type": "string" }, "reason": { "type": "string" } } }
          }
        }
        """;

    private static string NodeSchema => $$"""
        {
          "type": "object",
          "required": ["name", "state", "status", "registered_at", "devices"],
          "properties": {
            "name": { "type": "string" },
            "correlation_id": { "type": "string", "description": "What the event stream's facts and telemetry about this node carry: events/stream?correlationId= with it, or best events with --correlation-id and --follow, follows this one node: NodeStateChanged, NodeChanged and its NodeReadings." },
            "state": { "type": "string", "enum": ["registered", "up", "lost"] },
            "status": { "type": "string", "enum": ["onboarding", "onboarded", "open", "closed", "retired"], "description": "Where the node is on the market: open (orders are placed on it), closed (none are until it is opened again) or retired (never again, its key revoked; its state stays as it was last found). On an account the owner opens, closes and retires its own node (open-node, close-node, retire-node); on a workspace its owner, an admin or their agent's key any node, and a member or their agent's key the nodes they brought on (brought_on_by); an administrator does the fleet's." },
            "driver": { "type": ["string", "null"] },
            "build": { "type": ["string", "null"], "description": "The commit the node was built from, its full sha: which build of the node the readings came from. Null: the node did not say (one built before it did)." },
            "wanted_build": { "type": ["string", "null"], "description": "The released build the platform wants the node on, its full sha, told live with its readings: another than build means the node is behind, and upgrades itself once idle when the account's node upgrades are automatic, or else when its owner runs the install command again. Null: none is known, or the node was never heard." },
            "registered_at": { "type": "string", "format": "date-time" },
            "brought_on_by": { "type": ["string", "null"], "description": "The account id of the person whose session or agent brought the node on with onboard-node: on a workspace, list-workspace-members' member_id. A member opens, closes and retires only the nodes they brought on; the owner and admins any. Null for a node registered by its operator, brought on by an administrator, or brought on before it was kept." },
            "observed_at": { "type": ["string", "null"], "format": "date-time" },
            "idle_since": { "type": ["string", "null"], "format": "date-time", "description": "Since when the node has been idle: open and up with no order placed on it for longer than the platform allows (market.idle_node_seconds, Windlet.Ui#204). Null while it is not. A machine rented from a provider is charged by that provider all this time: give it back by io.windlet.workflows.rent-a-machine-on-your-cloud's last steps, or close the node. NodeChanged tells its start (event NodeIdled). It ends when an order is placed on the node (NodeChanged, event NodeIdleEnded), when it is closed or retired (NodeChanged, NodeClosed or NodeRetired) or when it is lost (NodeStateChanged)." },
            "devices": { "type": "array", "items": {{DeviceSchema}} },
            "host_memory_bytes": { "type": ["integer", "null"], "description": "The host memory the node's jobs share, as its latest readings said; each job of an order by one of the account's cards holds of it what run-job's JobMemoryBytes named, or else the platform's market.own_job_memory_bytes (get-order's host_memory_bytes). Null: they said none, and it takes no such order (a build from before it said, which the platform holds: see held)." },
            "job_port": { "type": "boolean", "description": "Whether the node offers an order a port, as its latest readings said, which it says while it holds its tunnel to the gateway (its job_network setting, on a platform that serves ports): an order with Port goes only to a node that does" },
            "job_land": { "type": "boolean", "description": "Whether the node takes what a job moves into /land as it runs, as its latest readings said" },
            "job_network": { "type": "boolean", "description": "Whether the node offers an order a network, as its latest readings said (its job_network setting, on an engine that holds it closed): an order with Network sites goes only to a node that does, and its downloads leave through the node's connection" },
            "draining": { "type": "boolean", "description": "Whether the node is draining to upgrade itself, as its latest readings said (Windlet.Ui#34): no new order is placed on it while it is, and the ones it runs run to their end. False while it takes orders." },
            "contract": { "type": ["integer", "null"], "description": "The node's contract its latest readings spoke (Windlet.Ui#34): the platform serves the current one and the one before. Null before its first readings." },
            "held": { "type": ["string", "null"], "description": "Why no order is placed on the node, in words to act on: its build is older than the platform serves, and running the install command again on its host upgrades it. Null while it is served." },
            "failed_build": { "type": ["string", "null"], "description": "The last build the node's installer put back because it did not come up with its readings accepted (Windlet.Ui#34); the node never upgrades itself to it again, though the install command run by hand does not ask, and it stays named once the node has moved on to a later build. Null: none." },
            "settings_said": { "type": ["object", "null"], "description": "What the node runs on of the settings set-node-setting changes, by name, told live with its readings: values, pinned, refused and waiting, as get-node-settings reads them with their meaning. Null: its build takes none." },
            "image_bound_bytes": { "type": ["integer", "null"], "description": "The largest image the node pulls, its image_bound_bytes setting, as its latest readings said; null: it said none" },
            "image_room_bytes": { "type": ["integer", "null"], "description": "The room for images on the disk its container engine pulls to, past its disk_floor_bytes setting, as its latest readings said; null: the engine did not say. While an order runs on it, that order's image is not in it" },
            "free_disk_bytes": { "type": ["integer", "null"], "description": "The free disk its orders' disks are made on, as its latest readings said, before what the orders placed on it hold; null: the node did not say. An order's disk (run-job's DiskBytes, or own_models' disk_bytes) waits, saying disk, while no node has it free" },
            "download_bytes_per_second": { "type": ["integer", "null"], "description": "The speed its link measured to the platform's registry when it started, as an older build measured it; null: no current node measures it" },
            "download_measured_at": { "type": ["string", "null"], "format": "date-time" }
          }
        }
        """;

    private static string WorkloadSchema => $$"""
        {
          "type": "object",
          "required": ["job", "order", "cloud", "size", "phase", "node", "holder"],
          "properties": {
            "job": { "type": ["string", "null"] }, "order": { "type": "string" }, "cloud": { "type": "string" }, "size": { "type": ["string", "null"], "description": "The size an older order by size was ordered by; null on any other" },
            "asked": { "type": ["string", "null"], "description": "own for an order by one of the account's own cards; the offer or filter an older order (by an offer or a filter) asked for; null for one taken by size" },
            "phase": { "type": "string" }, "attempt": { "type": "integer" },
            "queued_at": { "type": "string" }, "started_at": { "type": ["string", "null"] }, "ended_at": { "type": ["string", "null"] },
            "outcome": { "type": ["string", "null"] }, "reason": { "type": ["string", "null"] }, "deadline_seconds": { "type": ["integer", "null"] },
            "receipt": { "type": ["object", "null"] },
            "node": { "type": ["string", "null"] }, "device": { "type": ["string", "null"] },
            "image": { "type": ["string", "null"], "description": "The container image this account's own order runs, as run-job named it. Null on another account's, and on an order that kept none" },
            "args": { "type": ["array", "null"], "items": { "type": "string" }, "description": "The args this account's own order was sent, as get-orders says them (Windlet.Ui#261); empty when the image's own CMD ran. Null on another account's" },
            "output_state": { "type": ["string", "null"], "description": "What became of this account's own order's /output, as get-orders says it (none, pending, stored, failed, forgotten); a stored one is read with get-job-output. Null on another account's" },
            "holder": { "type": ["string", "null"], "description": "self for this account's own order; an opaque handle for another account's" }
          }
        }
        """;

    private static QueryResult Unreadable() => QueryResult.Unavailable("UNAVAILABLE", "The orders and nodes could not be read; try again in a moment.");

    /// <summary>An agent key's last use is telemetry too: not read in its time, it is not known, and the account still answers. Null then.</summary>
    private static async Task<IReadOnlyDictionary<string, DateTime>?> KeyUsesOf(ITelemetryReader telemetry, Account account, AppSettings settings)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, settings.KeyUsesReadSeconds)));
        try
        {
            var (read, uses) = await telemetry.TryGetKeyUsesAsync(account.Id, account.AgentKeys.Select(k => Account.UseIdOf(k.Hash)).ToList(), bound.Token)
                .WaitAsync(bound.Token);
            return read ? uses : null;
        }
        catch (OperationCanceledException) { return null; }
    }

    /// <summary>The most live orders of an account get-workloads lists, the newest: those whose waits its stream tells too.</summary>
    internal const int MostWorkloads = 500;

    /// <summary>
    /// What each queued order waits for (Windlet.Ui#153, <see cref="Placement.WaitsFor"/>), by its id; the market read only when one is queued.
    /// Null when the market could not be read.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> WaitsAsync(IMarketStore market, IReadOnlyList<Order> orders)
    {
        var queued = orders.Where(Views.Waiting).ToList();
        if (queued.Count == 0) return new Dictionary<string, IReadOnlyList<string>>();
        var (nodesRead, nodes) = await market.TryGetKeyedNodesAsync();
        var (placedRead, placed) = nodesRead ? await market.TryGetLivePlacedOrdersAsync() : (false, []);
        var (outputsRead, outputs) = placedRead ? await market.TryGetPendingOutputOrdersAsync() : (false, []);
        if (!outputsRead) return null;
        return queued.ToDictionary(o => o.Id, o => Placement.WaitsFor(o, Placement.Own(nodes, o.AccountId), placed, outputs), StringComparer.Ordinal);
    }

    /// <summary>The most jobs get-usage's team view reads of one node in its window; a node that ran as many reads null, so a shorter window is asked rather than a count cut short.</summary>
    internal const int RunsPerNode = 10_000;

    /// <summary>The build the platform wants a node on, for the contract its readings spoke; none before its first.</summary>
    private static async Task<string?> WantedBuildOf(INodeReleases releases, NodeRecord node) =>
        node.ObservedAt is null ? null : await releases.TryGetWantedBuildAsync(NodeContract.Of(node.Contract, node.Build));

    private static Task<long?> QueueWaitOf(IDataReader reader) => QueueWaitOf(reader.TryGetPlatformSettingsAsync);

    internal static async Task<long?> QueueWaitOf(Func<Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)>> read) =>
        await read() is (true, var set) ? PlatformSettings.Value(set, PlatformSettings.MarketQueueWaitSeconds) : null;

    private static Task<StorageExpiry.Defaults?> KeepOf(IDataReader reader, string tenant) =>
        StorageExpiry.ReadAsync(reader.TryGetPlatformSettingsAsync, () => reader.TryGetTenantSettingsAsync(tenant));

    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, Menu menu, IDataReader reader, ITelemetryReader telemetry, INodeReleases releases, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-account",
            Version: "1.0",
            Description: "The account itself: its id (the tenant), when it was created, the email its sign-in verified, and the keys it holds: up to 10 agent keys (each its id for revoke-api-key, its label, when it was issued, when it was last used, within about a minute, by a request with the key itself, a stream it holds open, its exchange for a token, a docker login or a connection through a job's port, and null when not in the last 90 days; last_use_known is false when those times could not be read, so a null then says nothing; the account's event stream tells each later use as KeyUsed telemetry, key and last_used_at) and one per registered node (its last use is its node's last readings, NodeReadings' observed_at on the stream). Never the keys themselves. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The account. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["account_id", "created_at", "keys"],
                    "properties": {
                      "account_id": { "type": "string" },
                      "created_at": { "type": "string", "format": "date-time" },
                      "email": { "type": ["string", "null"] },
                      "kind": { "type": "string", "enum": ["individual", "workspace"], "description": "A person's own account, or a workspace several people work in." },
                      "name": { "type": ["string", "null"], "description": "A workspace's name." },
                      "owner_id": { "type": ["string", "null"], "description": "A workspace's owner." },
                      "role": { "type": ["string", "null"], "enum": ["owner", "admin", "member", null], "description": "On a workspace, the caller's role in it." },
                      "billing_identity": { "type": ["object", "null"], "description": "The legal entity the account's invoices name, as set-billing-identity set it; null until it is.", "properties": {
                        "legal_name": { "type": "string" }, "registration_number": { "type": ["string", "null"] }, "address_lines": { "type": "array", "items": { "type": "string" } },
                        "country": { "type": "string" }, "postal_code": { "type": ["string", "null"] }, "state": { "type": ["string", "null"] }, "billing_email": { "type": "string" }, "set_at": { "type": ["string", "null"], "format": "date-time" } } },
                      "workspaces": { "type": "array", "description": "On a person's own account, the workspaces they are in: each one's route is /api/best/tenants/{workspace_id}, opened by this same key.", "items": { "type": "object", "properties": {
                        "workspace_id": { "type": "string" }, "name": { "type": ["string", "null"] }, "role": { "type": "string", "enum": ["owner", "admin", "member"] } } } },
                      "last_use_known": { "type": "boolean" },
                      "keys": { "type": "array", "items": { "type": "object", "properties": {
                        "id": { "type": "string", "description": "An agent key's id, what revoke-api-key's KeyId names; a key from before an account could hold several is default." },
                        "label": { "type": "string", "description": "The key's name: the machine or service it was issued to, or the node's." }, "kind": { "type": "string", "enum": ["agent", "node"] }, "node": { "type": "string" },
                        "created_at": { "type": ["string", "null"], "format": "date-time" }, "last_used_at": { "type": ["string", "null"], "format": "date-time" } } } }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var (read, account) = await reader.TryGetAccountAsync(tenant);
                if (!read) return QueryResult.Unavailable("UNAVAILABLE", "The account could not be read; try again in a moment.");
                if (account is null) return QueryResult.Missing("ACCOUNT_NOT_FOUND", "No account with this id.");
                string? role = null;
                IReadOnlyList<Windlet.Contracts.Model.Platform.WorkspaceMember> workspaces = [];
                if (account.IsWorkspace)
                {
                    if (p.GetValueOrDefault(QueryEndpoint.CallerParameter) is { } caller)
                    {
                        var (memberRead, member) = await reader.TryGetMemberAsync(tenant, caller);
                        if (!memberRead) return QueryResult.Unavailable("UNAVAILABLE", "The account could not be read; try again in a moment.");
                        role = member?.Role;
                    }
                }
                else
                {
                    bool membershipsRead;
                    (membershipsRead, workspaces) = await reader.TryGetMembershipsAsync(tenant);
                    if (!membershipsRead) return QueryResult.Unavailable("UNAVAILABLE", "The account could not be read; try again in a moment.");
                }
                // A node key's last use is when the node last reported: its readings.
                var (nodesRead, nodes) = await market.TryGetNodesAsync(tenant, withReadings: true);
                if (!nodesRead) return QueryResult.Unavailable("UNAVAILABLE", "The account could not be read; try again in a moment.");
                account.Nodes.Clear();
                account.Nodes.AddRange(nodes);
                return QueryResult.Ok(Views.Account(account, role, workspaces, await KeyUsesOf(telemetry, account, settings)));
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-orders",
            Version: "1.0",
            Description: "Every order the account placed, newest first, the ended ones included: its phase (queued, pulling, running, ended), its outcome and reason once ended, what it asked (asked: own, for an order by one of the account's own cards) and the receipt (the card's model, at no price; an older order (by size, an offer or a filter) reads by the size, offer or filter it was taken by), and while it waits for a node, waits_for: why, in get-menu's words (Windlet.Ui#153); the image it ran and the args it was sent (args, Windlet.Ui#261) and who placed it (ordered_by, the member's id, which list-workspace-members names; ordered_by_kind, person or agent; and the agent's key and its label) (Windlet.Ui#230); and once placed on one of the account's own nodes, that node and card (node, device, as get-nodes names them; Windlet.Ui#233). Another account's node, which only an older order (by size, an offer or a filter) could have run on, is never named. Parameters: phase narrows to one phase; limit caps the list (default 100, at most 500).",
            ParametersSchema: $$"""
                {
                  "description": "The account's orders, newest first.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "phase": { "type": "string", "enum": ["queued", "pulling", "running", "ended"] },
                      "limit": { "type": "integer", "minimum": 1, "maximum": 500 }
                    },
                    "additionalProperties": false
                  },
                  "response": { "type": "object", "required": ["orders"], "properties": { "orders": { "type": "array", "items": {{OrderSchema}} } } }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var phase = QueryParameters.Get(p, "phase");
                if (phase is not null && phase is not (OrderPhases.Queued or OrderPhases.Pulling or OrderPhases.Running or OrderPhases.Ended))
                    return QueryResult.Error("INVALID_PARAMETER", "phase: one of queued, pulling, running, ended.");
                var limit = QueryParameters.GetInt(p, "limit", 100);
                var (read, orders) = await market.TryGetOrdersAsync(tenant, phase, liveOnly: false, limit);
                if (!read) return Unreadable();
                var waits = await WaitsAsync(market, orders);
                var keep = await KeepOf(reader, tenant);
                var wait = await QueueWaitOf(reader);
                return waits is null || keep is null || wait is null ? Unreadable() : QueryResult.Ok(new { orders = orders.Select(o => Views.Order(o, waits.GetValueOrDefault(o.Id), StorageExpiry.OfOutput(o, keep!).At, wait)).ToArray() });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-order",
            Version: "1.0",
            Description: "One order of the account by its id, as get-orders shows it, however old: its phase, outcome and reason once ended, what it asked (asked: own, for an order by one of the account's own cards; an older order (by size, an offer or a filter) reads by the size, offer or filter it was taken by), the receipt, the image it ran and the args it was sent (args, Windlet.Ui#261) and who placed it (ordered_by, the member's id, which list-workspace-members names; ordered_by_kind, person or agent; and the agent's key and its label). Read it to follow one order without paging the list. Parameter: order, the id run-job's answer gave as its correlationId (get-orders lists them). An order of another account reads as none.",
            ParametersSchema: $$"""
                {
                  "description": "One order of the account.",
                  "parameters": { "type": "object", "required": ["order"], "properties": { "order": { "type": "string", "maxLength": 64, "description": "The order's id" } }, "additionalProperties": false },
                  "response": { "type": "object", "required": ["order"], "properties": { "order": {{OrderSchema}} } }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var id = QueryParameters.Get(p, "order");
                if (id is null) return QueryResult.Error("INVALID_PARAMETER", "order is required: the order's id (get-orders lists them).");
                var (read, order) = await market.TryGetOrderAsync(id);
                if (!read) return Unreadable();
                if (order is null || !string.Equals(order.AccountId, tenant, StringComparison.Ordinal))
                    return QueryResult.Missing("ORDER_NOT_FOUND", $"order: no order {id} on this account. get-orders lists them.");
                var waits = await WaitsAsync(market, [order]);
                var keep = await KeepOf(reader, tenant);
                var wait = await QueueWaitOf(reader);
                return waits is null || keep is null || wait is null ? Unreadable() : QueryResult.Ok(new { order = Views.Order(order, waits.GetValueOrDefault(order.Id), StorageExpiry.OfOutput(order, keep).At, wait) });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-workloads",
            Version: "1.0",
            Description: "The account's live orders: those queued, pulling or running now, newest first, in the order's shape, with what each ran and who placed it. What has ended is on get-orders. Takes no parameters.",
            ParametersSchema: $$"""
                {
                  "description": "The live orders. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": { "type": "object", "required": ["workloads"], "properties": { "workloads": { "type": "array", "items": {{OrderSchema}} } } }
                }
                """,
            Execute: async (tenant, _) =>
            {
                var (read, orders) = await market.TryGetOrdersAsync(tenant, null, liveOnly: true, MostWorkloads);
                if (!read) return Unreadable();
                var waits = await WaitsAsync(market, orders);
                var keep = await KeepOf(reader, tenant);
                var wait = await QueueWaitOf(reader);
                return waits is null || keep is null || wait is null ? Unreadable() : QueryResult.Ok(new { workloads = orders.Select(o => Views.Order(o, waits.GetValueOrDefault(o.Id), StorageExpiry.OfOutput(o, keep!).At, wait)).ToArray() });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-usage",
            Version: "1.0",
            Description: "What the account's orders used, each by one of the account's own cards and so at no cost (Windlet.Ui#173, Windlet.Ui#234; an older order by a size, an offer or a filter costs its receipt's price unless it ran on the account's own node): each job from its start to its end (a running one up to now), the seconds and the cost at the receipt's price with factor 1 (a job has its device to itself; the card's model as model), and once it ended, the platform's metering of its end with its cause (a job its node ended after its start costs nothing), the totals by currency, and the spending cap: its amount, what was spent, what the open orders may still spend. from and to bound the window (RFC 3339; to is now when not said) and each job is clipped to it; a from after to is refused. With them, the team view (Windlet.Ui#174), from the orders that ran (the facts, never readings): nodes, each of the account's own nodes with each card's GPU-seconds in the window and busy_share, the share of the window (from to to, window_seconds; only when from is said) it was busy; and members, who ran the jobs, by member_id and the email list-workspace-members lists them by, a person on a page apart from their agent, and each of their agent keys apart by key and key_label (Windlet.Ui#184), so asked which key or machine of a person's used the most, read key_label. Asked who used the H100s this week, read it with from a week ago: the nodes' gpus whose model names an H100, and the members.",
            ParametersSchema: """
                {
                  "description": "The account's usage over a window.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "from": { "type": "string", "maxLength": 64, "description": "The window's start, RFC 3339; every job since the first when not said" },
                      "to": { "type": "string", "maxLength": 64, "description": "The window's end, RFC 3339; now when not said" }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["to", "jobs", "totals", "cap"],
                    "properties": {
                      "from": { "type": ["string", "null"], "description": "The window's start as asked; null when not said, every job since the first" },
                      "to": { "type": "string", "description": "The window's end: as asked, or now when not said or when asked past now, since nothing has run after it" },
                      "jobs": { "type": "array", "description": "Each job that ran in the window, clipped to it", "items": { "type": "object", "properties": {
                        "job": { "type": "string" }, "order": { "type": ["string", "null"] }, "ordered_by": { "type": ["string", "null"], "description": "Who sent the order: a person's own account id, as list-workspace-members names them." }, "ordered_by_kind": { "type": ["string", "null"], "enum": ["person", "agent", null], "description": "person on a page, or their agent." }, "ordered_by_key": { "type": ["string", "null"], "description": "Kind agent: the id of the agent key that sent it (Windlet.Ui#184); null otherwise, and for an order taken before keys were recorded." }, "ordered_by_key_label": { "type": ["string", "null"], "description": "That key's label when it sent the order, kept once it is revoked, or its id for a key with no label." }, "cloud": { "type": "string" }, "peer": { "type": ["string", "null"] },
                        "size": { "type": ["string", "null"], "description": "The size an older order by size was ordered by; null on any other" }, "asked": { "type": ["string", "null"], "description": "own for an order by one of the account's own cards; the offer or filter an older order (by an offer or a filter) asked for; null for one taken by size" }, "offer": { "type": ["string", "null"], "description": "own for an order on one of the account's own cards; the offer an older order (by an offer or a filter) ran as (Windlet.Ui#143); null for one taken by size" }, "model": { "type": ["string", "null"], "description": "That offer's GPU model" }, "currency": { "type": "string" }, "started": { "type": "string" }, "ended": { "type": ["string", "null"] },
                        "running": { "type": "boolean" }, "end_inferred": { "type": "boolean" }, "cause": { "type": ["string", "null"], "enum": ["job", "client", "node", null], "description": "What ended it, once the platform metered its end: job (it finished or failed on its own), client (stopped, or past its deadline) or node (its node was lost or failed after the start: nothing billed)" }, "seconds": { "type": "number", "description": "The seconds billed in the window: while it runs, or ended and not yet metered, its run time in the window; once metered, the platform's metering, which counts whole seconds (a run under a second meters 0), its share of it when the window cuts the run" }, "factor": { "type": "number", "description": "1: a job has its device to itself" }, "cost": { "type": "number", "description": "What the seconds cost at its price: 0 for an order placed on the account's own node" },
                        "held": { "type": "number", "description": "What it still holds of the cap: while it runs, the rest of its deadline at its price; 0 once it ended, with no deadline, or past it. The cap is the account's whole, whatever the window: its held is what every running order holds, listed here or not, and what orders not yet started hold" },
                        "intervals": { "type": "array", "items": { "type": "object", "properties": {
                          "from": { "type": "string" }, "to": { "type": "string" }, "seconds": { "type": "number" }, "price_per_second": { "type": "number" }, "factor": { "type": "number" }, "cost": { "type": "number" } } } }
                      } } },
                      "totals": { "type": "array", "description": "The jobs' seconds and cost in the window, by currency", "items": { "type": "object", "properties": { "currency": { "type": "string" }, "seconds": { "type": "number" }, "cost": { "type": "number" } } } },
                      "cap": { "type": "object", "description": "The account's spending cap, whatever the window: it bounds what orders placed on nodes not the account's own may cost. An order on the account's own node costs nothing, so it spends and holds none of it", "properties": { "amount": { "type": "number", "description": "The most the account's orders may cost" }, "currency": { "type": "string" }, "spent": { "type": "number", "description": "What every order of the account has cost so far, whatever the window, so it can differ from totals" }, "held": { "type": "number", "description": "What the orders running or not yet started may still cost, which the cap keeps back" } } },
                      "window_seconds": { "type": ["number", "null"], "description": "The window's length, from to to, which each busy_share is a share of; null when from is not said, since a window with no start is no period to be busy in" },
                      "nodes": { "type": ["array", "null"], "description": "The account's own nodes, retired ones only when a job ran on them in the window, each with its cards: how long jobs ran on each in the window, the account's own and any other's (never named), from the orders, never from readings. Given only with from. Null without it, when the nodes or their orders could not be read (the rest of the answer stands), or when one node ran 10000 jobs or more in the window: ask a shorter one.", "items": { "type": "object", "properties": {
                        "node": { "type": "string", "description": "The node's name, as get-nodes gives it" }, "seconds": { "type": "number", "description": "GPU-seconds jobs ran on it in the window, every card counted: run time, billed or not, so it can be more than the jobs' billed seconds" },
                        "gpus": { "type": "array", "items": { "type": "object", "properties": {
                          "device": { "type": ["string", "null"], "description": "The card's id as the node reports it in get-node's devices" }, "model": { "type": ["string", "null"], "description": "The card's model, as the node last reported it; null for a card it no longer reports, or when its readings could not be read, when only the cards that ran are listed" },
                          "seconds": { "type": "number", "description": "GPU-seconds jobs ran on it in the window" }, "busy_share": { "type": ["number", "null"], "description": "seconds over window_seconds: 0 idle, 1 busy all the window; null when from is not said" } } } } } } },
                      "members": { "type": "array", "description": "Who ran the account's jobs in the window, most GPU-seconds first: each person by their own account's id and the email the workspace lists them by (an account's own person on a person's account), on a page (kind person) apart from their agent (kind agent), and each of their agent keys apart, by its key and key_label (Windlet.Ui#184).", "items": { "type": "object", "properties": {
                        "member_id": { "type": ["string", "null"] }, "email": { "type": ["string", "null"], "description": "As list-workspace-members gives it; null for someone no longer a member, or when the members could not be read" }, "kind": { "type": ["string", "null"], "enum": ["person", "agent", null] },
                        "key": { "type": ["string", "null"], "description": "Kind agent: the id of the agent key the jobs were sent with, as get-account's keys list it on the person's own account; null for a person on a page, or for jobs taken before keys were recorded (2026-11-10), which read as one agent row with no key" },
                        "key_label": { "type": ["string", "null"], "description": "The key's label when it sent the jobs, kept once the key is revoked, or its id for a key with no label, as get-account names it; null where key is null" },
                        "seconds": { "type": "number", "description": "GPU-seconds their jobs ran in the window: run time, billed or not" }, "cost": { "type": "number" }, "jobs": { "type": "integer" } } } }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                if (!QueryParameters.TryGetTime(p, "from", out var from)) return QueryResult.Error("INVALID_PARAMETER", "from: an RFC 3339 instant, such as 2026-10-23T08:00:00Z.");
                if (!QueryParameters.TryGetTime(p, "to", out var to)) return QueryResult.Error("INVALID_PARAMETER", "to: an RFC 3339 instant, such as 2026-10-23T08:00:00Z.");
                var now = DateTime.UtcNow;
                var end = to ?? now;
                if (from is { } f && f > end) return QueryResult.Error("INVALID_PARAMETER", "from: after to; the window is empty.");
                var (read, orders) = await market.TryGetOrdersAsync(tenant, null, liveOnly: false, 10_000);
                if (!read) return Unreadable();
                // The team view never fails the bill: what it cannot read is null, its cards without readings the ones that ran. Read
                // only for a window with a from, of the nodes not retired before it, each by the orders that ran on it in the window.
                List<(NodeRecord, IReadOnlyList<Order>)>? own = null;
                if (from is { } start)
                {
                    var (nodesRead, nodes) = await market.TryGetNodesAsync(tenant, withReadings: true);
                    if (!nodesRead) (nodesRead, nodes) = await market.TryGetNodesAsync(tenant);
                    var inWindow = nodesRead ? nodes.Where(n => n.RetiredAt is not { } retired || retired >= start).ToList() : [];
                    var ran = await Task.WhenAll(inWindow.Select(n => market.TryGetOrdersRunOnNodeAsync(n.Id, start, end, RunsPerNode)));
                    if (nodesRead && ran.All(r => r.Success && r.Orders.Count < RunsPerNode))
                        own = [.. inWindow.Zip(ran, (n, r) => (n, r.Orders))];
                }
                var (accountRead, account) = await reader.TryGetAccountAsync(tenant);
                var (membersRead, members) = account?.IsWorkspace == true ? await reader.TryGetMembersAsync(tenant) : (accountRead, []);
                var emails = !accountRead || !membersRead ? null
                    : account?.IsWorkspace == true ? members.ToDictionary(m => m.MemberId, m => m.Email, StringComparer.Ordinal)
                    : new Dictionary<string, string?>(StringComparer.Ordinal) { [tenant] = account?.Email };
                return QueryResult.Ok(Views.Usage(orders.Reverse(), from, end, now, settings.SpendingCapAmount, menu.Currency, own, emails));
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-nodes",
            Version: "1.0",
            Description: "The account's nodes: the machines its operator registered (register-node) or a person in it or their agent's key brought on (onboard-node, brought_on_by says who), each with its state (registered: not brought up yet, its first readings take up to a few seconds to count; up: the market hears it; lost: silent past the bound, up again once heard), its status on the market (onboarding, onboarded, open, closed or retired), its driver, its build (the commit it was built from, null when it did not say), when it was registered and last heard, and its devices as it last reported them. Takes no parameters.",
            ParametersSchema: $$"""
                {
                  "description": "The account's nodes. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": { "type": "object", "required": ["nodes"], "properties": { "nodes": { "type": "array", "items": {{NodeSchema}} } } }
                }
                """,
            Execute: async (tenant, _) =>
            {
                var (read, nodes) = await market.TryGetNodesAsync(tenant, withReadings: true);
                if (!read) return Unreadable();
                return QueryResult.Ok(new { nodes = await Task.WhenAll(nodes.Select(async n => Views.Node(n, await WantedBuildOf(releases, n)))) });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-node",
            Version: "1.0",
            Description: "One node of the account by name, as get-nodes shows it (its build among it: the commit it was built from), with the workloads on it whoever holds them: this account's own say holder self, with what ran (image) and what became of its output (output_state), another account's an opaque handle with neither. Parameter: node, the name given on register-node.",
            ParametersSchema: $$"""
                {
                  "description": "One node and its workloads.",
                  "parameters": { "type": "object", "required": ["node"], "properties": { "node": { "type": "string", "maxLength": 64 } }, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["node", "workloads"],
                    "properties": { "node": {{NodeSchema}}, "workloads": { "type": "array", "items": {{WorkloadSchema}} } }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var name = QueryParameters.Get(p, "node");
                if (name is null) return QueryResult.Error("INVALID_PARAMETER", "node is required: the name given on register-node (get-nodes lists them).");
                var (read, node) = await market.TryGetNodeAsync(tenant, name, withReadings: true);
                if (!read) return Unreadable();
                if (node is null) return QueryResult.Missing("NODE_NOT_FOUND", $"No node '{name}' on this account. get-nodes lists them.");
                var (ordersRead, orders) = await market.TryGetOrdersOnNodeAsync(node.Id, 200);
                if (!ordersRead) return Unreadable();
                return QueryResult.Ok(new { node = Views.Node(node, await WantedBuildOf(releases, node)), workloads = orders.Select(o => Views.Workload(o, tenant)).ToArray() });
            }));
    }
}
