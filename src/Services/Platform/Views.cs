using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// The wire shapes the UI and the agents read (Windlet.Ui's apiTypes, best-peer's where they match): snake_case, the
/// hardware never on an order, the holder of a workload opaque to another account.
/// </summary>
public static class Views
{
    public static object Order(Order o) => Order(o, null);

    /// <summary>
    /// An order as get-orders shows it, with what it waits for while it is queued (spec#272); null once it is not, or where the caller did not work it out.
    /// What ran (its image, never its args) and who sent it are served as the read model holds them (spec#369).
    /// </summary>
    public static object Order(Order o, IReadOnlyList<string>? waitsFor) => new
    {
        job = o.Job ?? o.Id,
        order = o.Id,
        cloud = o.Cloud,
        size = SizeOf(o),
        asked = o.Asked,
        image = o.Image is { Length: > 0 } image ? image : null,
        ordered_by = o.OrderedBy,
        ordered_by_kind = o.OrderedByKind,
        ordered_by_key = o.OrderedByKey,
        ordered_by_key_label = o.OrderedByKeyLabel,
        phase = o.Phase,
        attempt = o.Attempt,
        attempts = Attempts(o),
        queued_at = o.QueuedAt,
        started_at = o.StartedAt,
        ended_at = o.EndedAt,
        outcome = o.Outcome,
        reason = ReasonOf(o),
        waits_for = Waiting(o) ? waitsFor : null,
        deadline_seconds = o.DeadlineSeconds,
        network = o.Network ?? "none",
        port = o.Port,
        endpoint = o.ListeningAt is not null && o.Phase != OrderPhases.Ended ? o.Endpoint : null,
        land = o.Land,
        landed_count = o.LandedCount,
        exit_code = o.ExitCode,
        billed = Metered(o) is var (billedSeconds, billedCost) ? new { seconds = (long)billedSeconds, cost = billedCost, cause = o.MeteredCause } : null,
        landed_bytes = o.LandedBytes,
        output_state = o.Output,
        receipt = Receipt(o)
    };

    /// <summary>Whether an order waits for a node: queued and placed on none, since a placed order reads queued until its node pulls.</summary>
    public static bool Waiting(Order o) => o.Phase == OrderPhases.Queued && o.NodeId is null;

    /// <summary>The size an order names: none on an order by an offer or a filter (spec#252), which names what it <c>asked</c> for instead.</summary>
    public static string? SizeOf(Order o) => o.Asked is null ? o.Size : null;

    /// <summary>
    /// An order's receipt: by size, the size, its price, the currency and the disk; by an offer or a filter (spec#252), what it asked for and
    /// the offers it accepts at the prices they had when it was queued, with the highest as its price, the one the cap holds, until its
    /// placement sets one (spec#253, #254). Placed on a node of its own account's, its price is 0 (spec#293).
    /// </summary>
    public static object Receipt(Order o) => o.Asked is { } asked
        ? new
        {
            asked, accepted = o.Accepted.Select(a => new { offer = a.Offer, model = a.Model, price_per_second = OnOwnNode(o) ? 0 : a.PricePerSecond }).ToArray(), offer = o.Offer, model = o.Model,
            price_per_second = ChargedPerSecond(o), currency = o.Currency, disk_bytes = o.DiskBytes
        }
        : new { size = o.Size, price_per_second = ChargedPerSecond(o), currency = o.Currency, disk_bytes = o.DiskBytes };

    /// <summary>The attempts its nodes failed before this one, without the nodes: another account's node is opaque to the orderer.</summary>
    public static object[] Attempts(Order o) => o.Attempts.Select(a => (object)new { attempt = a.Attempt, reason = a.Reason, ended_at = a.EndedAt }).ToArray();

    /// <summary>An order as the node's operator sees it: with the node, the device and who holds it (self, or an opaque handle).</summary>
    public static object Workload(Order o, string viewerAccount) => new
    {
        job = o.Job ?? o.Id,
        order = o.Id,
        cloud = o.Cloud,
        size = SizeOf(o),
        asked = o.Asked,
        phase = o.Phase,
        attempt = o.Attempt,
        queued_at = o.QueuedAt,
        started_at = o.StartedAt,
        ended_at = o.EndedAt,
        outcome = o.Outcome,
        reason = ReasonOf(o),
        deadline_seconds = o.DeadlineSeconds,
        receipt = Receipt(o),
        node = o.Node,
        device = o.Device,
        holder = string.Equals(o.AccountId, viewerAccount, StringComparison.Ordinal) ? "self" : Opaque(o.AccountId)
    };

