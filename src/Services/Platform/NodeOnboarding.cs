using System.Text.Json.Nodes;

namespace Windlet.Services.Platform;

/// <summary>
/// A node's onboarding as whoever sent onboard-node receives it once (Windlet.Ui#29, Windlet.Ui#172): the machine's startup script, holding the one-time token
/// and where the node joins. The edge keeps only the token's hash; the script is shown in the 201 of onboard-node and never again.
/// The machine runs it as its user-data, makes its own key, and claims the onboarding with the token and the key's hash
/// (<c>POST /api/best/auth/node-onboarding</c>): its key never leaves it.
/// </summary>
public static class NodeOnboarding
{
    public const string ClaimPath = "/api/best/auth/node-onboarding";

    /// <summary>Where windlet-node's builds are released: the latest release's assets, its <c>latest</c> naming its build (Windlet.Ui#284).</summary>
    public const string Releases = "https://github.com/windlet-io/Windlet.Node/releases/latest/download";

    /// <summary>windlet-node's member installer: it installs the latest release, checked against its SHA256SUMS, and runs it as the windlet-node-member service.</summary>
    public const string Installer = Releases + "/install-member.sh";

    /// <summary>What a machine needs for the startup script to install the node and join.</summary>
    public const string Needs = "Linux on x86_64 with systemd (glibc 2.35 and Linux 5.8 or later, as Ubuntu 22.04 has), an NVIDIA driver, Docker with the NVIDIA container runtime, and curl, tar and mkfs.ext4 (e2fsprogs), and the disk and the memory answer.needs gives (memory_gib, as /proc/meminfo's MemTotal counts it, so a machine sold as that many GB has less: 8 GiB stay with the host, and the rest holds the jobs, each of market.own_job_memory_bytes unless its order names a JobMemoryBytes), which onboard-node's answer works out from the platform's settings, so send it before the machine is chosen (the system, its images and its orders' disks share one disk, and 50 GiB of it stay free while an image is pulled, before the order's disk is made)";
    private const string TokenField = "onboarding_token";
    private const string NeedsField = "needs";
    private const string OpensField = "opens_on_claim";

    /// <summary>What the system, Docker and the NVIDIA runtime take of a machine's disk, with room to spare: the node of Windlet.Ui#153 reported 144 GiB free on a 200 GB (186 GiB) disk.</summary>
    public const long SystemGiB = 50;

    /// <summary>What a node keeps free on its engine's disk while it pulls when its env names nothing: windlet-node member's WINDLET_NODE_MEMBER_DISK_FLOOR default.</summary>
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

    /// <summary>The image bound a node pulls to when its env names none: windlet-node member's WINDLET_NODE_MEMBER_IMAGE_BOUND default.</summary>
    public const long DefaultImageBoundGiB = 25;

