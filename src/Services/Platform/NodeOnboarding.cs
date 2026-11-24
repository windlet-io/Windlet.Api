using System.Text.Json.Nodes;

namespace Windlet.Services.Platform;

/// <summary>
/// A node's onboarding as whoever sent onboard-node receives it once (spec#129, spec#292): the machine's startup script, holding the one-time token
/// and where the node joins. The edge keeps only the token's hash; the script is shown in the 201 of onboard-node and never again.
/// The machine runs it as its user-data, makes its own key, and claims the onboarding with the token and the key's hash
/// (<c>POST /api/best/auth/node-onboarding</c>): its key never leaves it.
/// </summary>
public static class NodeOnboarding
{
    public const string ClaimPath = "/api/best/auth/node-onboarding";

    /// <summary>Windlet.Node's installer: it installs the latest signed build and runs it as the windlet-node service.</summary>
    public const string Installer = "https://erske.upcloudobjects.com/windlet-releases/windlet-node/install.sh";

    /// <summary>What a machine needs for the startup script to install the node and join.</summary>
    public const string Needs = "Linux on x86_64 with systemd (glibc 2.35 and Linux 5.8 or later, as Ubuntu 22.04 has), an NVIDIA driver, Docker with the NVIDIA container runtime, and curl, openssl and mkfs.ext4 (e2fsprogs), and the disk and the memory answer.needs gives (memory_gib, as /proc/meminfo's MemTotal counts it, so a machine sold as that many GB has less: 8 GiB stay with the host and the rest is the jobs'; for an account's own cards, the first entry, it is the host's and one job's, market.own_job_memory_bytes) for the offers its cards sell as, which onboard-node's answer works out from the menu, so send it before the machine is chosen (the system, its images and its orders' disks share one disk, and 50 GiB of it stay free while an image is pulled, before the order's disk is made)";
    private const string TokenField = "onboarding_token";
    private const string NeedsField = "needs";
    private const string OpensField = "opens_on_claim";

    /// <summary>What the system, Docker and the NVIDIA runtime take of a machine's disk, with room to spare: the node of spec#272 reported 144 GiB free on a 200 GB (186 GiB) disk.</summary>
    public const long SystemGiB = 50;

    /// <summary>What a node keeps free on its engine's disk while it pulls when its env names nothing: Windlet.Node's WINDLET_DISK_FLOOR default.</summary>
    public const long DefaultDiskFloorGiB = 50;

    /// <summary>What a fleet machine keeps of its host memory for itself; its jobs share the rest, since it runs nothing but the node.</summary>
    public const int ReservedGiB = 8;

    /// <summary>What onboard-node answers, held until the door writes it into the 201 with where the node joins.</summary>
    public static JsonObject Pending(string account, string node, string token, DateTime expiresAt, OwnerSettings? owner = null, JsonArray? needs = null, bool opensOnClaim = false) => new()
    {
        ["node"] = node,
        ["account"] = account,
        ["expires_at"] = expiresAt.ToString("O"),
        [TokenField] = token,
        [nameof(OwnerSettings.DiskFloorGiB)] = owner?.DiskFloorGiB,
        [nameof(OwnerSettings.ImageBoundGiB)] = owner?.ImageBoundGiB,
        [nameof(OwnerSettings.JobMemoryGiB)] = owner?.JobMemoryGiB,
        [NeedsField] = needs ?? [],
        [OpensField] = opensOnClaim
    };

    public static bool IsPending(JsonObject answer) => answer[TokenField] is not null;

    /// <summary>A node's owner settings its startup script writes, each in GiB; left out, the node's own default, and for job memory the machine's less <see cref="ReservedGiB"/>.</summary>
    public sealed record OwnerSettings(long? DiskFloorGiB, long? ImageBoundGiB, long? JobMemoryGiB);

    /// <summary>The image bound a node pulls to when its env names none: Windlet.Node's WINDLET_IMAGE_BOUND default.</summary>
    public const long DefaultImageBoundGiB = 25;