    /// <summary>A node as its own account reads it; <paramref name="livePlaced"/> the live placed orders, those on it holding its image room with their images (spec#287).</summary>
    public static object Node(NodeRecord n, Menu menu, IReadOnlyList<Order>? livePlaced = null) => new
    {
        name = n.Name,
        state = n.State,
        status = n.Status ?? NodeStatuses.Open,
        driver = n.Driver,
        build = n.Build,
        registered_at = n.RegisteredAt,
        observed_at = n.ObservedAt,
        idle_since = n.IdleSince,
        brought_on_by = n.BroughtOnBy,
        devices = n.Devices.DeepClone(),
        host_memory_bytes = n.HostMemoryBytes,
        draining = n.Draining,
        job_network = n.JobNetwork,
        job_port = n.JobPort,
        job_land = n.JobLand,
        contract = n.ObservedAt is null ? (int?)null : NodeContract.Of(n.Contract, n.Build),
        held = NodeContract.Why(n),
        failed_build = n.FailedBuild,
        image_bound_bytes = n.ImageBoundBytes,
        image_room_bytes = n.ImageRoomBytes,
        free_disk_bytes = n.FreeDiskBytes,
        download_bytes_per_second = n.DownloadBytesPerSecond,
        download_measured_at = n.DownloadMeasuredAt,
        settings_said = NodeSettings.Told(n),
        sizes = Sizes(n, menu, livePlaced),
        floors = Floors(n, menu, livePlaced)
    };

    /// <summary>Each size's node floors against the node's own figures (<see cref="Placement.Floors"/>, spec#287), on the host space.</summary>
    public static object[] Floors(NodeRecord n, Menu menu, IReadOnlyList<Order>? livePlaced = null) => Placement.Floors(n, menu, livePlaced).Select(f => (object)new
    {
        size = f.Size,
        met = f.Met,
        floors = f.Floors.Select(x => new { floor = x.Floor, needs = x.Needs, has = x.Has, met = x.Met }).ToArray()
    }).ToArray();

    /// <summary>What each device of a node is sold as and what stops the next size (<see cref="Placement.Sizes"/>), on the host space and the fleet's.</summary>
    public static object[] Sizes(NodeRecord n, Menu menu, IReadOnlyList<Order>? livePlaced = null) => Placement.Sizes(n, menu, livePlaced).Select(d => (object)new
    {
        device = d.Device,
        device_name = d.Name,
        offer = d.Offer,
        sells_as = d.SellsAs,
        next = d.Next is { } next ? new
        {
            size = next.Size,
            stopped_by = next.StoppedBy.Select(s => new { floor = s.Floor, needs_bytes = s.NeedsBytes, has_bytes = s.HasBytes, needs_compute = s.NeedsCompute, has_compute = s.HasCompute }).ToArray()
        } : null
    }).ToArray();

    /// <summary>
    /// What a node's readings give of get-node's node, as <see cref="Node"/> shows them with those readings joined in, the sizes by
    /// <paramref name="menu"/>: told to the node's own account's streams (spec#280). Never its state or status, which facts move.
    /// </summary>
    public static JsonObject NodeReadingsView(NodeReadings r, Menu menu, IReadOnlyList<Order>? livePlaced = null)
    {
        var n = new NodeRecord
        {
            Id = r.NodeId,
            Name = r.Node,
            AccountId = r.TenantId,
            Driver = r.Driver,
            ObservedAt = DateTime.SpecifyKind(r.ReceivedAt, DateTimeKind.Utc),
            Devices = (JsonArray)r.Devices.DeepClone(),
            HostMemoryBytes = r.HostMemoryBytes,
            Build = r.Build,
            FreeDiskBytes = r.FreeDiskBytes,
            ImageBoundBytes = r.ImageBoundBytes,
            ImageRoomBytes = r.ImageRoomBytes,
            DownloadBytesPerSecond = r.DownloadBytesPerSecond,
            DownloadMeasuredAt = r.DownloadMeasuredAt,
            Draining = r.Draining,
            JobNetwork = r.JobNetwork,
            JobPort = r.JobPort,
            JobLand = r.JobLand,
            Contract = r.Contract,
            FailedBuild = r.FailedBuild,
            SettingsSaid = r.Settings
        };
        return (JsonObject)JsonSerializer.SerializeToNode(new
        {
            node = n.Name,
            driver = n.Driver,
            build = n.Build,
            observed_at = n.ObservedAt,
            devices = n.Devices,
            host_memory_bytes = n.HostMemoryBytes,
            draining = n.Draining,
            job_network = n.JobNetwork,
            job_port = n.JobPort,
            job_land = n.JobLand,
            contract = NodeContract.Of(n.Contract, n.Build),
            held = NodeContract.Why(n),
            failed_build = n.FailedBuild,
            image_bound_bytes = n.ImageBoundBytes,
            image_room_bytes = n.ImageRoomBytes,
            free_disk_bytes = n.FreeDiskBytes,
            download_bytes_per_second = n.DownloadBytesPerSecond,
            download_measured_at = n.DownloadMeasuredAt,
            settings_said = NodeSettings.Told(n),
            sizes = Sizes(n, menu, livePlaced),
            floors = Floors(n, menu, livePlaced)
        })!;
    }

