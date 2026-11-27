using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>The menu, an account's own (spec#373), and the public read of what a person should hear before they approve an agent.</summary>
public static class MenuQueries
{
    /// <summary>get-menu's answer: what the streams push as the menu too (<see cref="LiveTelemetry"/>). With an account, while
    /// market.own_nodes_only holds, of that account's own nodes alone (spec#290), and with the cards on its own nodes (spec#291).</summary>
    public static async Task<object> ReadAsync(Menu menu, IMarketStore market, IAccountStore accounts, string? account = null) => (await TryReadAsync(menu, market, accounts, account)).Answer;

    /// <summary>The menu, and whether the store answered. A store that cannot answer leaves the menu readable for a query (nothing
    /// is said to be free that was not seen), but it is not the market's state, so the streams never tell it. With it, the disk each node's
    /// orders hold (<see cref="Placement.HeldDisk"/>), by node id, which the streams' feeder weighs a node's next free disk by, the menu as
    /// the settings hold it, and the live orders placed on a node, which the feeder tells each started one's device readings to its account
    /// by (spec#279). An account's answer lists the cards on its own nodes (own_models, spec#291); with no account it lists none. Mine gives
    /// any account's answer from the same read, which the feeder tells each account's stream; null when the store could not be read.</summary>
    public static async Task<(bool Read, object Answer, IReadOnlyDictionary<string, long> HeldDisk, Menu Shown, IReadOnlyList<Order> Placed, Func<string, object>? Mine)> TryReadAsync(Menu menu, IMarketStore market, IAccountStore accounts, string? account = null)
    {
        var (pricesRead, prices) = await accounts.TryGetPlatformSettingsAsync();
        var (nodesRead, nodes) = await market.TryGetKeyedNodesAsync();
        var (ordersRead, placed) = nodesRead ? await market.TryGetLivePlacedOrdersAsync() : (false, []);
        var (outputsRead, outputs) = ordersRead ? await market.TryGetPendingOutputOrdersAsync() : (false, []);
        var read = pricesRead && nodesRead && ordersRead && outputsRead;
        var shown = pricesRead ? menu.SetBy(prices) : menu;
        var ownOnly = pricesRead && PlatformSettings.OwnNodesOnly(prices);
        var held = read ? nodes.ToDictionary(n => n.Id, n => Placement.HeldDisk(n.Id, placed, outputs), StringComparer.Ordinal) : new Dictionary<string, long>();
        var sites = pricesRead ? PlatformSettings.Sites(prices) : PlatformSettings.DefaultSites.Split(',');
        var relay = PlatformSettings.Value(pricesRead ? prices : [], PlatformSettings.JobsRelayGibPerOrder);
        var inputSeconds = PlatformSettings.Value(pricesRead ? prices : [], PlatformSettings.StorageInputSeconds);
        // Every order runs on its account's own nodes, and one there costs nothing (spec#293): no price is charged (spec#315).
        object ViewOf(string? of) => Views.MenuView(shown, sites, relay, inputSeconds, of is null ? null : OwnModelsOf(of), !ownOnly);
        Func<string, object>? mine = read ? a => ViewOf(a) : null;
        return (read, ViewOf(account), held, shown, read ? placed : [], mine);

        // The cards on the account's own nodes (spec#291), whatever market.own_nodes_only says, each counted by the floors run-job's Model holds an order of it to.
        IReadOnlyList<object> OwnModelsOf(string a)
        {
            var own = Placement.Own(nodes, a, true);
            return [.. Placement.OwnModels(own).Select(m =>
            {
                var disk = Placement.OwnDisk(shown);
                var card = Placement.OwnCard(m, disk, shown.OwnJobMemoryBytes);
                var (devices, free) = read ? Placement.Count(card, shown, own, placed, outputs) : (0, 0);
                // Why none is free and the most disk an order may name now, as a size says them (spec#346): a card free on a node short of
                // disk_bytes reads none free, and an order naming less still goes there.
                return (object)new
                {
                    model = m.Name, memory_bytes = m.MemoryBytes, compute = new { api = m.Api }, disk_bytes = disk, devices, devices_free = free,
                    short_of = read ? Placement.ShortOf(card, shown, own, placed, outputs) : [],
                    disk_most_bytes = read ? OwnDiskMostOf(card, shown, own, placed, outputs) : null
                };
            })];
        }
    }

