using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>The public reads: the menu, and what a person should hear before they approve an agent.</summary>
public static class MenuQueries
{
    public const string SizeSchema = """
        {
          "type": "object",
          "required": ["name", "memory_bytes", "compute", "share", "price_per_second", "offered", "available_now"],
          "properties": {
            "name": { "type": "string" },
            "description": { "type": "string" },
            "memory_bytes": { "type": "integer", "description": "The device memory the size reserves for its job" },
            "compute": { "type": "object", "properties": { "api": { "type": "string" }, "version": { "type": "string" } } },
            "host_memory_bytes": { "type": "integer" },
            "share": { "type": "number", "description": "The part of a card's compute the size stands for: 1 for a whole card" },
            "price_per_second": { "type": "number", "description": "What a second costs, in the menu's currency, the fee included" },
            "disk_bytes": { "type": "integer", "description": "The disk the size includes for /input and /output; run-job's DiskBytes asks for more" },
            "offered": { "type": "boolean", "description": "Whether some device of the platform could hold it, on a node whose jobs share at least its host memory (a node that names none gives no size with a host memory floor), and that the platform does not hold for its build's contract" },
            "available_now": { "type": "boolean", "description": "Whether one has the room now: a free device, on a node whose running orders leave its host memory free, that neither drains to upgrade itself nor is held for its build's contract" },
            "free_share": { "type": ["number", "null"], "minimum": 0, "maximum": 1, "description": "How much of the size's room is free now, 0 to 1: of the devices that serve it (on the nodes that are up and sell it; a card serves every size whose floors it meets, so one booked for small leaves medium and large too), the share that could start it at once. 1 when all are free, 0 when an order would queue; null when it is not offered" },
            "devices": { "type": "integer", "description": "Signed in only: how many devices serve the size now, free_share's whole" },
            "devices_free": { "type": "integer", "description": "Signed in only: how many of them could start it at once" }
          }
        }
        """;

    /// <summary>get-menu's answer: what the streams push as the menu too (<see cref="LiveTelemetry"/>).</summary>
    public static async Task<object> ReadAsync(Menu menu, IMarketStore market, IAccountStore accounts, bool counts) => (await TryReadAsync(menu, market, accounts, counts)).Answer;

    /// <summary>The menu, and whether the store answered. A store that cannot answer leaves the menu readable for a query (nothing
    /// is said to be offered or free that was not seen), but it is not the market's state, so the streams never tell it. The counts
    /// only for a caller a door authenticated (<see cref="Views.MenuView"/>). With it, the disk each node's orders hold
    /// (<see cref="Placement.HeldDisk"/>), by node id, which the streams' feeder weighs a node's next free disk by.</summary>
    public static async Task<(bool Read, object Answer, IReadOnlyDictionary<string, long> HeldDisk)> TryReadAsync(Menu menu, IMarketStore market, IAccountStore accounts, bool counts)
    {
        var (pricesRead, prices) = await accounts.TryGetPlatformSettingsAsync();
        var (nodesRead, nodes) = await market.TryGetKeyedNodesAsync();
        var (ordersRead, placed) = nodesRead ? await market.TryGetLivePlacedOrdersAsync() : (false, []);
        var (outputsRead, outputs) = ordersRead ? await market.TryGetPendingOutputOrdersAsync() : (false, []);
        var read = pricesRead && nodesRead && ordersRead && outputsRead;
        var held = read ? nodes.ToDictionary(n => n.Id, n => Placement.HeldDisk(n.Id, placed, outputs), StringComparer.Ordinal) : new Dictionary<string, long>();
        return (read, Views.MenuView(pricesRead ? menu.PricedBy(prices) : menu, size =>
        {
            if (!read) return (false, false, 0, 0);
            var (offered, available) = Placement.Room(size, menu, nodes, placed, outputs);
            var (devices, free) = Placement.Count(size, menu, nodes, placed, outputs);
            return (offered, available, devices, free);
        }, counts, pricesRead ? PlatformSettings.Sites(prices) : PlatformSettings.DefaultSites.Split(','),
            read ? [.. menu.Sizes.Where(s => nodes.Any(n => Placement.Serves(n, s, menu) && Placement.GivesNetwork(n, MarketCommands.Sites))).Select(s => s.Name)] : [],
            read ? [.. menu.Sizes.Where(s => nodes.Any(n => Placement.Serves(n, s, menu) && Placement.GivesPort(n, MarketCommands.AnyPort))).Select(s => s.Name)] : [],
            PlatformSettings.Value(pricesRead ? prices : [], PlatformSettings.JobsRelayGibPerOrder),
            read ? [.. menu.Sizes.Where(s => nodes.Any(n => Placement.Serves(n, s, menu) && Placement.GivesLand(n, true))).Select(s => s.Name)] : []), held);
    }