    /// <summary>An order as the administrators read it on its node: who ordered it, what it runs and how it ended; never its arguments.</summary>
    public static object FleetJob(Order o) => new
    {
        order = o.Id,
        account = o.AccountId,
        size = SizeOf(o),
        asked = o.Asked,
        phase = o.Phase,
        device = o.Device,
        image = o.Image,
        queued_at = o.QueuedAt,
        placed_at = o.PlacedAt,
        started_at = o.StartedAt,
        ended_at = o.EndedAt,
        outcome = o.Outcome,
        reason = o.Reason
    };

    /// <summary>The node's key as the administrators read it: its label and dates, never its hash; null for a node that never held one.</summary>
    public static object? FleetKey(NodeRecord n) =>
        n.KeyHash is null && n.KeyRevokedAt is null
            ? null
            : new { label = n.KeyLabel ?? n.Name, created_at = n.KeyCreatedAt ?? n.RegisteredAt, last_used_at = LastUsed(n), revoked_at = n.KeyRevokedAt };

    /// <summary>A node's key is used by the node's reports: its last one recorded (to the market's readings bound), once the key was issued.</summary>
    private static DateTime? LastUsed(NodeRecord n) => n.ObservedAt is { } seen && seen >= (n.KeyCreatedAt ?? n.RegisteredAt) ? seen : null;

    private static object? Billing(BillingIdentity? b) => b is null ? null : new
    {
        legal_name = b.LegalName, registration_number = b.RegistrationNumber, address_lines = b.AddressLines,
        country = b.Country, postal_code = b.PostalCode, state = b.State, billing_email = b.BillingEmail, set_at = b.SetAt
    };

    public static object Account(Account a, string? role = null, IReadOnlyList<WorkspaceMember>? workspaces = null, IReadOnlyDictionary<string, DateTime>? keyUses = null)
    {
        var keys = new List<object>();
        foreach (var k in a.AgentKeys)
            keys.Add(new { id = k.Id, label = k.Label is { Length: > 0 } ? k.Label : k.Id, kind = "agent", created_at = k.CreatedAt, last_used_at = keyUses?.GetValueOrDefault(Windlet.Contracts.Model.Platform.Account.UseIdOf(k.Hash)) is { } used && used != default ? used : (DateTime?)null });
        foreach (var n in a.Nodes.Where(n => n.KeyHash is { Length: > 0 }))
            keys.Add(new { label = n.Name, kind = "node", node = n.Name, created_at = n.KeyCreatedAt ?? n.RegisteredAt, last_used_at = LastUsed(n) });
        return new
        {
            account_id = a.Id,
            created_at = a.CreatedAt,
            email = a.Email,
            kind = a.Kind,
            name = a.Name,
            billing_identity = Billing(a.Billing),
            owner_id = a.OwnerId,
            role,
            last_use_known = keyUses is not null,
            workspaces = (workspaces ?? []).OrderBy(m => m.JoinedAt).Select(m => new { workspace_id = m.WorkspaceId, name = m.WorkspaceName, role = m.Role }).ToArray(),
            keys
        };
    }

