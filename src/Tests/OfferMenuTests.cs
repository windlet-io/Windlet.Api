using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The menu as offers by GPU model and the size filters that group them (behavioralstate/spec#249, #251): a card counts under the one
/// offer that names it and under every filter that accepts that offer when it meets the filter's own floors (spec#268), never by its
/// memory alone, and get-menu tells each offer's model,
/// and price and no speed, and each filter's price range, never a host or a device.
/// </summary>
public class OfferMenuTests
{
    private const long GiB = 1024L * 1024 * 1024;

    private static JsonObject Card(string id, string name, long totalBytes, string version = "13.0") => new()
    {
        ["id"] = id, ["vendor"] = "nvidia", ["name"] = name,
        ["memory"] = new JsonObject { ["total_bytes"] = totalBytes, ["free_bytes"] = totalBytes },
        ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = version }),
        ["availability"] = new JsonObject { ["state"] = "free" }
    };

    private static JsonObject Rtx5090(string id = "gpu-0") => Card(id, "NVIDIA GeForce RTX 5090", 34190917632L);

    private static NodeRecord Node(string id = "n-1", params JsonObject[] cards) => new()
    {
        Id = id, Name = "cam-01", AccountId = "t-1", KeyHash = "k", State = NodeStates.Up, HostMemoryBytes = 64 * GiB, FreeDiskBytes = 400 * GiB,
        Contract = NodeContract.Current, Devices = [.. cards.Select(c => (JsonNode?)c)]
    };

    private static readonly Menu Shipped = Menu.Load(Testbed.MenuPath());

    private static Offer OfferOf(string id) => Shipped.Offers.Single(o => o.Id == id);

    private static (int Devices, int Free) Count(Offer offer, NodeRecord node, params Order[] live) => Placement.Count(offer.Floors, Shipped, [node], live);

    private static JsonObject View(IReadOnlyList<NodeRecord> nodes, bool counts, params Order[] live)
    {
        var view = Views.MenuView(Shipped, size =>
        {
            var (offered, available) = Placement.Room(size, Shipped, nodes, live);
            var (devices, free) = Placement.Count(size, Shipped, nodes, live);
            return (offered, available, devices, free);
        }, counts, [], [], [], 1, [], shortOf: size => Placement.ShortOf(size, Shipped, nodes, live));
        return JsonNode.Parse(JsonSerializer.Serialize(view))!.AsObject();
    }

    private static JsonObject Entry(JsonObject menu, string list, string id) =>
        menu[list]!.AsArray().OfType<JsonObject>().Single(e => e["id"]!.GetValue<string>() == id);

    [Test]
    public void A_filters_orders_are_placed_by_its_own_floors_on_a_card_an_accepted_offer_names_and_the_live_menu_weighs_readings_by_them()
    {
        var cuda24 = Shipped.Filters.Single(f => f.Id == "cuda-24gb");
        var floors = Shipped.FloorsOf(cuda24);
        Assert.That((floors.MemoryBytes, floors.HostMemoryBytes, floors.DiskBytes, floors.Compute), Is.EqualTo((cuda24.MemoryBytes, cuda24.HostMemoryBytes, cuda24.DiskBytes, cuda24.Compute)));
        Assert.That(floors.DeviceNames, Is.EquivalentTo(Shipped.Accepts(cuda24).SelectMany(o => o.DeviceNames)));
        Assert.That(floors.PricePerSecond, Is.EqualTo(Shipped.Accepts(cuda24).Max(o => o.PricePerSecond)), "held at the highest accepted price until placed, as run-job holds it");
        Assert.That(Shipped.AllFloors.Select(f => f.Name), Is.SupersetOf(Shipped.Filters.Select(f => f.Id)), "spec#267: a filter's disk_most_bytes moves on its own disk floor");
    }

    [Test]
    public void The_shipped_menu_has_no_problem_and_each_filter_accepts_its_offers_cheapest_first()
    {
        Assert.That(Shipped.Problems(), Is.Empty);
        Assert.That(Shipped.Accepts(Shipped.Filters.Single(f => f.Id == "cuda-24gb")).Select(o => o.Id), Is.EqualTo(new[] { "rtx-3090", "rtx-4090", "rtx-5090", "a100-80gb" }));
        Assert.That(Shipped.Accepts(Shipped.Filters.Single(f => f.Id == "cuda-32gb")).Select(o => o.Id), Is.EqualTo(new[] { "rtx-5090", "a100-80gb" }));
        Assert.That(Shipped.Accepts(Shipped.Filters.Single(f => f.Id == "cuda-80gb")).Select(o => o.Id), Is.EqualTo(new[] { "a100-80gb" }));
    }

    [Test]
    public void A_card_counts_under_its_own_models_offer_alone_whatever_its_memory_meets()
    {
        var node = Node(cards: Rtx5090());
        Assert.That(Count(OfferOf("rtx-5090"), node), Is.EqualTo((1, 1)));
        Assert.That(Count(OfferOf("rtx-4090"), node), Is.EqualTo((0, 0)), "a 5090 meets the 4090's 24 GB, and is no 4090");
        Assert.That(Count(OfferOf("rtx-3090"), node), Is.EqualTo((0, 0)));
    }

    [Test]
    public void A_card_no_offer_names_counts_under_no_offer_and_still_under_the_sizes_it_meets()
    {
        var node = Node(cards: Card("gpu-0", "NVIDIA RTX PRO 6000 Blackwell", 96 * GiB));
        Assert.That(Shipped.Offers.Select(o => Count(o, node)), Is.All.EqualTo((0, 0)));
        Assert.That(Placement.Count(Shipped.Find("large")!, Shipped, [node], []), Is.EqualTo((1, 1)), "sizes sell by floors until orders go by offer (spec#252)");
    }

    [Test]
    public void A_cards_name_matches_whatever_its_case_and_the_whitespace_at_either_end()
    {
        Assert.That(Count(OfferOf("rtx-5090"), Node(cards: Card("gpu-0", "  nvidia geforce rtx 5090 ", 34190917632L))), Is.EqualTo((1, 1)));
        Assert.That(Count(OfferOf("rtx-5090"), Node(cards: Card("gpu-0", "NVIDIA GeForce RTX 5090 D", 34190917632L))), Is.EqualTo((0, 0)), "a name is matched whole");
        var nameless = Rtx5090();
        nameless.Remove("name");
        Assert.That(Count(OfferOf("rtx-5090"), Node(cards: nameless)), Is.EqualTo((0, 0)));
    }

    [Test]
    public void An_offer_still_needs_its_floors_besides_the_name()
    {
        Assert.That(Count(OfferOf("rtx-5090"), Node(cards: Card("gpu-0", "NVIDIA GeForce RTX 5090", 34190917632L, version: "12.4"))), Is.EqualTo((0, 0)), "CUDA 12.8 at least");
        var small = Node(cards: Rtx5090());
        small.HostMemoryBytes = 16 * GiB;
        Assert.That(Count(OfferOf("rtx-5090"), small), Is.EqualTo((0, 0)), "a pool under the offer's 28 GiB of host memory");
    }

    [Test]
    public void Get_menu_tells_each_offer_its_model_title_and_price_by_the_second_and_the_hour_and_no_speed()
    {
        var offer = Entry(View([Node(cards: Rtx5090())], counts: false), "offers", "rtx-5090");
        Assert.That(offer["model"]!.GetValue<string>(), Is.EqualTo("RTX 5090"));
        Assert.That(offer["title"]!.GetValue<string>(), Is.EqualTo("RTX 5090 · 32 GB · CUDA 12.8"));
        Assert.That(offer.ContainsKey("speed"), Is.False, "a speed would read as a promise the host's card may not keep");
        Assert.That(offer["price_per_second"]!.GetValue<double>(), Is.EqualTo(0.00019));
        Assert.That(offer["price_per_hour"]!.GetValue<double>(), Is.EqualTo(0.684).Within(1e-9));
        Assert.That(offer["offered"]!.GetValue<bool>() && offer["available_now"]!.GetValue<bool>(), Is.True);
        Assert.That(offer["free_share"]!.GetValue<double>(), Is.EqualTo(1));
        Assert.That(offer.ContainsKey("devices"), Is.False, "the public surface never counts the platform's cards (spec#187)");
        Assert.That(offer.ToJsonString(), Does.Not.Contain("NVIDIA GeForce").And.Not.Contain("gpu-0").And.Not.Contain("cam-01").And.Not.Contain("n-1"));
    }

    [Test]
    public void Get_menu_tells_a_filter_its_offers_and_price_range_and_its_room_on_the_cards_they_name()
    {
        var menu = View([Node(cards: Rtx5090()), Node(id: "n-2", cards: Card("gpu-0", "NVIDIA GeForce RTX 3090", 25446842368L))], counts: true);
        var filter = Entry(menu, "filters", "cuda-24gb");
        Assert.That(filter["offers"]!.AsArray().Select(o => o!.GetValue<string>()), Is.EqualTo(new[] { "rtx-3090", "rtx-4090", "rtx-5090", "a100-80gb" }));
        Assert.That(filter["price_per_second"]!["low"]!.GetValue<double>(), Is.EqualTo(0.00008));
        Assert.That(filter["price_per_second"]!["high"]!.GetValue<double>(), Is.EqualTo(0.0006));
        Assert.That(filter["price_per_hour"]!["low"]!.GetValue<double>(), Is.EqualTo(0.288).Within(1e-9));
        Assert.That((filter["devices"]!.GetValue<int>(), filter["devices_free"]!.GetValue<int>()), Is.EqualTo((2, 2)));
        Assert.That(Entry(menu, "filters", "cuda-32gb")["devices"]!.GetValue<int>(), Is.EqualTo(1), "the 3090 is under 32 GB");
        Assert.That(Entry(menu, "filters", "cuda-80gb")["offered"]!.GetValue<bool>(), Is.False);
        Assert.That(Entry(menu, "filters", "cuda-80gb")["free_share"], Is.Null);
    }

    [Test]
    public void A_node_with_cards_of_two_offers_and_disk_for_one_job_gives_a_filter_one_free_card_not_two()
    {
        var node = Node(cards: [Card("gpu-0", "NVIDIA GeForce RTX 3090", 25446842368L), Card("gpu-1", "NVIDIA GeForce RTX 4090", 25446842368L)]);
        node.FreeDiskBytes = 60 * GiB;
        var filter = Entry(View([node], counts: true), "filters", "cuda-24gb");
        Assert.That((filter["devices"]!.GetValue<int>(), filter["devices_free"]!.GetValue<int>()), Is.EqualTo((2, 1)), "the filter's 50 GiB: one job fits in 60");
        Assert.That(filter["free_share"]!.GetValue<double>(), Is.EqualTo(0.5));
        Assert.That(Count(OfferOf("rtx-3090"), node), Is.EqualTo((1, 1)), "each offer alone still has its card free");

        node.FreeDiskBytes = 400 * GiB;
        Assert.That(FilterCount(View([node], counts: true), "cuda-24gb"), Is.EqualTo((2, 2)));
        Order live = new() { Id = "o-1", AccountId = "t-2", Size = "medium", NodeId = "n-1", Device = "gpu-0", DiskBytes = 50 * GiB, HostMemoryBytes = 24 * GiB };
        Assert.That(FilterCount(View([node], counts: true, live), "cuda-24gb"), Is.EqualTo((2, 1)), "the 3090 is booked");
    }

    private static (int Devices, int Free) FilterCount(JsonObject menu, string filter)
    {
        var entry = Entry(menu, "filters", filter);
        return (entry["devices"]!.GetValue<int>(), entry["devices_free"]!.GetValue<int>());
    }

    [Test]
    public void A_filters_room_is_counted_by_its_own_floors_as_market_pm_places_its_orders()
    {
        var node = Node(cards: [Card("gpu-0", "NVIDIA GeForce RTX 3090", 25446842368L), Rtx5090("gpu-1")]);
        node.FreeDiskBytes = 120 * GiB;
        Assert.That(FilterCount(View([node], counts: true), "cuda-24gb"), Is.EqualTo((2, 2)),
            "two cuda-24gb orders hold 50 GiB of disk each, the filter's, though the 5090's offer asks 80 (spec#268)");
        node.HostMemoryBytes = 40 * GiB;
        Assert.That(FilterCount(View([node], counts: true), "cuda-24gb"), Is.EqualTo((2, 1)), "24 + 24 GiB of host memory do not fit in 40");

        var a100 = Node(cards: [Card("gpu-0", "NVIDIA A100 80GB PCIe", 85899345920L)]);
        a100.HostMemoryBytes = 30 * GiB;
        var menu = View([a100], counts: true);
        var cuda24 = Entry(menu, "filters", "cuda-24gb");
        Assert.That((cuda24["offered"]!.GetValue<bool>(), cuda24["available_now"]!.GetValue<bool>()), Is.EqualTo((true, true)),
            "market-pm places a cuda-24gb order on the A100, whose host floor is the filter's 24 GiB");
        Assert.That(Entry(menu, "offers", "a100-80gb")["offered"]!.GetValue<bool>(), Is.False, "the A100's own offer asks 48 GiB of host memory");
    }

    [Test]
    public void A_filter_whose_cards_are_all_booked_is_short_of_booked_and_one_with_a_card_free_of_nothing()
    {
        var nodes = new[] { Node(cards: Rtx5090()), Node(id: "n-2", cards: Card("gpu-0", "NVIDIA GeForce RTX 3090", 25446842368L)) };
        Order Live(string node) => new() { Id = Guid.NewGuid().ToString(), AccountId = "t-2", Size = "medium", NodeId = node, Device = "gpu-0", DiskBytes = 50 * GiB, HostMemoryBytes = 24 * GiB };

        var oneBooked = View(nodes, counts: false, Live("n-1"));
        Assert.That(Entry(oneBooked, "filters", "cuda-24gb")["short_of"]!.AsArray(), Is.Empty, "the 3090 is free");
        Assert.That(Entry(oneBooked, "filters", "cuda-32gb")["short_of"]!.AsArray().Select(r => r!.GetValue<string>()), Is.EqualTo(new[] { "booked" }));

        var bothBooked = View(nodes, counts: false, Live("n-1"), Live("n-2"));
        var filter = Entry(bothBooked, "filters", "cuda-24gb");
        Assert.That(filter["available_now"]!.GetValue<bool>(), Is.False);
        Assert.That(filter["short_of"]!.AsArray().Select(r => r!.GetValue<string>()), Is.EqualTo(new[] { "booked" }));
        Assert.That(filter["free_share"]!.GetValue<double>(), Is.EqualTo(0));
    }

    [Test]
    public void A_device_two_offers_claim_an_id_used_twice_and_a_filter_with_no_offer_are_problems()
    {
        var cuda = new Compute("cuda", "12");
        var menu = new Menu
        {
            Offers =
            [
                new Offer("rtx-4090", "RTX 4090", null, ["NVIDIA GeForce RTX 4090"], 24 * GiB, cuda, 24 * GiB, 50 * GiB, 0.00011),
                new Offer("rtx-4090d", "RTX 4090 D", null, ["nvidia geforce rtx 4090"], 24 * GiB, cuda, 24 * GiB, 50 * GiB, 0.0001),
                new Offer("Bad Id", "?", null, [], 24 * GiB, cuda, null, null, 0.0001)
            ],
            Filters = [new Filter("rtx-4090", null, 24 * GiB, cuda, null, null), new Filter("rocm-32gb", null, 32 * GiB, new Compute("rocm", "6"), null, null)]
        };
        var problems = menu.Problems();
        Assert.That(problems, Has.Some.Contains("'Bad Id' is not a name"));
        Assert.That(problems, Has.Some.Contains("'rtx-4090' names more than one"));
        Assert.That(problems, Has.Some.Contains("offer 'Bad Id' names no device"));
        Assert.That(problems, Has.Some.Contains("rtx-4090, rtx-4090d"));
        Assert.That(problems, Has.Some.Contains("filter 'rocm-32gb' accepts no offer"));
    }
}