    /// <summary>
    /// What a machine needs for a node to take each offer's orders with no DiskBytes past the offer's own (spec#272), from the menu as the
    /// settings hold it: its disk (<see cref="SystemGiB"/>, the offer's image room floor, and the larger of the disk floor and the offer's disk:
    /// Windlet.Node holds the floor only while it pulls, and makes the order's disk after the pull, beside the image), its memory (the offer's host memory for the jobs and <see cref="ReservedGiB"/> for the host), the image
    /// bound its node must pull to, and the link it must measure. In whole GiB, rounded up. For a node on an account (<paramref name="ownCards"/>),
    /// first what the account's own cards need, whatever the card (spec#310): an order by Model holds no image room or link floor, so its disk is
    /// the system's, the images it holds up to the image bound the script writes, and the larger of the disk floor and market.own_disk_bytes, and
    /// its memory the host's and what each job holds (market.own_job_memory_bytes, spec#312). The fleet's node takes no order by Model, so it has no such entry.
    /// </summary>
    public static JsonArray NeedsOf(Menu shown, OwnerSettings owner, bool ownCards = false)
    {
        static long Gib(long? bytes) => ((bytes ?? 0) + (1L << 30) - 1) >> 30;
        var floor = owner.DiskFloorGiB ?? DefaultDiskFloorGiB;
        var bound = owner.ImageBoundGiB ?? DefaultImageBoundGiB;
        var job = Gib(shown.OwnJobMemoryBytes);
        JsonNode own = new JsonObject
        {
            ["offer"] = Placement.OwnOffer,
            ["model"] = null,
            ["disk_gib"] = SystemGiB + bound + Math.Max(floor, Gib(shown.OwnDiskBytes)),
            ["memory_gib"] = ReservedGiB + job,
            ["job_memory_gib"] = job,
            ["image_bound_gib"] = bound,
            ["link_bytes_per_second"] = null
        };
        var offers = shown.Offers.Select(o => (JsonNode)new JsonObject
        {
            ["offer"] = o.Id,
            ["model"] = o.Model,
            ["disk_gib"] = SystemGiB + Gib(o.ImageRoomFloorBytes) + Math.Max(floor, Gib(o.DiskBytes)),
            ["memory_gib"] = Gib(o.HostMemoryBytes) + ReservedGiB,
            ["job_memory_gib"] = Gib(o.HostMemoryBytes),
            ["image_bound_gib"] = Gib(o.ImageRoomFloorBytes),
            ["link_bytes_per_second"] = o.DownloadFloorBytesPerSecond
        });
        return ownCards ? [own, .. offers] : [.. offers];
    }