    /// <summary>
    /// What a machine needs for its node to take run-job's Model orders on any card of its account's own (Windlet.Ui#153, Windlet.Ui#183), from the
    /// platform's settings: one entry, offer own with no model. Its disk is <see cref="SystemGiB"/>, the images it holds up to the image
    /// bound the script writes, and the larger of the disk floor and market.own_disk_bytes (Windlet.Node holds the floor only while it pulls,
    /// and makes the order's disk after the pull, beside the image); its memory is <see cref="ReservedGiB"/> for the host and what each job
    /// holds (market.own_job_memory_bytes, Windlet.Ui#185). In whole GiB, rounded up.
    /// </summary>
    public static JsonArray NeedsOf(Menu shown, OwnerSettings owner)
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
            ["image_bound_gib"] = bound
        };
        return [own];
    }

    /// <summary>What the script writes cannot give, whatever the machine: a job memory named under what one job of an own card holds.</summary>
    private static string Short(JsonArray needs, OwnerSettings owner)
    {
        var ownJob = needs.OfType<JsonObject>().FirstOrDefault(n => (string?)n["offer"] == Placement.OwnOffer)?["job_memory_gib"] is JsonValue v ? v.GetValue<long>() : 0;
        return owner.JobMemoryGiB is { } pool && pool < ownJob ? $" With JobMemoryGiB {pool}, the account's own cards take no run-job Model order that names no JobMemoryBytes, each of whose jobs holds {ownJob} GiB (market.own_job_memory_bytes), only one naming {pool} GiB or less: send onboard-node again with JobMemoryGiB of at least {ownJob}." : "";
    }

    /// <summary>The 201's answer: the startup script with the token in it, and when the token stops working. The token is in the script alone.</summary>
    public static JsonObject Answer(JsonObject pending, string origin, string? doorRegistry = null)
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
        return new JsonObject
        {
            ["node"] = node,
            ["expires_at"] = expiresAt,
            ["needs"] = needs.DeepClone(),
            ["startup_script"] = Script(origin, account, node, (string)pending[TokenField]!, expiresAt, owner, doorRegistry),
            ["note"] = $"Give startup_script to the machine as its user-data (or run it as root on the machine) before {expiresAt}; it works once. It holds a secret: keep it where only you can read it, never in a message or any output (best-cli 0.4.0 or later writes it alone to a new file: --yes --field answer.startup_script --out <file>, a new name each time, in a folder only you read, since on Windows the file takes its folder's permissions). It installs windlet-node member from {Installer} and starts it as the windlet-node-member service, its jobs sharing {(owner.JobMemoryGiB is { } shared ? $"{shared} GiB of the machine's memory" : $"the machine's memory less {ReservedGiB} GiB")}; the machine needs {Needs}.{(owner is { DiskFloorGiB: null, ImageBoundGiB: null, JobMemoryGiB: null } ? "" : " What this command named replaces those defaults in the script.")} {Offers} needs' one entry, offer own with no model, is what the machine needs for run-job's Model orders on any card of the account's own, whatever its model: disk_gib (the system's {SystemGiB} GiB, the images it holds up to the image bound this script writes ({owner.ImageBoundGiB ?? DefaultImageBoundGiB} GiB: an order's image larger than it waits, saying image, until set-node-setting raises image_bound_bytes, as io.windlet.workflows.change-a-node-setting leads), and the larger of the disk floor and the disk such an order takes, market.own_disk_bytes unless its DiskBytes names another, since the floor is held only while the image is pulled and the order's disk is made after it, all on one disk), memory_gib as MemTotal counts it ({ReservedGiB} GiB for the host and job_memory_gib for one job at a time: each holds {ownNeed?["job_memory_gib"]} GiB of the jobs' memory, market.own_job_memory_bytes, unless its order names a JobMemoryBytes, so the jobs run at once on the machine are as many as that memory holds) and image_bound_gib, the image bound the script writes.{Short(needs, owner)} It is for the machine's first boot: run again on a running node, it rewrites /etc/windlet-node-member/env and restarts the node, ending its orders. {((bool)pending[OpensField]! ? "get-node shows it onboarding until the machine has claimed it, then open, and it takes this account's orders from then on: there is nothing more to send." : "get-fleet-node shows the node onboarded once the machine has claimed it; then open it with open-node.")}"
        };
    }

    /// <summary>What the node the script makes offers orders (Windlet.Ui#153): it turns WINDLET_NODE_MEMBER_JOB_NETWORK on.</summary>
    public const string Offers = "The script turns WINDLET_NODE_MEMBER_JOB_NETWORK on, so the node offers orders a network (on Docker 26 or later) and, while its tunnel to the gateway is up, a port, and lands results while it makes disks; the node's job_network, job_port and job_land in get-node, or get-fleet-node on the administrators' lane, say what it offers.";

    /// <summary>The platform's registry as the node is told it (WINDLET_NODE_MEMBER_DOOR_REGISTRY, always allowed and pulled from with the account's credential): a public host name, with its port if any; null for what the member refuses (localhost, a .localhost name, an IP address, a bare name, or anything with a path, a list or a space).</summary>
    public static string? DoorRegistry(string? host)
    {
        var name = host?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(name) || name.IndexOfAny(['/', ',', '*', ' ', '\t', '[', ']', '@']) >= 0) return null;
        var bare = name.Split(':')[0];
        if (name.Count(c => c == ':') > 1 || !bare.Contains('.') || bare == "localhost" || bare.EndsWith(".localhost", StringComparison.Ordinal) || System.Net.IPAddress.TryParse(bare, out _)) return null;
        return name;
    }

    public static string Script(string origin, string account, string node, string token, string expiresAt, OwnerSettings? owner = null, string? doorRegistry = null) => $"""
        #!/bin/sh
        # Windlet: installs windlet-node member and onboards this machine as node {node}. The token below works once, until {expiresAt}:
        # keep this script secret.
        set -eu
        umask 077
        machine=$(( $(grep -m1 '^MemTotal:' /proc/meminfo | tr -dc 0-9) / 1048576 ))
        memory={(owner?.JobMemoryGiB is { } job ? job.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"$(( machine - {ReservedGiB} ))")}
        {(owner?.JobMemoryGiB is null ? "" : "[ \"$memory\" -le \"$machine\" ] || { echo \"JobMemoryGiB: this machine has $machine GiB of memory and the node does not start on $memory: send onboard-node again with no more than that, and at least the job_memory_gib its needs name, or use a larger machine\" >&2; exit 1; }")}
        install -d -m 0700 /etc/windlet-node-member
        cat > /etc/windlet-node-member/env <<'WINDLET_NODE_MEMBER'
        WINDLET_NODE_MEMBER_DOOR={origin}
        WINDLET_NODE_MEMBER_ACCOUNT={account}
        WINDLET_NODE_MEMBER_NODE={node}
        WINDLET_NODE_MEMBER_ONBOARDING_TOKEN={token}
        WINDLET_NODE_MEMBER_DATA=/var/lib/windlet-node-member
        WINDLET_NODE_MEMBER_JOB_NETWORK=on
        WINDLET_NODE_MEMBER_RELEASES={Releases}
        WINDLET_NODE_MEMBER
        chmod 0600 /etc/windlet-node-member/env
        {(doorRegistry is { } registry ? $"echo WINDLET_NODE_MEMBER_DOOR_REGISTRY={registry} >> /etc/windlet-node-member/env" : "")}
        {(owner?.DiskFloorGiB is { } floor ? $"echo WINDLET_NODE_MEMBER_DISK_FLOOR={floor}G >> /etc/windlet-node-member/env" : "")}
        {(owner?.ImageBoundGiB is { } bound ? $"echo WINDLET_NODE_MEMBER_IMAGE_BOUND={bound}G >> /etc/windlet-node-member/env" : "")}
        [ "$memory" -ge 1 ] || memory=1
        echo "WINDLET_NODE_MEMBER_JOB_MEMORY=$memory"G >> /etc/windlet-node-member/env
        if ! command -v nft >/dev/null 2>&1 && command -v apt-get >/dev/null 2>&1; then for attempt in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15; do DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 update -q >/dev/null && DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 install -y -q nftables >/dev/null && break; sleep 20; done; command -v nft >/dev/null 2>&1 || (echo "nftables could not be installed, and the node's firewall needs it: install nftables, then run this script again" >&2; exit 1); fi
        installer=$(mktemp)
        curl -fsSL --retry 5 --retry-connrefused {Installer} -o "$installer"
        sh "$installer"
        rm -f "$installer"

        """;
}
