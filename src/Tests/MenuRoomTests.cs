using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

namespace Windlet.Tests;

/// <summary>
/// Why a size has no room, and the most disk it can get (behavioralstate/spec#240, #242): what an agent reads off get-menu to tell a
/// booking that ends from a node that will not free up, and to size DiskBytes before it spends the wait.
/// </summary>
public class MenuRoomTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly Size Large = new("large", null, 32 * GiB, new Compute("cuda", "12.8"), 28 * GiB, 1, 0.00019, 100 * GiB);
    private static readonly Size Xlarge = new("xlarge", null, 80 * GiB, new Compute("cuda", "12"), 128 * GiB, 1, 0.0006, 200 * GiB);
    private static readonly Menu Sold = new() { Sizes = [Large, Xlarge], MaxDiskBytes = 500 * GiB };

    private static JsonObject Device(string id, string state = "free") => new()
    {
        ["id"] = id, ["memory"] = new JsonObject { ["total_bytes"] = 34190917632L, ["free_bytes"] = 34190917632L },
        ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = "13.0" }),
        ["availability"] = new JsonObject { ["state"] = state }
    };

    private static NodeRecord Node(long? freeDisk = 500 * GiB, string state = NodeStates.Up, bool draining = false, string busy = "free", long host = 64 * GiB, int devices = 1, string id = "n-1") => new()
    {
        Id = id, Name = "cam-01", AccountId = "t-1", KeyHash = "k", State = state, HostMemoryBytes = host, FreeDiskBytes = freeDisk, Draining = draining, Contract = 2,
        Devices = [.. Enumerable.Range(0, devices).Select(i => (JsonNode?)Device($"gpu-{i}", busy))]
    };

    private static Order Live(string device, long disk = 100 * GiB, long host = 28 * GiB) =>
        new() { Id = Guid.NewGuid().ToString(), AccountId = "t-2", Size = "large", NodeId = "n-1", Device = device, DiskBytes = disk, HostMemoryBytes = host };

    private static IReadOnlyList<string> Short(NodeRecord node, params Order[] live) => Placement.ShortOf(Large, Sold, [node], live);

    [Test]
    public void A_size_with_a_free_device_is_short_of_nothing_and_one_not_offered_says_nothing()
    {
        Assert.That(Short(Node()), Is.Empty);
        Assert.That(Placement.ShortOf(Xlarge, Sold, [Node()], []), Is.Empty, "no node serves xlarge: not offered, so no reason");
    }

    [Test]
    public void A_node_with_too_little_free_disk_reads_disk_not_booked_as_the_owner_found_on_the_live_menu()
    {
        Assert.That(Short(Node(freeDisk: 94 * GiB)), Is.EqualTo(new[] { "disk" }), "nothing runs: no booking will end");
        Assert.That(Placement.Count(Large, Sold, [Node(freeDisk: 94 * GiB)], []), Is.EqualTo((1, 0)));
    }

    [Test]
    public void An_order_on_the_device_is_booked_and_a_card_its_owner_uses_is_owner()
    {
        Assert.That(Short(Node(), Live("gpu-0")), Is.EqualTo(new[] { "booked" }));
        Assert.That(Short(Node(busy: "busy")), Is.EqualTo(new[] { "owner" }));
    }

    [Test]
    public void Disk_or_host_memory_held_by_running_orders_is_booked_since_it_passes_as_they_end()
    {
        Assert.That(Short(Node(freeDisk: 150 * GiB, devices: 2), Live("gpu-0")), Is.EqualTo(new[] { "booked" }), "150 GiB free less 100 held: the second card waits on the first's order");
        Assert.That(Short(Node(host: 30 * GiB, devices: 2), Live("gpu-0")), Is.EqualTo(new[] { "booked" }), "the pool of 30 is held: a node whose pool is under the floor would not serve the size at all");
    }

    [Test]
    public void A_booking_on_a_node_short_of_disk_says_both_since_the_end_of_the_booking_will_not_free_it()
    {
        Assert.That(Short(Node(freeDisk: 94 * GiB), Live("gpu-0", disk: 0)), Is.EqualTo(new[] { "booked", "disk" }));
    }

    [Test]
    public void A_draining_node_a_held_build_and_no_node_up_each_say_so()
    {
        Assert.That(Short(Node(draining: true)), Is.EqualTo(new[] { "draining" }));
        var old = Node();
        (old.Contract, old.ObservedAt) = (NodeContract.Oldest - 1, DateTime.UtcNow);
        Assert.That(Short(old), Is.EqualTo(new[] { "contract" }));
        Assert.That(Short(Node(state: NodeStates.Lost)), Is.EqualTo(new[] { "down" }));
    }

    [Test]
    public void The_most_disk_is_of_a_node_that_could_start_the_size_at_once_so_an_order_for_that_much_is_placed()
    {
        var booked = Node(freeDisk: 500 * GiB, busy: "busy", id: "n-2");
        var free = Node(freeDisk: 150 * GiB);
        Assert.That(MenuQueries.DiskMostOf(Large, Sold, [booked, free], [], []), Is.EqualTo(150 * GiB), "the 500 GiB node's card is in its owner's use, so an order for 400 could only wait");
        Assert.That(MenuQueries.DiskMostOf(Large, Sold, [booked], [], []), Is.EqualTo(500 * GiB), "none could start it now: what it can get once one can, and short_of says why it waits");
        Assert.That(MenuQueries.DiskMostOf(Large, Sold, [Node(freeDisk: 500 * GiB)], [Live("gpu-0", disk: 400 * GiB)], []), Is.EqualTo(500 * GiB), "booked: the 400 its order holds comes back when it ends, and a 400 GiB order is then placed");
    }

    [Test]
    public void The_most_disk_holds_what_is_held_rounds_down_and_stops_at_what_the_menu_sells()
    {
        Assert.That(MenuQueries.DiskMostOf(Large, Sold, [Node(freeDisk: 900 * GiB)], [], []), Is.EqualTo(500 * GiB));
        Assert.That(MenuQueries.DiskMostOf(Large, Sold, [Node(freeDisk: 204 * GiB)], [], []), Is.EqualTo(200 * GiB));
        Assert.That(MenuQueries.DiskMostOf(Large, Sold, [Node(freeDisk: 304 * GiB, devices: 2)], [Live("gpu-0", disk: 100 * GiB)], []), Is.EqualTo(200 * GiB));
        Assert.That(MenuQueries.DiskMostOf(Large, new Menu { Sizes = [Large] }, [Node(freeDisk: 900 * GiB)], [], []), Is.EqualTo(100 * GiB), "a menu that sells no more gives the size's own");
        Assert.That(MenuQueries.DiskMostOf(Large, Sold, [Node(freeDisk: null)], [], []), Is.Null, "a node that says nothing leaves it unknown");
        Assert.That(MenuQueries.DiskMostOf(Large, Sold, [Node(state: NodeStates.Lost)], [], []), Is.Null);
    }

    [Test]
    public void Rounding_never_says_a_node_cannot_hold_the_size_it_can_hold()
    {
        var oddly = Large with { DiskBytes = 102 * GiB };
        var menu = new Menu { Sizes = [oddly], MaxDiskBytes = 500 * GiB };
        Assert.That(Placement.Count(oddly, menu, [Node(freeDisk: 103 * GiB)], []), Is.EqualTo((1, 1)));
        Assert.That(MenuQueries.DiskMostOf(oddly, menu, [Node(freeDisk: 103 * GiB)], [], []), Is.EqualTo(102 * GiB), "100 by the step, but it holds the size's own");
        Assert.That(MenuQueries.DiskMostOf(oddly, menu, [Node(freeDisk: 94 * GiB)], [], []), Is.EqualTo(90 * GiB), "under its own: no node has room for it");
    }

    [Test]
    public void Each_reason_get_menu_can_give_is_in_its_schema()
    {
        var enumerated = JsonDocument.Parse(MenuQueries.SizeSchema).RootElement.GetProperty("properties").GetProperty("short_of").GetProperty("items").GetProperty("enum").EnumerateArray().Select(e => e.GetString());
        Assert.That(enumerated, Is.EquivalentTo(new[] { Placement.ShortBooked, Placement.ShortOwner, Placement.ShortDisk, Placement.ShortDraining, Placement.ShortContract, Placement.ShortDown }));
    }
}
