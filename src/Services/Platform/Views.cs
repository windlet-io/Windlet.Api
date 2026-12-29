using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// The wire shapes the UI and the agents read (Windlet.Ui's apiTypes, windlet-node's where they match): snake_case, no
/// other account's node on an order, the holder of a workload opaque to another account.
/// </summary>
public static class Views
{
    public static object Order(Order o) => Order(o, null);

    /// <summary>
    /// An order as get-orders shows it, with what it waits for while it is queued (Windlet.Ui#153); null once it is not, or where the caller did not work it out.
    /// What ran (its image, the args it was sent, Windlet.Ui#261, and the inputs it named) and who sent it are served as the read model holds them (Windlet.Ui#230), and the machine and card it
    /// was placed on when that node is the account's own (Windlet.Ui#233); another account's node, which only an order taken before Windlet.Ui#234 could
    /// have run on, stays opaque.
    /// </summary>
    public static object Order(Order o, IReadOnlyList<string>? waitsFor, DateTime? outputExpiresAt = null, long? queueWaitSeconds = null) => new
    {
        job = o.Job ?? o.Id,
        order = o.Id,
        cloud = o.Cloud,
        size = SizeOf(o),
        asked = o.Asked,
        name = o.Name,
        image = o.Image is { Length: > 0 } image ? image : null,
        args = o.Args,
        inputs = o.Inputs,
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
        gives_up_at = GivesUpAt(o, queueWaitSeconds),
        deadline_seconds = o.DeadlineSeconds,
        host_memory_bytes = o.HostMemoryBytes,
        network = o.Network ?? "none",
        port = o.Port,
        endpoint = o.ListeningAt is not null && o.Phase != OrderPhases.Ended ? o.Endpoint : null,
        land = o.Land,
        landed_count = o.LandedCount,
        exit_code = o.ExitCode,
        billed = Metered(o) is var (billedSeconds, billedCost) ? new { seconds = (long)billedSeconds, cost = billedCost, cause = o.MeteredCause } : null,
        landed_bytes = o.LandedBytes,
        landed_store = LandedStoreOf(o),
        output_state = o.Output,
        output_expires_at = o.OutputStore is null ? outputExpiresAt : null,
        output_store = OwnStoreOf(o),
        results_set_at = o.ResultsSetAt,
        results_bytes = o.ResultsBytes,
        node = OnOwnNode(o) ? o.Node : null,
        device = OnOwnNode(o) ? o.Device : null,
        receipt = Receipt(o)
    };

    /// <summary>Whether an order waits for a node: queued and placed on none, since a placed order reads queued until its node pulls.</summary>
    public static bool Waiting(Order o) => o.Phase == OrderPhases.Queued && o.NodeId is null;

    /// <summary>When a waiting order stops waiting and ends unplaced; null once it waits no more, or while the bound could not be read.</summary>
    public static DateTime? GivesUpAt(Order o, long? queueWaitSeconds) =>
        Waiting(o) && queueWaitSeconds is { } wait ? (o.RequeuedAt ?? o.QueuedAt).AddSeconds(wait) : null;

    /// <summary>The size an order taken before Windlet.Ui#234 by size names: none on any other, which names what it <c>asked</c> for instead.</summary>
    public static string? SizeOf(Order o) => o.Asked is null ? o.Size : null;

    /// <summary>
    /// An order's receipt: by one of the account's own cards, asked and offer own with the card's model; taken before Windlet.Ui#234 by size, the size,
    /// its price, the currency and the disk; by an offer or a filter (Windlet.Ui#141), what it asked for and
    /// the offers it accepts at the prices they had when it was queued, with the highest as its price, the one the cap holds, until its
    /// placement sets one (Windlet.Ui#142, Windlet.Ui#143). Placed on a node of its own account's, its price is 0 (Windlet.Ui#173).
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
    public static object Workload(Order o, string viewerAccount) => Workload(o, string.Equals(o.AccountId, viewerAccount, StringComparison.Ordinal));

