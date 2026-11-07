using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

namespace Windlet.Tests;

/// <summary>
/// The node floors of a size (behavioralstate/spec#287): the image a node pulls and the speed its link measured, set per size by the
/// platform's settings, held on every reading by get-menu and placement, and shown to the node's owner on the host space.
/// </summary>
public class NodeFloorsTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly Size Large = new("large", null, 32 * GiB, new Compute("cuda", "12.8"), 28 * GiB, 1, 0.00019, 100 * GiB);
    private static readonly Menu Shipped = new() { Sizes = [Large], MaxDiskBytes = 500 * GiB };

    private static readonly PlatformSetting[] Floors =
    [
        new() { Name = PlatformSettings.ImageRoomFloorName("large"), Value = (50 * GiB).ToString() },
        new() { Name = PlatformSettings.DownloadFloorName("large"), Value = "15000000" }
    ];

    private static readonly Menu Sold = Shipped.SetBy(Floors);

    private static NodeRecord Node(long? bound = 80 * GiB, long? room = 60 * GiB, long? rate = 20_000_000) => new()
    {
        Id = "n-1", Name = "cam-01", AccountId = "t-1", KeyHash = "k", State = NodeStates.Up, HostMemoryBytes = 64 * GiB, FreeDiskBytes = 500 * GiB, Contract = 2,
        ImageBoundBytes = bound, ImageRoomBytes = room, DownloadBytesPerSecond = rate,
        Devices = [new JsonObject
        {
            ["id"] = "gpu-0", ["memory"] = new JsonObject { ["total_bytes"] = 34190917632L, ["free_bytes"] = 34190917632L },
            ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = "13.0" }),
            ["availability"] = new JsonObject { ["state"] = "free" }
        }]
    };

    private static Order Running() => new() { Id = Guid.NewGuid().ToString(), AccountId = "t-2", Size = "large", NodeId = "n-1", Device = "gpu-0", DiskBytes = 100 * GiB, HostMemoryBytes = 28 * GiB };

    [Test]
    public void The_settings_lay_each_sizes_floors_over_the_menu_and_a_floor_of_nothing_is_none()
    {
        var large = Sold.Sizes.Single();
        Assert.That((large.ImageRoomFloorBytes, large.DownloadFloorBytesPerSecond), Is.EqualTo(((long?)(50 * GiB), (long?)15_000_000)));
        var unset = Shipped.SetBy([new PlatformSetting { Name = PlatformSettings.ImageRoomFloorName("large"), Value = "0" }]).Sizes.Single();
        Assert.That((unset.ImageRoomFloorBytes, unset.DownloadFloorBytesPerSecond), Is.EqualTo(((long?)null, (long?)15_000_000)), "0 is no floor, and one not set holds its default");
        Assert.That(PlatformSettings.All.Select(d => d.Name), Does.Contain("size.large.image_room_bytes").And.Contain("size.small.download_bytes_per_second"));
    }

    [Test]
    public void Each_size_holds_by_default_the_image_room_of_its_own_weights_and_the_link_that_brings_it_in_within_the_input_window()
    {
        var sizes = Menu.Load(Testbed.MenuPath()).SetBy([]).Sizes;
        Assert.That(sizes.Select(s => (s.Name, s.ImageRoomFloorBytes, s.DownloadFloorBytesPerSecond)), Is.EqualTo(new (string, long?, long?)[]
        {
            ("small", 20 * GiB, 6_000_000), ("medium", 30 * GiB, 9_000_000), ("large", 50 * GiB, 15_000_000), ("xlarge", 80 * GiB, 24_000_000)
        }));
        var window = PlatformSettings.Find(PlatformSettings.StorageInputSeconds)!.Default;
        Assert.That(sizes.Select(s => s.ImageRoomFloorBytes!.Value / s.DownloadFloorBytesPerSecond!.Value), Is.All.LessThanOrEqualTo(window),
            "an image of the floor arrives at the floor's link within the window an order has to start");
    }

    [Test]
    public void A_node_under_either_floor_is_not_offered_at_the_size_and_one_that_said_none_meets_none()
    {
        Assert.That(Placement.Serves(Node(), Sold.Sizes[0], Sold), Is.True);
        Assert.That(Placement.Serves(Node(room: 5 * GiB), Sold.Sizes[0], Sold), Is.False, "the room on its engine's disk is the lower");
        Assert.That(Placement.Serves(Node(bound: 25 * GiB), Sold.Sizes[0], Sold), Is.False, "its image bound is the lower");
        Assert.That(Placement.Serves(Node(rate: 2_400_000), Sold.Sizes[0], Sold), Is.False, "its link is under the floor");
        Assert.That(Placement.Serves(Node(bound: null, room: null), Sold.Sizes[0], Sold), Is.False, "a node that said neither pulls nothing we know of");
        Assert.That(Placement.Serves(Node(rate: null), Sold.Sizes[0], Sold), Is.False, "a node that measured nothing");
        Assert.That(Placement.Serves(Node(room: 5 * GiB, rate: null), Shipped.Sizes[0], Shipped), Is.True, "a size with no floor holds none");
        Assert.That(Placement.Count(Sold.Sizes[0], Sold, [Node(room: 5 * GiB)], []), Is.EqualTo((0, 0)), "not offered is not counted");
    }

    [Test]
    public void While_an_order_runs_on_a_node_its_image_room_holds_since_the_image_it_pulled_is_what_fills_it()
    {
        var full = Node(room: 5 * GiB);
        Assert.That(Placement.Serves(full, Sold.Sizes[0], Sold, [Running()]), Is.True);
        Assert.That(Placement.Floors(full, Sold, [Running()]).Single().Met, Is.True);
        Assert.That(Placement.Serves(Node(room: 5 * GiB, rate: 2_400_000), Sold.Sizes[0], Sold, [Running()]), Is.False, "the link floor holds whatever runs");
    }

    [Test]
    public void The_host_space_lists_each_sizes_floors_with_what_the_node_has_and_the_next_size_names_the_one_it_misses()
    {
        var floors = Placement.Floors(Node(bound: 80 * GiB, room: 5 * GiB), Sold).Single();
        Assert.Multiple(() =>
        {
            Assert.That((floors.Size, floors.Met), Is.EqualTo(("large", false)));
            Assert.That(floors.Floors.Select(f => (f.Floor, f.Needs, f.Has, f.Met)), Is.EqualTo(new[]
            {
                ("host_memory", 28 * GiB, (long?)(64 * GiB), true),
                (Placement.StopImageRoom, 50 * GiB, (long?)(5 * GiB), false),
                (Placement.StopDownload, 15_000_000L, (long?)20_000_000, true)
            }));
            var next = Placement.Sizes(Node(room: 5 * GiB, rate: null), Sold).Single().Next!;
            Assert.That(next.StoppedBy.Select(s => (s.Floor, s.NeedsBytes, s.HasBytes)), Is.EqualTo(new[]
            {
                (Placement.StopImageRoom, (long?)(50 * GiB), (long?)(5 * GiB)),
                (Placement.StopDownload, (long?)15_000_000, (long?)null)
            }));
        });
        Assert.That(Placement.Floors(Node(), Shipped).Single().Floors.Select(f => f.Floor), Is.EqualTo(new[] { "host_memory" }), "a floor not set is not listed");
    }

    [Test]
    public void An_offer_or_a_filter_takes_the_floors_of_the_size_its_device_memory_makes_it()
    {
        Assert.That(Sold.SizeFor(32 * GiB)?.Name, Is.EqualTo("large"));
        Assert.That(Sold.SizeFor(8 * GiB), Is.Null, "under every size's memory: no size, so no floor");
    }

    [Test]
    public void Each_stop_a_node_page_can_show_and_each_floor_it_lists_is_in_get_nodes_schema()
    {
        var sizes = JsonDocument.Parse(AccountQueries.SizesSchema).RootElement;
        var stops = sizes.GetProperty("items").GetProperty("properties").GetProperty("next").GetProperty("properties").GetProperty("stopped_by").GetProperty("items").GetProperty("properties").GetProperty("floor").GetProperty("enum").EnumerateArray().Select(e => e.GetString());
        Assert.That(stops, Does.Contain(Placement.StopImageRoom).And.Contain(Placement.StopDownload));
        var floors = JsonDocument.Parse(AccountQueries.FloorsSchema).RootElement.GetProperty("items").GetProperty("properties").GetProperty("floors").GetProperty("items").GetProperty("properties").GetProperty("floor").GetProperty("enum").EnumerateArray().Select(e => e.GetString());
        Assert.That(floors, Is.EquivalentTo(new[] { "host_memory", Placement.StopImageRoom, Placement.StopDownload }));
    }

    [Test]
    public void The_floors_get_menu_and_get_fleet_node_serve_are_in_their_schemas()
    {
        foreach (var schema in new[] { MenuQueries.SizeSchema, MenuQueries.OfferSchema, MenuQueries.FilterSchema })
            Assert.That(JsonDocument.Parse(schema).RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name),
                Does.Contain("image_room_floor_bytes").And.Contain("download_floor_bytes_per_second"));
        foreach (var schema in new[] { MenuQueries.OfferSchema, MenuQueries.FilterSchema })
            Assert.That(JsonDocument.Parse(schema).RootElement.GetProperty("properties").GetProperty("image_room_floor_bytes").GetProperty("description").GetString(),
                Does.Contain("Null or absent: no floor"), "an offer and a filter write the key with null when their size has no floor");
        foreach (var schema in new[] { MenuQueries.OfferSchema, MenuQueries.FilterSchema })
            Assert.That(JsonDocument.Parse(schema).RootElement.GetProperty("properties").TryGetProperty("download_bytes_per_second", out _), Is.False,
                "an offer and a filter carry no measured link, so the link floor's text points at a size's");
        Assert.That(JsonDocument.Parse(MenuQueries.OfferSchema).RootElement.GetProperty("properties").GetProperty("download_floor_bytes_per_second").GetProperty("description").GetString(),
            Does.Contain("on a size, download_bytes_per_second"));
        Assert.That(JsonDocument.Parse(FleetQueries.FleetNodeSchema).RootElement.GetProperty("properties").TryGetProperty("floors", out _), Is.True);
    }
}
