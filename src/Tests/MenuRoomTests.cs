using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

namespace Windlet.Tests;

/// <summary>
/// Why a card has no room (Windlet.Ui#130, Windlet.Ui#217): what an agent reads off get-menu's own_models to tell a booking that
/// ends from a node that will not free up.
/// </summary>
public class MenuRoomTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly Size Large = new("large", null, 32 * GiB, new Compute("cuda", "12.8"), 28 * GiB, 1, 0.00019, 100 * GiB);
    private static readonly Size Xlarge = new("xlarge", null, 80 * GiB, new Compute("cuda", "12"), 128 * GiB, 1, 0.0006, 200 * GiB);
    private static readonly Menu Sold = new() { MaxDiskBytes = 500 * GiB };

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

    [Test]
    public void An_order_a_node_gave_back_for_its_unpacked_image_needs_a_larger_bound_and_waits_saying_image()
    {
        var small = Node(id: "n-small");
        small.ImageBoundBytes = 25 * GiB;
        var large = Node(id: "n-large");
        large.ImageBoundBytes = 60 * GiB;
        var order = new Order
        {
            Id = "o-1", AccountId = "t-1", Size = "large", ImageBytes = 18 * GiB, Phase = OrderPhases.Queued, Attempt = 2,
            Attempts = [new OrderAttempt(1, Placement.ImageLargeReason, DateTime.UtcNow, "n-small")]
        };
        Assert.Multiple(() =>
        {
            Assert.That(Placement.ImageNeedBytes(order, [small, large]), Is.EqualTo(25 * GiB + 1), "compressed it fitted; unpacked it did not, so no node with a bound of 25 GiB or less takes it");
            Assert.That(Placement.HoldsImage(small, Placement.ImageNeedBytes(order, [small, large])), Is.False);
            Assert.That(Placement.HoldsImage(large, Placement.ImageNeedBytes(order, [small, large])), Is.True, "a node with a larger bound may still");
            Assert.That(Placement.WaitsFor(order, [small], []), Is.EqualTo(new[] { Placement.WaitImage }), "the only node tried it and its image was the reason: image, never not_offered");
        });
        var other = new Order { Id = "o-2", AccountId = "t-1", Size = "large", ImageBytes = 18 * GiB, Attempts = [new OrderAttempt(1, "its engine stopped", DateTime.UtcNow, "n-small")] };
        Assert.That(Placement.ImageNeedBytes(other, [small]), Is.EqualTo(18 * GiB), "a node's own failure says nothing of the image");
        Assert.That(Placement.WaitsFor(other, [small], []), Is.EqualTo(new[] { Placement.WaitNotOffered }));
    }

    [Test]
    public void An_order_its_only_node_gave_back_for_want_of_room_for_its_disk_waits_saying_disk()
    {
        var order = new Order
        {
            Id = "o-1", AccountId = "t-1", Size = "large", DiskBytes = 50 * GiB, Phase = OrderPhases.Queued, Attempt = 2,
            Attempts = [new OrderAttempt(1, "the node has no room for the order's disk", DateTime.UtcNow, "n-1")]
        };
        Assert.That(Placement.WaitsFor(order, [Node()], []), Is.EqualTo(new[] { Placement.ShortDisk }), "its node tried it and had no room for its disk: disk, never not_offered");
        order.Attempts = [new OrderAttempt(1, "the node has no room for its image", DateTime.UtcNow, "n-1")];
        Assert.That(Placement.WaitsFor(order, [Node()], []), Is.EqualTo(new[] { Placement.ShortDisk }), "no room on its engine's disk for the image is disk too");
    }

    private static Order Live(string device, long disk = 100 * GiB, long host = 28 * GiB) =>
        new() { Id = Guid.NewGuid().ToString(), AccountId = "t-2", Size = "large", NodeId = "n-1", Device = device, DiskBytes = disk, HostMemoryBytes = host };

    private static IReadOnlyList<string> Short(NodeRecord node, params Order[] live) => Placement.ShortOf(Large, [node], live);

    [Test]
    public void A_size_with_a_free_device_is_short_of_nothing_and_one_not_offered_says_nothing()
    {
        Assert.That(Short(Node()), Is.Empty);
        Assert.That(Placement.ShortOf(Xlarge, [Node()], []), Is.Empty, "no node serves xlarge: not offered, so no reason");
    }

    [Test]
    public void A_node_with_too_little_free_disk_reads_disk_not_booked_as_the_owner_found_on_the_live_menu()
    {
        Assert.That(Short(Node(freeDisk: 94 * GiB)), Is.EqualTo(new[] { "disk" }), "nothing runs: no booking will end");
        Assert.That(Placement.Count(Large, [Node(freeDisk: 94 * GiB)], []), Is.EqualTo((1, 0)));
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
    public void Each_reason_get_menu_can_give_is_in_its_schema()
    {
        var endpoint = new Windlet.Services.QueryEndpoint();
        MenuQueries.RegisterWith(endpoint, Sold, null!, null!, new Windlet.Contracts.Model.AppSettings());
        var schema = JsonNode.Parse(endpoint.GetSchema("get-menu", "1.0", Windlet.Contracts.QueryLanes.Tenant)!)!;
        var enumerated = schema["response"]!["properties"]!["own_models"]!["items"]!["properties"]!["short_of"]!["items"]!["enum"]!.AsArray().Select(e => e!.GetValue<string>());
        Assert.That(enumerated, Is.EquivalentTo(new[] { Placement.ShortBooked, Placement.ShortOwner, Placement.ShortDisk, Placement.ShortDraining, Placement.ShortContract, Placement.ShortDown }));
    }
}