    /// <summary>
    /// What one job ran and costs: an ended order's metering when the market metered it (spec#201: its node ending it after its start
    /// bills nothing); otherwise from its start to its end (a running one up to now), at its receipt's price, factor 1 (a job has
    /// its device to itself). Not started: nothing.
    /// </summary>
    public static (double Seconds, double Cost) Billed(Order o, DateTime now)
    {
        if (Metered(o) is { } metered) return metered;
        if (o.StartedAt is not { } started) return (0, 0);
        var seconds = Math.Max(0, ((o.EndedAt ?? now) - started).TotalSeconds);
        return (seconds, Math.Round(seconds * ChargedPerSecond(o), 6));
    }

    /// <summary>What the account reads an ended order ended for: its reason, and when its node ended it after its start, in words that it was not the order's fault and was not billed (spec#201, decision 14).</summary>
    public const string NotBilled = "the node was at fault, not the order, so nothing was billed";

    public static string? ReasonOf(Order o) => o.MeteredCause == "node" ? (o.Reason is { Length: > 0 } reason ? $"{reason}; {NotBilled}" : NotBilled) : o.Reason;

    /// <summary>The seconds billed and the cost of an order the market metered at its end; null for one it did not.</summary>
    /// <summary>What a second of the order costs: nothing once it is placed on a node of its own account's, however it was ordered (spec#293), else its receipt's price.</summary>
    public static double ChargedPerSecond(Order o) => OnOwnNode(o) ? 0 : o.PricePerSecond;

    private static bool OnOwnNode(Order o) => o.NodeTenantId is { } nodeTenant && string.Equals(nodeTenant, o.AccountId, StringComparison.Ordinal);

    private static (double Seconds, double Cost)? Metered(Order o) =>
        o.BilledSeconds is { } seconds && o.BilledMillionths is { } millionths ? (seconds, millionths / 1_000_000d) : null;

