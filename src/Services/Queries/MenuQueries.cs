using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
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
            "image_most_bytes": { "type": ["integer", "null"], "description": "The largest image any node an order of the size can be placed on pulls now, in bytes, rounded down to 5 GiB: the room left on the disk its engine pulls to or its limit, whichever is lower. For a caller a door authenticated only. An image takes more unpacked than its layers, so one near this figure may still not fit: a node that runs out gives its pull up, nothing is billed, and it is placed on another. 0: under 5 GiB is left, and a smaller image may still fit. Null: a node it can be placed on says nothing, or there is none, so nothing is known either way." },
            "download_bytes_per_second": {
              "type": ["object", "null"],
              "description": "How fast the nodes that are up and serve the size downloaded at their last speed test, in bytes a second, as a range since an order is for a size and never a node; null when none has measured one, so the rate is unknown. It measures the path to the platform's registry, which stands in for the fetch of inputs and of an image: a real fetch may differ. measured_since is the oldest of those tests, which may be hours or days old. Size Inputs and the image against low and get-menu's input_seconds.",
              "properties": { "low": { "type": "integer" }, "high": { "type": "integer" }, "measured_since": { "type": "string", "format": "date-time" } }
            },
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
    /// (<see cref="Placement.HeldDisk"/>), by node id, which the streams' feeder weighs a node's next free disk by, and the menu as the
    /// settings hold it, whose sizes' disks it weighs by (spec#241).</summary>
    public static async Task<(bool Read, object Answer, IReadOnlyDictionary<string, long> HeldDisk, Menu Shown)> TryReadAsync(Menu menu, IMarketStore market, IAccountStore accounts, bool counts)
    {
        var (pricesRead, prices) = await accounts.TryGetPlatformSettingsAsync();
        var (nodesRead, nodes) = await market.TryGetKeyedNodesAsync();
        var (ordersRead, placed) = nodesRead ? await market.TryGetLivePlacedOrdersAsync() : (false, []);
        var (outputsRead, outputs) = ordersRead ? await market.TryGetPendingOutputOrdersAsync() : (false, []);
        var read = pricesRead && nodesRead && ordersRead && outputsRead;
        var shown = pricesRead ? menu.SetBy(prices) : menu;
        var held = read ? nodes.ToDictionary(n => n.Id, n => Placement.HeldDisk(n.Id, placed, outputs), StringComparer.Ordinal) : new Dictionary<string, long>();
        return (read, Views.MenuView(shown, size =>
        {
            if (!read) return (false, false, 0, 0);
            var (offered, available) = Placement.Room(size, shown, nodes, placed, outputs);
            var (devices, free) = Placement.Count(size, shown, nodes, placed, outputs);
            return (offered, available, devices, free);
        }, counts, pricesRead ? PlatformSettings.Sites(prices) : PlatformSettings.DefaultSites.Split(','),
            read ? [.. shown.Sizes.Where(s => nodes.Any(n => Placement.Serves(n, s, shown) && Placement.GivesNetwork(n, MarketCommands.Sites))).Select(s => s.Name)] : [],
            read ? [.. shown.Sizes.Where(s => nodes.Any(n => Placement.Serves(n, s, shown) && Placement.GivesPort(n, MarketCommands.AnyPort))).Select(s => s.Name)] : [],
            PlatformSettings.Value(pricesRead ? prices : [], PlatformSettings.JobsRelayGibPerOrder),
            read ? [.. shown.Sizes.Where(s => nodes.Any(n => Placement.Serves(n, s, shown) && Placement.GivesLand(n, true))).Select(s => s.Name)] : [],
            PlatformSettings.Value(pricesRead ? prices : [], PlatformSettings.StorageInputSeconds),
            size => read ? DownloadOf(size, shown, nodes) : null,
            size => read ? ImageMostOf(size, shown, nodes) : null), held, shown);
    }

    /// <summary>The range of the last speed tests of the nodes that are up and serve a size, and the oldest of them; null when none of them measured one. A range, since an order is for a size and never a node.</summary>
    private static (long Low, long High, DateTime MeasuredSince)? DownloadOf(Size size, Menu menu, IReadOnlyList<NodeRecord> nodes)
    {
        var measured = nodes.Where(n => n.State == NodeStates.Up && Placement.Serves(n, size, menu) && n.DownloadBytesPerSecond is not null && n.DownloadMeasuredAt is not null).ToList();
        return measured.Count == 0
            ? null
            : (measured.Min(n => n.DownloadBytesPerSecond!.Value), measured.Max(n => n.DownloadBytesPerSecond!.Value), measured.Min(n => n.DownloadMeasuredAt!.Value));
    }

    /// <summary>
    /// The largest image any node an order of a size can be placed on pulls now, in whole steps of <see cref="ImageMostStep"/>, so a renter
    /// reads no other account's image off a node's disk; null when none of them says, or one of them says no limit at all.
    /// </summary>
    private static long? ImageMostOf(Size size, Menu menu, IReadOnlyList<NodeRecord> nodes)
    {
        var said = nodes.Where(n => n.State == NodeStates.Up && !n.Draining && !NodeContract.Held(n) && Placement.Serves(n, size, menu)).Select(Placement.ImageMost).ToList();
        return said.Count == 0 || said.Any(most => most is null) ? null : said.Max() / ImageMostStep * ImageMostStep;
    }

    internal const long ImageMostStep = 5L * 1024 * 1024 * 1024;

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
                      "input_seconds": { "type": ["integer", "null"], "description": "storage.input_seconds: how long an order has from its placement to its start, for its node to pull the image and fetch its Inputs together. Nothing is billed in that time. Past it the order is placed on another node, and after its last attempt it ends at no charge. Fetching takes about the bytes over a size's download_bytes_per_second, so what cannot fit at its low cannot be relied on." },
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
