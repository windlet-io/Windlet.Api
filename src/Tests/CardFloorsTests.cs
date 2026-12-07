using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The menu lists no size, offer or filter (Windlet.Ui#234): every card is the account's own, ordered by its model, and counted by the floors
/// that card gives an order of it (<see cref="Placement.OwnCard"/>): its name matched whole, its device memory, and the job memory its node gives.
/// </summary>
public class CardFloorsTests
{
    private const long GiB = 1024L * 1024 * 1024;

    private static JsonObject Card(string id, string name, long totalBytes) => new()
    {
        ["id"] = id, ["vendor"] = "nvidia", ["name"] = name,
        ["memory"] = new JsonObject { ["total_bytes"] = totalBytes, ["free_bytes"] = totalBytes },
        ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = "13.0" }),
        ["availability"] = new JsonObject { ["state"] = "free" }
    };

    private const string Rtx5090 = "NVIDIA GeForce RTX 5090";

    private static NodeRecord Node(long hostMemory = 64 * GiB, params JsonObject[] cards) => new()
    {
        Id = "n-1", Name = "cam-01", AccountId = "t-1", KeyHash = "k", State = NodeStates.Up, HostMemoryBytes = hostMemory, FreeDiskBytes = 400 * GiB,
        Contract = NodeContract.Current, Devices = [.. cards.Select(c => (JsonNode?)c)]
    };

    private static Size Floors(string name = Rtx5090, long jobMemory = 8 * GiB) => Placement.OwnCard(new OwnModel(name, 32 * GiB, "cuda"), 50 * GiB, jobMemory);

    [Test]
    public void The_shipped_menu_lists_no_size_offer_filter_or_price_only_its_currency_and_the_most_disk()
    {
        var shipped = JsonNode.Parse(File.ReadAllText(Testbed.MenuPath()))!.AsObject();
        Assert.That(shipped.Select(p => p.Key), Is.EquivalentTo(new[] { "currency", "max_disk_bytes" }), "no marketplace (Windlet.Ui#234)");
        var menu = Menu.Load(Testbed.MenuPath());
        Assert.That((menu.Currency, menu.MaxDiskBytes), Is.EqualTo(("EUR", 500 * GiB)));
        Assert.That(JsonSerializer.Serialize(menu, Menu.Json), Does.Not.Contain("sizes").And.Not.Contain("offers").And.Not.Contain("price"));
    }

    [Test]
    public void A_card_counts_under_its_own_name_alone_whatever_its_memory_meets()
    {
        var node = Node(cards: Card("gpu-0", Rtx5090, 34190917632L));
        Assert.That(Placement.Count(Floors(), [node], []), Is.EqualTo((1, 1)));
        Assert.That(Placement.Count(Floors("NVIDIA GeForce RTX 4090"), [node], []), Is.EqualTo((0, 0)), "a 5090 holds a 4090's memory, and is no 4090");
    }

    [Test]
    public void A_cards_name_matches_whatever_its_case_and_the_whitespace_at_either_end_and_only_whole()
    {
        Assert.That(Placement.Count(Floors(), [Node(cards: Card("gpu-0", "  nvidia geforce rtx 5090 ", 34190917632L))], []), Is.EqualTo((1, 1)));
        Assert.That(Placement.Count(Floors(), [Node(cards: Card("gpu-0", "NVIDIA GeForce RTX 5090 D", 34190917632L))], []), Is.EqualTo((0, 0)), "a name is matched whole");
        var nameless = Card("gpu-0", Rtx5090, 34190917632L);
        nameless.Remove("name");
        Assert.That(Placement.Count(Floors(), [Node(cards: nameless)], []), Is.EqualTo((0, 0)));
    }

    [Test]
    public void A_card_still_needs_the_job_memory_its_order_holds_besides_the_name()
    {
        Assert.That(Placement.Count(Floors(jobMemory: 16 * GiB), [Node(hostMemory: 8 * GiB, Card("gpu-0", Rtx5090, 34190917632L))], []), Is.EqualTo((0, 0)),
            "a node that gives its jobs 8 GiB holds no job of 16");
        Assert.That(Placement.Count(Floors(jobMemory: 16 * GiB), [Node(hostMemory: 16 * GiB, Card("gpu-0", Rtx5090, 34190917632L))], []), Is.EqualTo((1, 1)));
    }
}