    /// <summary>
    /// The most disk an order by Model may name and not be held by disk (spec#346): the free disk of the account's node with the most of it,
    /// less what its orders hold, never past what run-job takes. To the byte, with no step: the nodes are the account's own, and a step
    /// under the figure would read as none. Null when no node of its with the card is up, or one of them has not said its free disk.
    /// </summary>
    internal static long? OwnDiskMostOf(Size card, Menu menu, IReadOnlyList<NodeRecord> own, IReadOnlyList<Order> placed, IReadOnlyList<Order> outputs)
    {
        var can = own.Where(n => n.State == NodeStates.Up && !n.Draining && !NodeContract.Held(n) && Placement.Serves(n, card, menu, placed)).ToList();
        if (can.Count == 0 || can.Any(n => n.FreeDiskBytes is null)) return null;
        var left = can.Max(n => Math.Max(0, n.FreeDiskBytes!.Value - Placement.HeldDisk(n.Id, placed, outputs)));
        return (menu.MaxDiskBytes ?? card.DiskBytes) is { } most ? Math.Min(left, most) : left;
    }

    public static void RegisterWith(QueryEndpoint endpoint, Menu menu, IMarketStore market, IAccountStore accounts, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-menu",
            Version: "1.0",
            Description: "The account's own cards and what an order may ask of its box (spec#373). own_models lists the cards on the nodes registered on the account, a person's or a workspace's, one per model, which run-job's Model orders by: an order runs only on those nodes, at no price. With them, the most disk an order may ask for, the sites an order with Network may download from, how much one order's port may carry, and how long an order has to fetch its inputs. charged stays false while the platform's market.own_nodes_only holds: no order is charged and no price is told. It is told again as it changes, as Menu telemetry on the account's events stream; a page or an agent that watches it opens the stream rather than reading it again. The platform credential reads it with no own_models. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The account's own cards (own_models), and the windows and bounds an order is sized against. Each field below says what it means. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["cloud", "charged", "currency", "own_models"],
                    "properties": {
                      "cloud": { "type": "string" },
                      "charged": { "type": "boolean", "description": "Whether an order is charged. False while the platform's market.own_nodes_only holds: every order runs on the account's own nodes, at no price, so tell the person no price and quote none (spec#315)" },
                      "own_models": {
                        "type": ["array", "null"],
                        "description": "The cards on the nodes registered on the account, a person's or a workspace's, one per model as the nodes report it, up or not (spec#291, the private fleet); null for the platform credential. run-job's Model orders one by its model, placed only on those nodes and at no price. devices: how many of its cards are up on the account's nodes; devices_free: how many of them could start an order at once. Empty when the account has no node with a card: bring one on first (io.windlet.workflows.onboard-a-machine).",
                        "items": {
                          "type": "object",
                          "required": ["model", "memory_bytes", "compute", "disk_bytes", "devices", "devices_free"],
                          "properties": {
                            "model": { "type": "string", "description": "The card's name as its node reports it: what run-job's Model takes" },
                            "memory_bytes": { "type": "integer", "description": "The least device memory its cards report" },
                            "compute": { "type": "object", "properties": { "api": { "type": "string" } } },
                            "disk_bytes": { "type": ["integer", "null"], "description": "The disk an order by this model takes unless run-job's DiskBytes names another, the platform's market.own_disk_bytes; devices_free counts by it, and by the host memory each job holds of its node's job memory, the platform's market.own_job_memory_bytes. An order may also name Network, Port and Land: it goes to a node of the account's that gives them (get-node's job_network, job_port and job_land) and holds its image (get-node's image_bound_bytes), else it waits, saying network, port, land or image" },
                            "devices": { "type": "integer" },
                            "devices_free": { "type": "integer", "description": "The cards that could start an order of disk_bytes now: a node's free disk, less what its orders hold, can count for fewer than its free cards. None free while devices is not 0 does not say the cards are busy: short_of says why, and when it says disk an order naming a DiskBytes of disk_most_bytes or less can still go there" },
                            "short_of": { "type": "array", "items": { "type": "string", "enum": ["booked", "owner", "disk", "draining", "contract", "down"] }, "description": "Why none of its cards could start an order of disk_bytes now, every reason that holds; empty when one could. booked: its cards run orders, or they hold the disk or the job memory, and it passes as they end. owner: its host is using the card. disk: a node's free disk is under disk_bytes, and the card may well be free: name a smaller DiskBytes, disk_most_bytes at most. draining: the node is upgrading itself. contract: the node's build is too old to take an order until it is upgraded. down: no node with the card is up. An order waits for any of these; with only disk, contract or down nothing is sure to end in time, so it may end unplaced at its deadline" },
                            "disk_most_bytes": { "type": ["integer", "null"], "description": "The most disk an order by this model may name in run-job's DiskBytes and not be held by disk: the free disk of the account's node with the most of it, less what its orders hold, and no more than run-job takes. An order naming it or less still waits for a card while short_of says booked or owner. 0 when no node has any to give; null when no node of the account's with the card is up, or one has not said its free disk" }
                          }
                        }
                      },
                      "currency": { "type": ["string", "null"], "description": "ISO 4217; null when nothing is published" },
                      "max_disk_bytes": { "type": ["integer", "null"], "description": "The most disk an order may ask for with run-job's DiskBytes" },
                      "input_seconds": { "type": ["integer", "null"], "description": "storage.input_seconds: how long an order has from its placement to its start, for its node to pull the image and fetch its Inputs together. Past it the order is placed on another node of the account's, and after its last attempt it ends unplaced." },
                      "job_network": {
                        "type": "object",
                        "description": "What run-job's Network sites gives: the sites such an order may download from over https. It goes only to a node of the account's that gives a network (get-node's job_network), else it waits",
                        "properties": { "sites": { "type": "array", "items": { "type": "string" } } }
                      },
                      "job_port": {
                        "type": "object",
                        "description": "What run-job's Port gives: how much one order's port may carry, both directions counted, in GiB. It goes only to a node of the account's whose tunnel to the gateway is up (get-node's job_port), else it waits",
                        "properties": { "relay_gib_per_order": { "type": "integer" } }
                      }
                    }
                  }
                }
                """,
            Execute: async (tenant, _) => QueryResult.Ok(await ReadAsync(menu, market, accounts,
                account: string.Equals(tenant, settings.PlatformTenantId, StringComparison.Ordinal) ? null : tenant)),
            Scope: QueryLanes.Tenant));

        endpoint.Register(new QueryRegistration(
            Schema: "get-onboarding-info",
            Version: "1.0",
            Description: "What a person should hear before they approve an agent on their Windlet account, and the facts of the registration: what an account is, that approving an agent adds a key beside those the account holds, the terms and privacy notice, how long a code lives and how often to poll. Takes no parameters; needs no credential.",
            ParametersSchema: """
                {
                  "description": "Static onboarding facts. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "properties": {
                      "service": { "type": "string" },
                      "account": { "type": "string" },
                      "verificationUri": { "type": "string", "format": "uri" },
                      "registrationTtlMinutes": { "type": "integer" },
                      "pollIntervalSeconds": { "type": "integer" },
                      "termsUrl": { "type": "string", "format": "uri" },
                      "privacyUrl": { "type": "string", "format": "uri" },
                      "keyModel": { "type": "string" },
                      "existingAccount": { "type": "string" }
                    }
                  }
                }
                """,
            Execute: (_, _) =>
            {
                var o = settings.Onboarding;
                return Task.FromResult(QueryResult.Ok(new
                {
                    service = "Windlet is a group's own GPUs, shared with people they know, run by them and their agents: a machine of theirs joins their account as a node, and a job ordered by its card runs only on those machines, at no price.",
                    account = "An account is the person's own: their orders and their nodes. Signing in with the site's own sign-in creates the account on the first visit. A workspace is an account of its own that several people work in, each with their own sign-in and key, with its own machines: create-workspace opens one, list-workspaces names the ones the person is in.",
                    verificationUri = o.VerificationUri,
                    registrationTtlMinutes = o.RegistrationTtlMinutes,
                    pollIntervalSeconds = o.PollIntervalSeconds,
                    termsUrl = o.TermsUrl,
                    privacyUrl = o.PrivacyUrl,
                    keyModel = "several-keys: approving a registration adds a key, named for this agent, and the account's other keys keep working. It holds 10 at most: past that the person revokes one first. Tell the person.",
                    existingAccount = "Nothing changes for you: register the same way. The activation page offers sign in as well as sign up; the key you receive is for the person's existing account, and its other agent keys keep working."
                }));
            },
            Scope: QueryLanes.Public));

        endpoint.Register(new QueryRegistration(
            Schema: "get-offers",
            Version: "1.0",
            Description: "The menu's offers and filters as set-offers takes them, for an administrator (behavioralstate/spec#257): each offer with the device names its cards are matched by, its floors and price, each filter with its floors and the offers it accepts at their price range, who set the lists and when (null while menu.json's hold), and unsold: each device name the nodes the market can place on (open and up, never a closed or lost one) report that no offer names, with how many such cards there are, since such a card sells as nothing until its name is added to an offer's device_names. Change them with set-offers, sending each list whole. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The menu's offers and filters, with the device names. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["currency", "offers", "filters", "unsold"],
                    "properties": {
                      "currency": { "type": "string" },
                      "offers": { "type": "array", "items": { "type": "object", "required": ["id", "model", "title", "device_names", "memory_bytes", "compute", "price_per_second", "price_per_hour", "cards"], "properties": {
                        "id": { "type": "string" }, "model": { "type": "string" }, "title": { "type": "string" }, "description": { "type": ["string", "null"] },
                        "device_names": { "type": "array", "items": { "type": "string" } },
                        "memory_bytes": { "type": "integer" }, "compute": { "type": "object", "properties": { "api": { "type": "string" }, "version": { "type": ["string", "null"] } } },
                        "host_memory_bytes": { "type": ["integer", "null"] }, "disk_bytes": { "type": ["integer", "null"] },
                        "price_per_second": { "type": "number" }, "price_per_hour": { "type": "number" },
                        "cards": { "type": "integer", "description": "How many cards report one of its device names on the nodes the market can place on: open and up, never a closed or lost one" } } } },
                      "filters": { "type": "array", "items": { "type": "object", "required": ["id", "memory_bytes", "compute", "offers", "price_per_second"], "properties": {
                        "id": { "type": "string" }, "description": { "type": ["string", "null"] },
                        "memory_bytes": { "type": "integer" }, "compute": { "type": "object" }, "host_memory_bytes": { "type": ["integer", "null"] }, "disk_bytes": { "type": ["integer", "null"] },
                        "offers": { "type": "array", "items": { "type": "string" }, "description": "The offers it accepts, cheapest first" },
                        "price_per_second": { "type": "object", "properties": { "low": { "type": "number" }, "high": { "type": "number" } } },
                        "price_per_hour": { "type": "object", "properties": { "low": { "type": "number" }, "high": { "type": "number" } } } } } },
                      "offers_set": { "type": ["object", "null"], "description": "Who set the offers last and when; null while menu.json's hold", "properties": { "set_by": { "type": ["string", "null"] }, "set_at": { "type": "string", "format": "date-time" } } },
                      "filters_set": { "type": ["object", "null"], "description": "Who set the filters last and when; null while menu.json's hold", "properties": { "set_by": { "type": ["string", "null"] }, "set_at": { "type": "string", "format": "date-time" } } },
                      "unsold": { "type": "array", "description": "Device names reported by the nodes the market can place on (open and up) that no offer names, with how many such cards", "items": { "type": "object", "properties": { "device_name": { "type": "string" }, "cards": { "type": "integer" } } } }
                    }
                  }
                }
                """,
            Execute: async (_, _) =>
            {
                var (settingsRead, set) = await accounts.TryGetPlatformSettingsAsync();
                var (nodesRead, nodes) = await market.TryGetKeyedNodesAsync();
                if (!settingsRead || !nodesRead) return QueryResult.Unavailable("UNAVAILABLE", "The menu or the nodes could not be read; try again in a moment.");
                var shown = menu.SetBy(set);
                var names = nodes.Where(n => n.OnMarket && n.State == NodeStates.Up).SelectMany(n => n.Devices.OfType<System.Text.Json.Nodes.JsonObject>())
                    .Select(d => BestEvents.Text(d, "name")?.Trim()).OfType<string>().Where(n => n.Length > 0).ToList();
                int Cards(Offer o) => names.Count(n => o.DeviceNames.Any(d => string.Equals(d.Trim(), n, StringComparison.OrdinalIgnoreCase)));
                object? SetOf(string name) => set.FirstOrDefault(s => s.Name == name) is { } held ? new { set_by = held.SenderId, set_at = held.SetAt } : null;
                return QueryResult.Ok(new
                {
                    currency = shown.Currency,
                    offers = shown.Offers.Select(o => new
                    {
                        id = o.Id, model = o.Model, title = o.Title, description = o.Description, device_names = o.DeviceNames,
                        memory_bytes = o.MemoryBytes, compute = new { api = o.Compute.Api, version = o.Compute.Version }, host_memory_bytes = o.HostMemoryBytes, disk_bytes = o.DiskBytes,
                        price_per_second = o.PricePerSecond, price_per_hour = Math.Round(o.PricePerSecond * 3600, 6), cards = Cards(o)
                    }).ToArray(),
                    filters = shown.Filters.Select(f =>
                    {
                        var accepts = shown.Accepts(f);
                        var (low, high) = accepts.Count == 0 ? (0d, 0d) : (accepts.Min(o => o.PricePerSecond), accepts.Max(o => o.PricePerSecond));
                        return new
                        {
                            id = f.Id, description = f.Description, memory_bytes = f.MemoryBytes, compute = new { api = f.Compute.Api, version = f.Compute.Version },
                            host_memory_bytes = f.HostMemoryBytes, disk_bytes = f.DiskBytes, offers = accepts.Select(o => o.Id).ToArray(),
                            price_per_second = new { low, high }, price_per_hour = new { low = Math.Round(low * 3600, 6), high = Math.Round(high * 3600, 6) }
                        };
                    }).ToArray(),
                    offers_set = SetOf(PlatformSettings.MenuOffers),
                    filters_set = SetOf(PlatformSettings.MenuFilters),
                    unsold = names.Where(n => !shown.Offers.Any(o => o.DeviceNames.Any(d => string.Equals(d.Trim(), n, StringComparison.OrdinalIgnoreCase))))
                        .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.Ordinal)
                        .Select(g => new { device_name = g.Key, cards = g.Count() }).ToArray()
                });
            },
            Scope: QueryLanes.Admin));
    }
}