    /// <summary>
    /// get-usage: each job from its start to its end (a running one up to now, never past it, whatever window is asked), at its
    /// receipt's price (for an order by an offer or a filter, the price of the offer it was placed as, named with its model;
    /// spec#254), factor 1, or by its metering once ended (a window that cuts the run takes its share of it); its cause;
    /// totals by currency; the cap, whose held counts a queued order by an offer or a filter at its highest accepted price and a
    /// placed one at its offer's. And the team view (spec#294): each of the account's own nodes, given with every order that ran on it
    /// whoever's (<paramref name="own"/>; null when they could not be read), with each card's run time in the window from those orders
    /// (the facts, never readings; the cards themselves as the node last reported them) and, for a window with a from, the share of it
    /// each card was busy; and each member, as the workspace lists them (<paramref name="emails"/>; null when they could not be read),
    /// with the run time and cost of their jobs, a person on a page apart from their agent.
    /// </summary>
    public static object Usage(IEnumerable<Order> orders, DateTime? from, DateTime to, DateTime now, double capAmount, string currency,
        IReadOnlyList<(NodeRecord Node, IReadOnlyList<Order> Ran)>? own = null, IReadOnlyDictionary<string, string?>? emails = null)
    {
        if (to > now) to = now;
        var jobs = new List<object>();
        var byMember = new Dictionary<(string Member, string Kind, string Key), (double Seconds, double Cost, int Jobs, string? Label)>();
        var totalSeconds = 0d;
        var totalCost = 0d;
        var spent = 0d;
        var held = 0d;
        foreach (var o in orders)
        {
            if (o.StartedAt is not { } started)
            {
                if (o.IsLive && o.DeadlineSeconds is { } d) held += d * ChargedPerSecond(o);
                continue;
            }
            var ended = o.EndedAt ?? now;
            var (wholeSeconds, wholeCost) = Billed(o, now);
            spent += Metered(o) is null ? wholeSeconds * ChargedPerSecond(o) : wholeCost;
            var holds = o.IsLive && o.DeadlineSeconds is { } deadline ? Math.Max(0, deadline - wholeSeconds) * ChargedPerSecond(o) : 0d;
            held += holds;

            var clipFrom = from is { } f && f > started ? f : started;
            var clipTo = ended < to ? ended : to;
            if (clipTo <= clipFrom) continue;
            var seconds = (clipTo - clipFrom).TotalSeconds;
            var cost = Math.Round(seconds * ChargedPerSecond(o), 6);
            if (Metered(o) is var (meteredSeconds, meteredCost))
            {
                var share = (ended - started).TotalSeconds is > 0 and var ran ? seconds / ran : 1;
                seconds = Math.Round(meteredSeconds * share, 6);
                cost = Math.Round(meteredCost * share, 6);
            }
            totalSeconds += seconds;
            totalCost += cost;
            var busy = (clipTo - clipFrom).TotalSeconds;
            var keyed = o.OrderedByKind == CommandSender.Agent ? o.OrderedByKey : null;
            var keyLabel = keyed is null ? null : o.OrderedByKeyLabel is { Length: > 0 } named ? named : keyed;
            var who = (o.OrderedBy ?? "", o.OrderedByKind ?? "", keyed ?? "");
            var was = byMember.GetValueOrDefault(who);
            byMember[who] = (was.Seconds + busy, was.Cost + cost, was.Jobs + 1, was.Label ?? keyLabel);
            jobs.Add(new
            {
                job = o.Job ?? o.Id,
                order = o.Id,
                ordered_by = o.OrderedBy,
                ordered_by_kind = o.OrderedByKind,
                ordered_by_key = keyed,
                ordered_by_key_label = keyLabel,
                cloud = o.Cloud,
                peer = (string?)null,
                size = SizeOf(o),
                asked = o.Asked,
                offer = o.Offer,
                model = o.Model,
                currency = o.Currency,
                started = clipFrom,
                ended = o.EndedAt is null ? null : (DateTime?)clipTo,
                running = o.IsLive,
                end_inferred = o.Outcome == OrderOutcomes.Lost,
                cause = o.MeteredCause,
                seconds,
                factor = 1,
                cost,
                held = Math.Round(holds, 6),
                intervals = new[] { new { from = clipFrom, to = clipTo, seconds, price_per_second = ChargedPerSecond(o), factor = 1, cost } }
            });
        }
        double? window = from is { } start ? Math.Max(0, (to - start).TotalSeconds) : null;
        double? Share(double busy) => window is { } w ? (w > 0 ? Math.Round(busy / w, 4) : 0) : null;
        var nodes = own?.Select(n =>
            {
                var ran = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var o in n.Ran)
                {
                    if (o.StartedAt is not { } started) continue;
                    var clipFrom = from is { } f && f > started ? f : started;
                    var clipTo = (o.EndedAt ?? now) < to ? o.EndedAt ?? now : to;
                    if (clipTo > clipFrom) ran[o.Device ?? ""] = ran.GetValueOrDefault(o.Device ?? "") + (clipTo - clipFrom).TotalSeconds;
                }
                var reported = n.Node.Devices.OfType<System.Text.Json.Nodes.JsonObject>().Select(d => (Id: d["id"]?.GetValue<string>() ?? "", Model: d["name"]?.GetValue<string>())).ToList();
                var cards = reported.Concat(ran.Keys.Where(id => reported.All(c => c.Id != id)).Select(id => (Id: id, Model: (string?)null)))
                    .Select(c => new { device = c.Id is { Length: > 0 } ? c.Id : null, model = c.Model, seconds = Math.Round(ran.GetValueOrDefault(c.Id), 3), busy_share = Share(ran.GetValueOrDefault(c.Id)) }).ToArray();
                return (Retired: n.Node.Status == NodeStatuses.Retired, Ran: ran.Count > 0, View: new { node = n.Node.Name, seconds = Math.Round(ran.Values.Sum(), 3), gpus = cards });
            })
            .Where(n => !n.Retired || n.Ran).Select(n => n.View).OrderBy(n => n.node, StringComparer.Ordinal).ToArray();
        var members = byMember.OrderByDescending(m => m.Value.Seconds).ThenBy(m => m.Key.Member, StringComparer.Ordinal).ThenBy(m => m.Key.Key, StringComparer.Ordinal)
            .Select(m => new
            {
                member_id = m.Key.Member is { Length: > 0 } id ? id : null,
                email = m.Key.Member is { Length: > 0 } named ? emails?.GetValueOrDefault(named) : null,
                kind = m.Key.Kind is { Length: > 0 } kind ? kind : null,
                key = m.Key.Key is { Length: > 0 } key ? key : null,
                key_label = m.Key.Key is { Length: > 0 } ? m.Value.Label : null,
                seconds = Math.Round(m.Value.Seconds, 3),
                cost = Math.Round(m.Value.Cost, 6),
                jobs = m.Value.Jobs
            }).ToArray();
        return new
        {
            from,
            to,
            jobs,
            totals = new[] { new { currency, seconds = totalSeconds, cost = Math.Round(totalCost, 6) } },
            cap = new { amount = capAmount, currency, spent = Math.Round(spent, 6), held = Math.Round(held, 6) },
            window_seconds = window is { } w ? Math.Round(w, 3) : (double?)null,
            nodes,
            members
        };
    }

    /// <summary>Another account's handle on a shared node: eight characters of a hash, never the account id.</summary>
    public static string Opaque(string accountId) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("holder:" + accountId)))[..8].ToLowerInvariant();

    /// <summary>The offers and the filters a node giving one of run-job's Network, Port or Land serves now, by their ids.</summary>
    public sealed record Served(IReadOnlyList<string> Offers, IReadOnlyList<string> Filters)
    {
        public static readonly Served None = new([], []);
    }

    /// <summary>
    /// The menu as get-menu answers it: each size, whether some device could hold it, whether one has room now, and the share of the
    /// devices serving it that are free (null when it is not offered). The counts themselves only when <paramref name="counts"/>: the
    /// public surface never tells how many devices the platform has (behavioralstate/spec#187). While nothing is <paramref name="charged"/>,
    /// every price is 0, so no reader sees a price beside it (spec#318); the currency stays, for the administrators' prices.
    /// </summary>
    public static object MenuView(Menu menu, Func<Size, (bool Offered, bool AvailableNow, int Devices, int Free)> room, bool counts, IReadOnlyList<string> sites, IReadOnlyList<string> sizesWithNetwork, IReadOnlyList<string> sizesWithPort, long relayGibPerOrder, IReadOnlyList<string> sizesThatLand, long? inputSeconds = null, Func<Size, (long Low, long High, DateTime MeasuredSince)?>? download = null, Func<Size, long?>? imageMost = null, Func<Size, IReadOnlyList<string>>? shortOf = null, Func<Size, long?>? diskMost = null, Served? network = null, Served? port = null, Served? land = null, IReadOnlyList<object>? ownModels = null, bool charged = true) => new
    {
        cloud = "windlet",
        charged,
        own_models = ownModels,
        currency = menu.Sizes.Count == 0 && menu.Offers.Count == 0 ? null : menu.Currency,
        max_disk_bytes = menu.MaxDiskBytes,
        extra_disk_price_per_gib_second = charged ? menu.ExtraDiskPricePerGibSecond : menu.ExtraDiskPricePerGibSecond is null ? null : 0,
        job_network = new { sites, sizes = sizesWithNetwork, offers = (network ?? Served.None).Offers, filters = (network ?? Served.None).Filters },
        job_port = new { sizes = sizesWithPort, offers = (port ?? Served.None).Offers, filters = (port ?? Served.None).Filters, relay_gib_per_order = relayGibPerOrder },
        job_land = new { sizes = sizesThatLand, offers = (land ?? Served.None).Offers, filters = (land ?? Served.None).Filters },
        input_seconds = inputSeconds,
        sizes = menu.Sizes.Select(s =>
        {
            var (offered, available, devices, free) = room(s);
            var view = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(s, Menu.Json)) as JsonObject ?? new JsonObject();
            if (!charged) view["price_per_second"] = 0;
            view["offered"] = offered;
            view["available_now"] = available;
            view["free_share"] = offered ? (devices == 0 ? 0 : Math.Round((double)free / devices, 4)) : null;
            view["short_of"] = new JsonArray([.. (shortOf?.Invoke(s) ?? []).Select(reason => (JsonNode?)reason)]);
            view["download_bytes_per_second"] = download?.Invoke(s) is { } rate
                ? new JsonObject { ["low"] = rate.Low, ["high"] = rate.High, ["measured_since"] = rate.MeasuredSince.ToUniversalTime().ToString("O") }
                : null;
            if (counts)
            {
                view["image_most_bytes"] = imageMost?.Invoke(s);
                view["disk_most_bytes"] = diskMost?.Invoke(s);
                view["devices"] = devices;
                view["devices_free"] = free;
            }
            return view;
        }).ToArray(),
        offers = menu.Offers.Select(o =>
        {
            var (offered, available, devices, free) = room(o.Floors);
            var view = new JsonObject
            {
                ["id"] = o.Id,
                ["model"] = o.Model,
                ["title"] = o.Title,
                ["description"] = o.Description,
                ["memory_bytes"] = o.MemoryBytes,
                ["compute"] = ComputeView(o.Compute),
                ["host_memory_bytes"] = o.HostMemoryBytes,
                ["disk_bytes"] = o.DiskBytes,
                ["image_room_floor_bytes"] = o.ImageRoomFloorBytes,
                ["download_floor_bytes_per_second"] = o.DownloadFloorBytesPerSecond,
                ["price_per_second"] = charged ? o.PricePerSecond : 0,
                ["price_per_hour"] = charged ? PerHour(o.PricePerSecond) : 0
            };
            Room(view, offered, available, devices, free, shortOf?.Invoke(o.Floors) ?? [], counts);
            if (counts)
            {
                view["image_most_bytes"] = imageMost?.Invoke(o.Floors);
                view["disk_most_bytes"] = diskMost?.Invoke(o.Floors);
            }
            return view;
        }).ToArray(),
        filters = menu.Filters.Select(f =>
        {
            var accepted = menu.Accepts(f);
            // By what an order of the filter is placed by, as market-pm places it (spec#268): its own floors, its card one an accepted offer
            // names. Each card counts once, and a node's free cards are capped by the jobs its shared host memory and disk hold of these floors.
            var floors = menu.FloorsOf(f);
            var (offered, available, devices, free) = room(floors);
            IReadOnlyList<string> reasons = available || !offered ? [] : shortOf?.Invoke(floors) ?? [];
            var view = new JsonObject
            {
                ["id"] = f.Id,
                ["description"] = f.Description,
                ["memory_bytes"] = f.MemoryBytes,
                ["compute"] = ComputeView(f.Compute),
                ["host_memory_bytes"] = f.HostMemoryBytes,
                ["disk_bytes"] = f.DiskBytes,
                ["image_room_floor_bytes"] = floors.ImageRoomFloorBytes,
                ["download_floor_bytes_per_second"] = floors.DownloadFloorBytesPerSecond,
                ["offers"] = new JsonArray([.. accepted.Select(o => (JsonNode?)o.Id)]),
                ["price_per_second"] = accepted.Count == 0 ? null : charged ? new JsonObject { ["low"] = accepted.Min(o => o.PricePerSecond), ["high"] = accepted.Max(o => o.PricePerSecond) } : new JsonObject { ["low"] = 0, ["high"] = 0 },
                ["price_per_hour"] = accepted.Count == 0 ? null : charged ? new JsonObject { ["low"] = PerHour(accepted.Min(o => o.PricePerSecond)), ["high"] = PerHour(accepted.Max(o => o.PricePerSecond)) } : new JsonObject { ["low"] = 0, ["high"] = 0 }
            };
            Room(view, offered, available, devices, free, reasons, counts);
            if (counts)
            {
                view["image_most_bytes"] = imageMost?.Invoke(floors);
                view["disk_most_bytes"] = diskMost?.Invoke(floors);
            }
            return view;
        }).ToArray()
    };

    private static JsonObject ComputeView(Compute compute) => new() { ["api"] = compute.Api, ["version"] = compute.Version };

    /// <summary>A price per second as an hour of it costs, what the catalogue shows; billing stays by the second.</summary>
    private static double PerHour(double perSecond) => Math.Round(perSecond * 3600, 6);

    /// <summary>
    /// An offer's or a filter's room, told as a size's is: offered, available now, free_share and short_of for anyone, the counts only for a
    /// caller a door authenticated (behavioralstate/spec#187). A filter's room is counted by <see cref="Menu.FloorsOf"/>, what its orders
    /// are placed by (spec#268), as a size's is by its floors.
    /// </summary>
    private static void Room(JsonObject view, bool offered, bool available, int devices, int free, IReadOnlyList<string> shortOf, bool counts)
    {
        view["offered"] = offered;
        view["available_now"] = available;
        view["free_share"] = offered ? (devices == 0 ? 0 : Math.Round((double)free / devices, 4)) : null;
        view["short_of"] = new JsonArray([.. shortOf.Select(reason => (JsonNode?)reason)]);
        if (counts)
        {
            view["devices"] = devices;
            view["devices_free"] = free;
        }
    }
}