    /// <summary>The offers, the account's own cards among them, whose needs what the script writes cannot meet, whatever the machine: an image bound or a job memory named under theirs.</summary>
    private static string Short(JsonArray needs, OwnerSettings owner)
    {
        var bound = owner.ImageBoundGiB ?? DefaultImageBoundGiB;
        var unbound = needs.OfType<JsonObject>().Where(n => (string?)n["offer"] != Placement.OwnOffer && (long)n["image_bound_gib"]! > bound).Select(n => $"{n["offer"]} ({n["image_bound_gib"]} GiB)").ToList();
        var unmemoried = owner.JobMemoryGiB is { } job ? needs.OfType<JsonObject>().Where(n => (string?)n["offer"] != Placement.OwnOffer && (long)n["job_memory_gib"]! > job).Select(n => $"{n["offer"]} ({n["job_memory_gib"]} GiB)").ToList() : [];
        var ownJob = needs.OfType<JsonObject>().FirstOrDefault(n => (string?)n["offer"] == Placement.OwnOffer)?["job_memory_gib"] is JsonValue v ? v.GetValue<long>() : 0;
        return (unbound.Count == 0 ? "" : $" With the image bound this script sets, {bound} GiB{(owner.ImageBoundGiB is null ? " (the node's default)" : "")}, the node sells none of {string.Join(", ", unbound)}: send onboard-node again with ImageBoundGiB of at least the largest of those for them.")
            + (unmemoried.Count == 0 ? "" : $" With JobMemoryGiB {owner.JobMemoryGiB}, it sells none of {string.Join(", ", unmemoried)}.")
            + (owner.JobMemoryGiB is { } pool && pool < ownJob ? $" With JobMemoryGiB {pool}, the account's own cards take no run-job Model order, each of whose jobs holds {ownJob} GiB (market.own_job_memory_bytes): send onboard-node again with JobMemoryGiB of at least {ownJob}." : "");
    }

    /// <summary>The 201's answer: the startup script with the token in it, and when the token stops working. The token is in the script alone.</summary>
    public static JsonObject Answer(JsonObject pending, string origin)
    {
        var node = (string)pending["node"]!;
        var account = (string)pending["account"]!;
        var expiresAt = (string)pending["expires_at"]!;
        var owner = new OwnerSettings(
            (long?)pending[nameof(OwnerSettings.DiskFloorGiB)],
            (long?)pending[nameof(OwnerSettings.ImageBoundGiB)],
            (long?)pending[nameof(OwnerSettings.JobMemoryGiB)]);
        var needs = pending[NeedsField] as JsonArray ?? [];
        var ownNeed = needs.OfType<JsonObject>().FirstOrDefault(n => (string?)n["offer"] == Placement.OwnOffer);
        var ownCards = ownNeed is not null;
        return new JsonObject
        {
            ["node"] = node,
            ["expires_at"] = expiresAt,
            ["needs"] = needs.DeepClone(),
            ["startup_script"] = Script(origin, account, node, (string)pending[TokenField]!, expiresAt, owner),
            ["note"] = $"Give startup_script to the machine as its user-data (or run it as root on the machine) before {expiresAt}; it works once. It holds a secret: keep it where only you can read it, never in a message or any output. It installs windlet-node from {Installer} and starts it as the windlet-node service, its jobs sharing {(owner.JobMemoryGiB is { } shared ? $"{shared} GiB of the machine's memory" : $"the machine's memory less {ReservedGiB} GiB")}; the machine needs {Needs}.{(owner is { DiskFloorGiB: null, ImageBoundGiB: null, JobMemoryGiB: null } ? "" : " What this command named replaces those defaults in the script.")} {Offers} needs says, for each offer on the menu, the machine a node needs to take its orders with no DiskBytes past the offer's own: disk_gib (the system's {SystemGiB} GiB, the offer's image room, and the larger of the disk floor and the offer's disk, since the floor is held only while the image is pulled and the order's disk is made after it, all on one disk), memory_gib as MemTotal counts it (job_memory_gib for its jobs and {ReservedGiB} GiB for the host), image_bound_gib, the least image bound its node pulls to, and link_bytes_per_second, the least its link must measure to the registry; an image_bound_gib or job_memory_gib of 0, or a null link_bytes_per_second, is no floor, so any machine meets it; a card sells as its model's offer, so choose the machine by its card's.{(ownCards ? $" The first entry, offer own with no model, is what any card of the account's own needs for run-job's Model orders, whatever its model, the catalogue's or not: the images it holds up to the image bound this script writes ({owner.ImageBoundGiB ?? DefaultImageBoundGiB} GiB: an own order's image larger than it waits, saying image, until set-node-setting raises image_bound_bytes, as io.windlet.workflows.change-a-node-setting leads), the disk such an order takes (market.own_disk_bytes, unless its DiskBytes names another) and memory_gib for one job at a time: each holds {ownNeed?["job_memory_gib"]} GiB of the jobs' memory (market.own_job_memory_bytes), so the jobs run at once on the machine are as many as that memory holds." : "")}{Short(needs, owner)} It is for the machine's first boot: run again on a running node, it rewrites /etc/windlet-node/env and restarts the node, ending its orders. {((bool)pending[OpensField]! ? "get-node shows it onboarding until the machine has claimed it, then open, and it takes this account's orders from then on: there is nothing more to send." : "get-fleet-node shows the node onboarded once the machine has claimed it; then open it with open-node.")}"
        };
    }

    /// <summary>What the node the script makes offers orders (spec#272): it turns WINDLET_JOB_NETWORK on.</summary>
    public const string Offers = "The script turns WINDLET_JOB_NETWORK on, so the node offers orders a network (on Docker 26 or later) and, while its tunnel to the gateway is up, a port, and lands results while it makes disks; the node's job_network, job_port and job_land in get-node, or get-fleet-node on the administrators' lane, say what it offers.";

    public static string Script(string origin, string account, string node, string token, string expiresAt, OwnerSettings? owner = null) => $"""
        #!/bin/sh
        # Windlet: installs windlet-node and onboards this machine as node {node}. The token below works once, until {expiresAt}:
        # keep this script secret.
        set -eu
        umask 077
        machine=$(( $(grep -m1 '^MemTotal:' /proc/meminfo | tr -dc 0-9) / 1048576 ))
        memory={(owner?.JobMemoryGiB is { } job ? job.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"$(( machine - {ReservedGiB} ))")}
        {(owner?.JobMemoryGiB is null ? "" : "[ \"$memory\" -le \"$machine\" ] || { echo \"JobMemoryGiB: this machine has $machine GiB of memory and the node does not start on $memory: send onboard-node again with no more than that, and at least what the smallest size needs, or use a larger machine\" >&2; exit 1; }")}
        install -d -m 0700 /etc/windlet-node
        cat > /etc/windlet-node/env <<'WINDLET'
        WINDLET_URL={origin}
        WINDLET_ACCOUNT={account}
        WINDLET_NODE={node}
        WINDLET_ONBOARDING_TOKEN={token}
        WINDLET_DATA=/var/lib/windlet-node
        WINDLET_JOB_NETWORK=on
        WINDLET
        chmod 0600 /etc/windlet-node/env
        {(owner?.DiskFloorGiB is { } floor ? $"echo WINDLET_DISK_FLOOR={floor}G >> /etc/windlet-node/env" : "")}
        {(owner?.ImageBoundGiB is { } bound ? $"echo WINDLET_IMAGE_BOUND={bound}G >> /etc/windlet-node/env" : "")}
        [ "$memory" -ge 1 ] || memory=1
        echo "WINDLET_JOB_MEMORY=$memory"G >> /etc/windlet-node/env
        installer=$(mktemp)
        curl -fsSL --retry 5 --retry-connrefused {Installer} -o "$installer"
        sh "$installer"
        rm -f "$installer"

        """;
}
