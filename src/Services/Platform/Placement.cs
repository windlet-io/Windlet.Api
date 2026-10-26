using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// What get-menu says of a size, read off the nodes the index holds: offered when some node holding a key has the size's host
/// memory in the pool its jobs share and a device that meets its floors, available now when such a device is on a node that is up,
/// is free and runs no live order, and the node's pool, less the host memory floors of its live orders, still holds the size's. The
/// same rules market-pm places by (Windlet.ProcessManagers, its Fit), on the nodes on the market (a node of the fleet once opened, one
/// registered on an account until closed); market-pm decides, this only answers the menu.
/// </summary>
public static class Placement
{
    public static (bool Offered, bool AvailableNow) Room(Size size, IReadOnlyList<NodeRecord> keyedNodes, IReadOnlyList<Order> livePlaced)
    {
        var giving = keyedNodes.Where(n => n.OnMarket && Gives(n, size)).ToList();
        var offered = giving.Any(n => n.Devices.OfType<JsonObject>().Any(d => Fits(d, size)));
        var available = giving.Where(n => n.State == NodeStates.Up && Holds(n, size, livePlaced)).Any(n => n.Devices.OfType<JsonObject>().Any(d =>
            Fits(d, size)
            && !(d["availability"] is JsonObject a && BestEvents.Text(a, "state") == "busy")
            && BestEvents.Text(d, "id") is { } id
            && !livePlaced.Any(o => o.NodeId == n.Id && o.Device == id)));
        return (offered, available);
    }

    /// <summary>
    /// What a node whose readings name no host memory is taken to give each job: small's floor, uncounted. A node built before it
    /// reported its host memory gives every job its own ceiling, half its host's by default, so it takes small orders as it did
    /// before the floors, until nodes upgrade themselves (behavioralstate/spec#134). The same as market-pm's Fit.
    /// </summary>
    public const long SilentNodeHostMemoryBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>
    /// Whether a node can ever give a job the host memory the size promises: always for a size with no host floor; for one with a
    /// floor, when the node's readings said how much host memory its jobs share and that is the floor or more, or when they said
    /// none and the floor is <see cref="SilentNodeHostMemoryBytes"/> at most.
    /// </summary>
    public static bool Gives(NodeRecord node, Size size) =>
        size.HostMemoryBytes is not > 0 || (node.HostMemoryBytes is { } pool ? pool >= size.HostMemoryBytes : size.HostMemoryBytes <= SilentNodeHostMemoryBytes);

    /// <summary>
    /// Whether the host memory a node's jobs share, less the floors of the orders it runs now, still holds the size's floor. An
    /// order queued before the floors holds none here; its node gives it its own fallback. A node that names no host memory counts
    /// nothing (<see cref="Gives"/>).
    /// </summary>
    public static bool Holds(NodeRecord node, Size size, IReadOnlyList<Order> livePlaced) =>
        size.HostMemoryBytes is not > 0
        || node.HostMemoryBytes is null
        || node.HostMemoryBytes - livePlaced.Where(o => o.NodeId == node.Id).Sum(o => o.HostMemoryBytes ?? 0) >= size.HostMemoryBytes;

    /// <summary>
    /// Whether a reported device meets the size's floors a device is held to: its memory, and the compute API at the size's version
    /// or newer. The host memory is the node's (<see cref="Gives"/>); the disk is not in the readings, so disk_bytes is not checked.
    /// </summary>
    public static bool Fits(JsonObject device, Size size)
    {
        var total = device["memory"] is JsonObject m && m["total_bytes"] is JsonValue t && t.TryGetValue<long>(out var bytes) ? bytes : 0;
        if (total < size.MemoryBytes) return false;
        if (device["compute"] is not JsonArray apis) return false;
        return apis.OfType<JsonObject>().Any(c =>
            string.Equals(BestEvents.Text(c, "api"), size.Compute.Api, StringComparison.OrdinalIgnoreCase)
            && VersionAtLeast(BestEvents.Text(c, "version"), size.Compute.Version));
    }

    /// <summary>Dotted numbers compared part by part: 13.0 is at least 12.8, 12 is not; a size that names no version takes any; a device that names none meets only that.</summary>
    public static bool VersionAtLeast(string? offered, string? wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted)) return true;
        if (string.IsNullOrWhiteSpace(offered)) return false;
        var have = offered.Split('.').Select(p => int.TryParse(p, out var n) ? n : -1).ToArray();
        var need = wanted.Split('.').Select(p => int.TryParse(p, out var n) ? n : -1).ToArray();
        if (have.Any(n => n < 0) || need.Any(n => n < 0)) return false;
        for (var i = 0; i < Math.Max(have.Length, need.Length); i++)
        {
            var h = i < have.Length ? have[i] : 0;
            var n = i < need.Length ? need[i] : 0;
            if (h != n) return h > n;
        }
        return true;
    }
}
