using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The menu as offers by GPU model and the size filters that group them (behavioralstate/spec#249, #251): a card counts under the one
/// offer that names it and under every filter that accepts that offer when it meets the filter's own floors (spec#268), never by its
/// memory alone. get-menu no longer lists them (spec#373); the market still places an order queued by one.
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