    private static object Workload(Order o, bool own) => new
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
        image = own && o.Image is { Length: > 0 } image ? image : null,
        args = own ? o.Args : null,
        output_state = own ? o.Output : null,
        holder = own ? "self" : Opaque(o.AccountId)
    };

    /// <summary>Where an output in the account's own store is (Windlet.Ui#288): the store, the key, and the size and hash its node reported; null otherwise.</summary>
    private static object? OwnStoreOf(Order o) =>
        o.Output == OutputStates.Stored && o.OutputStore is { } own && Storage.OwnStore.Parse(own).Store is { } store
            ? new { url = store.Url, key = store.OutputKey(o.Id, o.OutputArchive ?? Storage.ObjectKeys.PlainArchiveName), bytes = o.OutputBytes, sha256 = o.OutputSha256 }
            : null;

    /// <summary>Where the files of /land are in the account's own store (Windlet.Ui#288): the store and the prefix they are under; null otherwise.</summary>
    public static object? LandedStoreOf(Order o) =>
        o.LandedStore is { } own && Storage.OwnStore.Parse(own).Store is { } store ? new { url = store.Url, prefix = store.LandedPrefix(o.Id) } : null;

    /// <summary>A node as its own account reads it.</summary>
    public static object Node(NodeRecord n, string? wantedBuild) => new
    {
        name = n.Name,
        correlation_id = n.Id,
        state = n.State,
        status = n.Status ?? NodeStatuses.Open,
        driver = n.Driver,
        build = n.Build,
        wanted_build = wantedBuild,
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
        settings_said = NodeSettings.Told(n)
    };

    /// <summary>
    /// What a node's readings give of get-node's node, as <see cref="Node"/> shows them with those readings joined in: told to the node's
    /// own account's streams (Windlet.Ui#160). Never its state or status, which facts move.
    /// </summary>
    public static JsonObject NodeReadingsView(NodeReadings r)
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
            wanted_build = r.WantedBuild,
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
            settings_said = NodeSettings.Told(n)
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
    /// What one job ran and costs: an ended order's metering when the market metered it (Windlet.Ui#94: its node ending it after its start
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

    /// <summary>What the account reads an ended order ended for: its reason, and when its node ended it after its start, in words that it was not the order's fault and was not billed (Windlet.Ui#94, decision 14).</summary>
    public const string NotBilled = "the node was at fault, not the order, so nothing was billed";

    public static string? ReasonOf(Order o) => o.MeteredCause == "node" ? (o.Reason is { Length: > 0 } reason ? $"{reason}; {NotBilled}" : NotBilled) : o.Reason;

    /// <summary>The seconds billed and the cost of an order the market metered at its end; null for one it did not.</summary>
    /// <summary>What a second of the order costs: nothing once it is placed on a node of its own account's, however it was ordered (Windlet.Ui#173), else its receipt's price.</summary>
    public static double ChargedPerSecond(Order o) => OnOwnNode(o) ? 0 : o.PricePerSecond;

    private static bool OnOwnNode(Order o) => o.NodeTenantId is { } nodeTenant && string.Equals(nodeTenant, o.AccountId, StringComparison.Ordinal);

    private static (double Seconds, double Cost)? Metered(Order o) =>
        o.BilledSeconds is { } seconds && o.BilledMillionths is { } millionths ? (seconds, millionths / 1_000_000d) : null;

    /// <summary>
    /// get-usage: each job from its start to its end (a running one up to now, never past it, whatever window is asked), at its
    /// receipt's price (for an order by an offer or a filter, the price of the offer it was placed as, named with its model;
    /// Windlet.Ui#143), factor 1, or by its metering once ended (a window that cuts the run takes its share of it); its cause;
    /// totals by currency; the cap, whose held counts a queued order by an offer or a filter at its highest accepted price and a
    /// placed one at its offer's. And the team view (Windlet.Ui#174): each of the account's own nodes, given with every order that ran on it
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

    /// <summary>
    /// The menu as get-menu answers it (Windlet.Ui#234): the account's own cards (own_models), what an order may ask of its box, how long its
    /// inputs may take, and that no order is charged, since every one runs on the account's own cards at no price; the currency stays, for the
    /// hidden cash.
    /// </summary>
    public static object MenuView(Menu menu, IReadOnlyList<string> sites, long relayGibPerOrder, long? inputSeconds, IReadOnlyList<object>? ownModels) => new
    {
        cloud = "windlet",
        charged = false,
        own_models = ownModels,
        currency = menu.Currency,
        max_disk_bytes = menu.MaxDiskBytes,
        job_network = new { sites },
        job_port = new { relay_gib_per_order = relayGibPerOrder },
        input_seconds = inputSeconds
    };
}