    public static void RegisterWith(QueryEndpoint endpoint, Menu menu, IMarketStore market, IAccountStore accounts, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-menu",
            Version: "1.0",
            Description: "The menu: the sizes a job is ordered by, each with its name, its floors (device memory, compute API and version, host memory, disk) and its price per second in one currency, the fee included, the most disk an order may ask for and what each GiB past a size's own costs a second, whether the platform offers it and has room for it now, and free_share, how much of its room is free (1 all, 0 an order queues). Signed in, each size also counts its devices (devices, devices_free); without a credential it never does. Nothing names the hardware: an order names a size (run-job), and the receipt names the size and its price. Takes no parameters; needs no credential.",
            ParametersSchema: $$"""
                {
                  "description": "The menu. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["cloud", "currency", "sizes"],
                    "properties": {
                      "cloud": { "type": "string" },
                      "currency": { "type": ["string", "null"], "description": "ISO 4217; null when nothing is published" },
                      "max_disk_bytes": { "type": ["integer", "null"], "description": "The most disk an order may ask for with run-job's DiskBytes; null when no disk is sold past a size's own" },
                      "extra_disk_price_per_gib_second": { "type": ["number", "null"], "description": "What each GiB of an order's disk past its size's disk_bytes, rounded up, adds to its price per second, the fee included" },
                      "job_network": {
                        "type": "object",
                        "description": "What run-job's Network sites gives: the sites such an order may download from over https, and the sizes a node on the market that offers it serves now; an order for a size it does not list waits for one and ends unplaced at its deadline, at no charge",
                        "properties": { "sites": { "type": "array", "items": { "type": "string" } }, "sizes": { "type": "array", "items": { "type": "string" } } }
                      },
                      "job_port": {
                        "type": "object",
                        "description": "What run-job's Port gives: the sizes a node on the market that offers ports serves now, whose tunnel to the gateway is up; an order for a size it does not list waits for one and ends unplaced at its deadline, at no charge. And how much one order's port may carry, both directions counted, in GiB",
                        "properties": { "sizes": { "type": "array", "items": { "type": "string" } }, "relay_gib_per_order": { "type": "integer" } }
                      },
                      "job_land": {
                        "type": "object",
                        "description": "What run-job's Land gives: the sizes a node on the market that offers it serves now; an order for another size waits, or ends unplaced at no charge.",
                        "properties": { "sizes": { "type": "array", "items": { "type": "string" } } }
                      },
                      "sizes": { "type": "array", "items": {{SizeSchema}} }
                    }
                  }
                }
                """,
            Execute: async (tenant, _) => QueryResult.Ok(await ReadAsync(menu, market, accounts, counts: tenant.Length > 0)),
            Scope: QueryLanes.Public));

        endpoint.Register(new QueryRegistration(
            Schema: "get-onboarding-info",
            Version: "1.0",
            Description: "What a person should hear before they approve an agent on their Windlet account, and the facts of the registration: what an account is, that approving an agent replaces the agent key the account already holds, the terms and privacy notice, how long a code lives and how often to poll. Takes no parameters; needs no credential.",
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
                    service = "Windlet sells GPU workloads by the second: a job is ordered by a size from the menu, runs on a machine the person is told nothing about, and is billed for the seconds it ran.",
                    account = "An account is the person's own: their orders, their usage and their nodes. Signing in with the site's own sign-in creates the account on the first visit. A workspace is an account of its own that several people work in, each with their own sign-in and key, on its own bill: create-workspace opens one, list-workspaces names the ones the person is in.",
                    verificationUri = o.VerificationUri,
                    registrationTtlMinutes = o.RegistrationTtlMinutes,
                    pollIntervalSeconds = o.PollIntervalSeconds,
                    termsUrl = o.TermsUrl,
                    privacyUrl = o.PrivacyUrl,
                    keyModel = "single-key: approving a registration replaces the account's existing agent key. Tell the person.",
                    existingAccount = "Nothing changes for you: register the same way. The activation page offers sign in as well as sign up; the key you receive is for the person's existing account, and its previous agent key, if any, stops working."
                }));
            },
            Scope: QueryLanes.Public));
    }
}
