using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The disk each size includes (behavioralstate/spec#241): a platform setting an administrator sets on the admin lane, laid over the
/// shipped menu.json as the price amounts are, and read by every reader of a size's disk: get-menu, placement and run-job.
/// </summary>
[TestFixture]
public class SizeDiskTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private const long GiB = 1024L * 1024 * 1024;
    private WindletServerFactory _factory = null!;
    private string _admin = null!;

    [SetUp]
    public void SetUp()
    {
        _admin = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private static Task<HttpResponseMessage> Set(HttpClient client, string name, object value) =>
        client.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = name, Value = value }));

    private static PlatformSetting Held(string name, long value) => new() { Name = name, Value = value.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    [Test]
    public void Each_size_has_a_disk_setting_whose_default_is_the_shipped_menus_and_whose_most_is_the_menus_most()
    {
        var menu = Menu.Load(Testbed.MenuPath());
        Assert.Multiple(() =>
        {
            Assert.That(PlatformSettings.Disks.Select(d => d.Name), Is.EqualTo(menu.Sizes.Select(s => PlatformSettings.DiskName(s.Name))));
            foreach (var size in menu.Sizes)
            {
                var setting = PlatformSettings.Find(PlatformSettings.DiskName(size.Name))!;
                Assert.That(setting.Default, Is.EqualTo(size.DiskBytes), $"{size.Name}'s default is menu.json's");
                Assert.That((setting.Unit, setting.Minimum, setting.Maximum), Is.EqualTo(("bytes", GiB, menu.MaxDiskBytes!.Value)));
                Assert.That(setting.Category, Is.EqualTo("Sizes"));
            }
        });
    }

    [Test]
    public void The_menu_takes_a_set_disk_for_its_size_alone_and_keeps_the_prices_set_beside_it()
    {
        var menu = Menu.Load(Testbed.MenuPath());
        var set = menu.SetBy([Held(PlatformSettings.DiskName("large"), 90 * GiB), Held(PlatformSettings.AmountName("small", PlatformSettings.Datacenter, "base"), 72_000)]);
        Assert.Multiple(() =>
        {
            Assert.That(set.Find("large")!.DiskBytes, Is.EqualTo(90 * GiB));
            Assert.That(set.Find("medium")!.DiskBytes, Is.EqualTo(menu.Find("medium")!.DiskBytes), "a size with nothing set keeps menu.json's disk");
            Assert.That(set.Find("small")!.PricePerSecond, Is.EqualTo(72_000 / 3600.0 / 1_000_000).Within(1e-12), "the prices are still laid on");
            Assert.That(menu.SetBy([]).Sizes.Select(s => s.DiskBytes), Is.EqualTo(menu.Sizes.Select(s => s.DiskBytes)));
            Assert.That((set.MaxDiskBytes, set.ExtraDiskPricePerGibSecond, set.Currency), Is.EqualTo((menu.MaxDiskBytes, menu.ExtraDiskPricePerGibSecond, menu.Currency)));
        });
    }

    [Test]
    public void A_node_whose_free_disk_is_under_a_sizes_disk_is_free_for_it_once_the_disk_set_is_under_its_free_disk()
    {
        var menu = Menu.Load(Testbed.MenuPath());
        var cam = new NodeRecord
        {
            Id = "n-1", Name = "cam-01", AccountId = "t-1", State = NodeStates.Up, KeyHash = "k", HostMemoryBytes = 30 * GiB, FreeDiskBytes = 94 * GiB,
            Devices = [new JsonObject
            {
                ["id"] = "gpu-0", ["memory"] = new JsonObject { ["total_bytes"] = 34190917632L, ["free_bytes"] = 34190917632L },
                ["compute"] = new JsonArray(new JsonObject { ["api"] = "cuda", ["version"] = "13.0" }), ["availability"] = new JsonObject { ["state"] = "free" }
            }]
        };
        var shipped = menu.Find("large")!;
        Assert.That(Placement.Count(shipped, menu, [cam], []), Is.EqualTo((1, 0)), "100 GiB of disk does not fit in 94 GiB free");
        var lowered = menu.SetBy([Held(PlatformSettings.DiskName("large"), 90 * GiB), .. PlatformSettings.NodeFloors.Select(d => Held(d.Name, 0))]);
        Assert.That(Placement.Count(lowered.Find("large")!, lowered, [cam], []), Is.EqualTo((1, 1)), "90 GiB does");
    }

    [Test]
    public async Task A_disk_set_for_a_size_is_what_get_menu_serves_and_what_run_job_gives_an_order_and_prices_past()
    {
        using var session = _factory.WithAdminSession(_admin);
        var set = await Set(session, PlatformSettings.DiskName("small"), 10 * GiB);
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());

        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        var sizes = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-menu"))).GetProperty("sizes").EnumerateArray().ToList();
        Assert.That(sizes.Single(s => s.GetProperty("name").GetString() == "small").GetProperty("disk_bytes").GetInt64(), Is.EqualTo(10 * GiB));
        Assert.That(sizes.Single(s => s.GetProperty("name").GetString() == "medium").GetProperty("disk_bytes").GetInt64(), Is.EqualTo(50 * GiB), "medium keeps menu.json's");

        async Task<HttpResponseMessage> Order(string id, long? disk) =>
            await agent.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("run-job", "RunJob",
                disk is { } d
                    ? new { CorrelationId = id, TenantId = person, Size = "small", Image = "ghcr.io/example/train:1.2", DiskBytes = d }
                    : (object)new { CorrelationId = id, TenantId = person, Size = "small", Image = "ghcr.io/example/train:1.2" }));
        async Task<JsonElement> Receipt(string id) =>
            (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-orders"))).GetProperty("orders").EnumerateArray()
                .Single(o => o.GetProperty("order").GetString() == id).GetProperty("receipt");

        var plain = Guid.NewGuid().ToString();
        var taken = await Order(plain, null);
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());
        Assert.That((await Receipt(plain)).GetProperty("disk_bytes").GetInt64(), Is.EqualTo(10 * GiB), "an order that names no disk gets the size's disk as set");

        var under = await Order(Guid.NewGuid().ToString(), 5 * GiB);
        Assert.That(under.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var refusal = await under.Content.ReadAsStringAsync();
        Assert.That(refusal, Does.Contain("DiskBytes").And.Contain((10 * GiB).ToString(System.Globalization.CultureInfo.InvariantCulture)), "refused against the disk as set");

        var menu = Menu.Load(Testbed.MenuPath());
        var past = Guid.NewGuid().ToString();
        var bigger = await Order(past, 20 * GiB);
        Assert.That(bigger.StatusCode, Is.EqualTo(HttpStatusCode.Created), await bigger.Content.ReadAsStringAsync());
        Assert.That((await Receipt(past)).GetProperty("price_per_second").GetDouble(),
            Is.EqualTo(menu.Find("small")!.PricePerSecond + 10 * menu.ExtraDiskPricePerGibSecond!.Value).Within(1e-12), "menu.json's 20 GiB is now 10 GiB past the size's own");
    }

    [Test]
    public async Task A_disk_under_a_GiB_or_past_the_menus_most_is_refused_naming_Value_and_the_bounds()
    {
        using var session = _factory.WithAdminSession(_admin);
        var low = await Set(session, PlatformSettings.DiskName("large"), GiB / 2);
        var high = await Set(session, PlatformSettings.DiskName("large"), 600 * GiB);
        Assert.Multiple(async () =>
        {
            Assert.That(low.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await low.Content.ReadAsStringAsync(), Does.Contain("Value").And.Contain("1 GiB to 500 GiB"));
            Assert.That(high.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await high.Content.ReadAsStringAsync(), Does.Contain("Value").And.Contain("1 GiB to 500 GiB"));
        });
    }
}
