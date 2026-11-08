using System.Text.Json.Nodes;

namespace Windlet.Services.Platform;

/// <summary>
/// A node's onboarding as the administrator receives it once (spec#129): the machine's startup script, holding the one-time token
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
    public const string Needs = "Linux on x86_64 with systemd (glibc 2.35 and Linux 5.8 or later, as Ubuntu 22.04 has), an NVIDIA driver, Docker with the NVIDIA container runtime, and curl, openssl and mkfs.ext4 (e2fsprogs), at least 24 GiB of memory as /proc/meminfo's MemTotal counts it, which a machine sold as 24 GB does not reach (8 GiB stay with the host and the smallest size needs 16 GiB for its job), and a disk of 200 GB or more (50 GiB stay free, and images and orders' disks share what is left: about 23 GiB on a 100 GB disk)";
    private const string TokenField = "onboarding_token";

    /// <summary>What a fleet machine keeps of its host memory for itself; its jobs share the rest, since it runs nothing but the node.</summary>
    public const int ReservedGiB = 8;

    /// <summary>What onboard-node answers, held until the door writes it into the 201 with where the node joins.</summary>
    public static JsonObject Pending(string account, string node, string token, DateTime expiresAt, OwnerSettings? owner = null) => new()
    {
        ["node"] = node,
        ["account"] = account,
        ["expires_at"] = expiresAt.ToString("O"),
        [TokenField] = token,
        [nameof(OwnerSettings.DiskFloorGiB)] = owner?.DiskFloorGiB,
        [nameof(OwnerSettings.ImageBoundGiB)] = owner?.ImageBoundGiB,
        [nameof(OwnerSettings.JobMemoryGiB)] = owner?.JobMemoryGiB
    };

    public static bool IsPending(JsonObject answer) => answer[TokenField] is not null;

    /// <summary>A node's owner settings its startup script writes, each in GiB; left out, the node's own default, and for job memory the machine's less <see cref="ReservedGiB"/>.</summary>
    public sealed record OwnerSettings(long? DiskFloorGiB, long? ImageBoundGiB, long? JobMemoryGiB);

    /// <summary>The image bound a node pulls to when its env names none: Windlet.Node's WINDLET_IMAGE_BOUND default.</summary>
    public const long DefaultImageBoundGiB = 25;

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
        return new JsonObject
        {
            ["node"] = node,
            ["expires_at"] = expiresAt,
            ["startup_script"] = Script(origin, account, node, (string)pending[TokenField]!, expiresAt, owner),
            ["note"] = $"Give startup_script to the machine as its user-data (or run it as root on the machine) before {expiresAt}; it works once. It holds a secret: keep it where only you can read it, never in a message or any output. It installs windlet-node from {Installer} and starts it as the windlet-node service, its jobs sharing {(owner.JobMemoryGiB is { } shared ? $"{shared} GiB of the machine's memory" : $"the machine's memory less {ReservedGiB} GiB")}; the machine needs {Needs}.{(owner is { DiskFloorGiB: null, ImageBoundGiB: null, JobMemoryGiB: null } ? "" : " What this command named replaces those defaults in the script.")} {Offers} It is for the machine's first boot: run again on a running node, it rewrites /etc/windlet-node/env and restarts the node, ending its orders. get-fleet-node shows the node onboarded once the machine has claimed it; then open it with open-node."
        };
    }

    /// <summary>What the node the script makes offers orders (spec#272): it turns WINDLET_JOB_NETWORK on.</summary>
    public const string Offers = "The script turns WINDLET_JOB_NETWORK on, so the node offers orders a network (on Docker 26 or later) and, while its tunnel to the gateway is up, a port, and lands results while it makes disks; get-fleet-node's job_network, job_port and job_land say what it offers.";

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
