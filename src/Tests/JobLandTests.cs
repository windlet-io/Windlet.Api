using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Windlet.Api.Auth;

namespace Windlet.Tests;

/// <summary>
/// An order that lands its results (spec#218): run-job takes Land, a node says it offers it in its readings, and the node an order runs on
/// stores each file its job moved into /land with one signed url, as an ordinary object of the ordering account, recorded on the order
/// whatever its end. An order that did not ask is the order it always was.
/// </summary>
[TestFixture]
public class JobLandTests
{
    private const string Sha = "0000000000000000000000000000000000000000000000000000000000000000";
    private WindletServerFactory _factory = null!;
    private string _renter = null!;
    private string _host = null!;
    private HttpClient _agent = null!;
    private HttpClient _node = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _renter = Guid.NewGuid().ToString();
        _host = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _renter));
        var (key, _, _) = await Testbed.NodeKeyFor(_factory, _host, "lab-a");
        _node = _factory.WithKey(key);
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _node.Dispose();
        _factory.Dispose();
    }

    private static string Surface(string account) => $"/api/best/tenants/{account}";

    private Task<HttpResponseMessage> Send(HttpClient client, string account, string schema, object data) =>
        client.PostAsync($"{Surface(account)}/commands", Testbed.Envelope(schema, schema, data));

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> response)
    {
        var r = await response;
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        return await Testbed.Json(r);
    }

    private static async Task<string> Refused(Task<HttpResponseMessage> response)
    {
        var r = await response;
        var body = await r.Content.ReadAsStringAsync();
        Assert.That(r.StatusCode, Is.Not.EqualTo(HttpStatusCode.Created), body);
        return JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("message").GetString()!;
    }

    private async Task<JsonElement> Query(HttpClient client, string account, string path)
    {
        var r = await client.GetAsync($"{Surface(account)}/queries/{path}");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        return await Testbed.Json(r);
    }

    private async Task<string> Placed(bool land = true, string node = "lab-a")
    {
        var order = Guid.NewGuid().ToString();
        var data = new Dictionary<string, object?> { ["CorrelationId"] = order, ["TenantId"] = _renter, ["Size"] = "small", ["Image"] = "ghcr.io/example/train:1.2", ["DeadlineSeconds"] = 600 };
        if (land) data["Land"] = true;
        await Ok(Send(_agent, _renter, "run-job", data));
        _factory.Market.Up(_host, node);
        _factory.Market.Place(order, _host, node);
        return order;
    }

    private Task<HttpResponseMessage> Begin(string order, string name, long bytes = 10) =>
        Send(_node, _host, "begin-job-landing", new { TenantId = _host, Node = "lab-a", Order = order, Name = name, Bytes = bytes });

    private Task<HttpResponseMessage> Complete(string order, string upload) =>
        Send(_node, _host, "complete-job-landing", new { TenantId = _host, Node = "lab-a", Order = order, Upload = upload, Sha256 = Sha });

    private async Task<string> Land(string order, string name, long bytes = 10)
    {
        var answer = (await Ok(Begin(order, name, bytes))).GetProperty("answer");
        var upload = answer.GetProperty("upload").GetString()!;
        _factory.Objects.PutSize($"_uploads/stage/{upload}", bytes);
        await Ok(Complete(order, upload));
        return upload;
    }

    private async Task End(string order, string end)
    {
        await Ok(Send(_node, _host, "report-facts", new
        {
            TenantId = _host, Node = "lab-a",
            Facts = new[] { "JobStarted", end }.Select(type => new
            {
                specversion = "1.0", id = Guid.NewGuid().ToString(), source = "best-peer/lab-a", type, time = DateTime.UtcNow.ToString("O"), datacontenttype = "application/json",
                correlationid = order, data = new { job = order }
            })
        }));
    }

    [Test]
    public async Task A_landed_file_is_an_object_of_the_ordering_account_counted_on_the_order()
    {
        var order = await Placed();
        var answer = (await Ok(Begin(order, "clip-1.mp4", 10))).GetProperty("answer");
        var upload = answer.GetProperty("upload").GetString()!;
        Assert.That(answer.GetProperty("url").GetString(), Does.Contain(upload), "a url for this upload's stage alone");
        _factory.Objects.PutSize($"_uploads/stage/{upload}", 10);
        await Ok(Complete(order, upload));

        Assert.That((await Query(_agent, _renter, "get-storage")).ToString(), Does.Contain($"landed/{order}/clip-1.mp4"));
        var landed = (await Query(_agent, _renter, $"get-job-output?order={order}")).GetProperty("landed");
        Assert.That((landed.GetProperty("count").GetInt32(), landed.GetProperty("bytes").GetInt64(), landed.GetProperty("prefix").GetString()), Is.EqualTo((1, 10L, $"landed/{order}/")));
    }

    [Test]
    public async Task Completing_twice_stores_and_counts_once()
    {
        var order = await Placed();
        var upload = await Land(order, "a.bin");
        await Ok(Complete(order, upload));

        Assert.That((await Query(_agent, _renter, $"get-job-output?order={order}")).GetProperty("landed").GetProperty("count").GetInt32(), Is.EqualTo(1));
    }

    [Test]
    public async Task What_landed_stands_after_the_order_fails_and_the_last_sweep_lands_too()
    {
        var order = await Placed();
        await Land(order, "before.bin");
        await End(order, "JobFailed");
        await Land(order, "swept-at-the-end.bin");

        Assert.That((await Query(_agent, _renter, "get-storage")).ToString(), Does.Contain("before.bin").And.Contain("swept-at-the-end.bin"));
    }

    [TestCase("../other")]
    [TestCase("a/b")]
    [TestCase(".hidden")]
    [TestCase("no spaces")]
    public async Task A_name_that_is_not_one_plain_segment_is_refused_by_name(string name)
    {
        var order = await Placed();
        Assert.That(await Refused(Begin(order, name)), Does.StartWith("Name:"));
    }

    [Test]
    public async Task A_landed_name_is_never_replaced()
    {
        var order = await Placed();
        await Land(order, "a.bin");
        Assert.That(await Refused(Begin(order, "a.bin")), Does.Contain("landed already"));
    }

    [Test]
    public async Task An_order_that_did_not_ask_lands_nothing()
    {
        var order = await Placed(land: false);
        Assert.That(await Refused(Begin(order, "a.bin")), Does.StartWith("Order:").And.Contain("did not ask"));
        Assert.That((await Query(_agent, _renter, $"get-job-output?order={order}")).TryGetProperty("landed", out _), Is.False);
    }

    [Test]
    public async Task A_node_cannot_land_for_an_order_it_does_not_run_nor_finish_another_orders_upload()
    {
        var mine = await Placed();
        await Testbed.NodeKeyFor(_factory, _host, "lab-b");
        var elsewhere = await Placed(node: "lab-b");
        Assert.That(await Refused(Begin(elsewhere, "a.bin")), Does.StartWith("Order:"));

        var second = await Placed();
        var upload = (await Ok(Begin(mine, "a.bin"))).GetProperty("answer").GetProperty("upload").GetString()!;
        _factory.Objects.PutSize($"_uploads/stage/{upload}", 10);
        Assert.That(await Refused(Complete(second, upload)), Does.StartWith("Upload:"));
    }

    [Test]
    public async Task A_renter_cannot_send_what_a_node_sends()
    {
        var order = await Placed();
        var r = await Send(_agent, _renter, "begin-job-landing", new { TenantId = _renter, Order = order, Name = "a.bin", Bytes = 1 });
        Assert.That(r.StatusCode, Is.Not.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task A_file_past_a_single_put_is_refused_by_its_size()
    {
        var order = await Placed();
        Assert.That(await Refused(Begin(order, "big.bin", 6L * 1024 * 1024 * 1024)), Does.StartWith("Bytes:"));
    }

    [Test]
    public async Task Past_the_setting_a_file_is_refused_and_the_refusal_names_it()
    {
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        await Ok(admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "jobs.landed_per_order", Value = 1 })));
        var order = await Placed();
        await Land(order, "a.bin");
        Assert.That(await Refused(Begin(order, "b.bin")), Does.Contain("jobs.landed_per_order"));
    }

    [Test]
    public async Task A_job_faster_than_the_fold_is_held_to_the_setting_all_the_same()
    {
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        await Ok(admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "jobs.landed_per_order", Value = 1 })));
        var order = await Placed();
        _factory.Market.LandingsBehind = true;
        await Land(order, "a.bin");
        Assert.That(await Refused(Begin(order, "b.bin")), Does.Contain("jobs.landed_per_order"));
    }

    [Test]
    public async Task Asking_again_for_a_name_replaces_the_earlier_try_so_retries_hold_no_room_and_no_open_upload()
    {
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        await Ok(admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "storage.max_open_uploads", Value = 1 })));
        var order = await Placed();
        var first = (await Ok(Begin(order, "big.bin"))).GetProperty("answer").GetProperty("upload").GetString()!;
        var second = (await Ok(Begin(order, "big.bin"))).GetProperty("answer").GetProperty("upload").GetString()!;
        Assert.That(second, Is.Not.EqualTo(first));
        Assert.That(await Refused(Complete(order, first)), Does.Contain("no landing of this order"), "the earlier try is gone");
        _factory.Objects.PutSize($"_uploads/stage/{second}", 10);
        await Ok(Complete(order, second));
    }

    [Test]
    public async Task A_completion_whose_sha_ends_in_a_new_line_is_refused_before_anything_is_stored()
    {
        var order = await Placed();
        var upload = (await Ok(Begin(order, "a.bin"))).GetProperty("answer").GetProperty("upload").GetString()!;
        _factory.Objects.PutSize($"_uploads/stage/{upload}", 10);
        var message = await Refused(Send(_node, _host, "complete-job-landing", new { TenantId = _host, Node = "lab-a", Order = order, Upload = upload, Sha256 = Sha + "\n" }));
        Assert.That(message, Does.Contain("Sha256"));
    }

    [Test]
    public async Task An_order_that_lands_is_refused_where_there_is_no_object_storage()
    {
        using var bare = _factory.WithWebHostBuilder(b => b.UseSetting("Storage:Endpoint", ""));
        using var agent = bare.CreateClient();
        agent.DefaultRequestHeaders.Add(AuthConstants.ApiKeyHeaderName, await Testbed.KeyFor(_factory, _renter));
        var message = await Refused(agent.PostAsync($"{Surface(_renter)}/commands", Testbed.Envelope("run-job", "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _renter, Size = "small", Image = "ghcr.io/example/train:1.2", DeadlineSeconds = 600, Land = true })));
        Assert.That(message, Does.Contain("lands nothing here"));
    }

    [Test]
    public async Task The_menu_gives_each_size_a_download_range_or_unknown_and_the_input_window()
    {
        var menu = await Query(_agent, _renter, "get-menu");
        var small = menu.GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "small");
        Assert.That(small.GetProperty("download_bytes_per_second").ValueKind, Is.EqualTo(JsonValueKind.Null), "nothing measured yet: unknown");
        Assert.That(menu.GetProperty("input_seconds").GetInt32(), Is.EqualTo(3600));

        async Task Report(string name, long rate, DateTime measured)
        {
            var (key, node, _) = await Testbed.NodeKeyFor(_factory, _host, name);
            using var client = _factory.WithKey(key);
            await Ok(client.PostAsync($"/api/best/tenants/{_host}/commands", Testbed.Envelope("report-readings", "ReportReadings", new
            {
                TenantId = _host, Node = node, Driver = "580.95", Contract = 2, HostMemoryBytes = 200L * 1024 * 1024 * 1024,
                DownloadBytesPerSecond = rate, DownloadMeasuredAt = measured.ToString("O"),
                Devices = new[]
                {
                    new
                    {
                        id = "GPU-a100", vendor = "nvidia", name = "NVIDIA A100 80GB PCIe", memory = new { total_bytes = 80L * 1024 * 1024 * 1024, free_bytes = 80L * 1024 * 1024 * 1024 },
                        compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
                    }
                }
            })));
            _factory.Market.Up(_host, node);
        }
        var older = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);
        await Report("lab-r1", 4_000_000, older);
        await Report("lab-r2", 90_000_000, older.AddHours(5));

        menu = await Query(_agent, _renter, "get-menu");
        var rate = menu.GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "small").GetProperty("download_bytes_per_second");
        Assert.That((rate.GetProperty("low").GetInt64(), rate.GetProperty("high").GetInt64(), rate.GetProperty("measured_since").GetDateTime().ToUniversalTime()),
            Is.EqualTo((4_000_000L, 90_000_000L, older)), "a range for the size, the oldest test its age, and no node named");
        Assert.That(rate.ToString(), Does.Not.Contain("lab-r"));

        _factory.Market.Lose(_host, "lab-r1");
        menu = await Query(_agent, _renter, "get-menu");
        rate = menu.GetProperty("sizes").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "small").GetProperty("download_bytes_per_second");
        Assert.That((rate.GetProperty("low").GetInt64(), rate.GetProperty("measured_since").GetDateTime().ToUniversalTime()), Is.EqualTo((90_000_000L, older.AddHours(5))), "a node that is lost takes no order, so its test says nothing");
    }

    [Test]
    public async Task The_menu_names_only_sizes_a_node_that_offers_landing_serves()
    {
        var menu = await Query(_agent, _renter, "get-menu");
        Assert.That(menu.GetProperty("job_land").GetProperty("sizes").GetArrayLength(), Is.Zero, "no node says it offers it yet");

        var (key, node, _) = await Testbed.NodeKeyFor(_factory, _host, "lab-c");
        using var client = _factory.WithKey(key);
        await Ok(client.PostAsync($"/api/best/tenants/{_host}/commands", Testbed.Envelope("report-readings", "ReportReadings", new
        {
            TenantId = _host, Node = node, Driver = "580.95", Contract = 2, HostMemoryBytes = 200L * 1024 * 1024 * 1024, JobLand = true,
            Devices = new[]
            {
                new
                {
                    id = "GPU-a100", vendor = "nvidia", name = "NVIDIA A100 80GB PCIe", memory = new { total_bytes = 80L * 1024 * 1024 * 1024, free_bytes = 80L * 1024 * 1024 * 1024 },
                    compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
                }
            }
        })));
        menu = await Query(_agent, _renter, "get-menu");
        Assert.That(menu.GetProperty("job_land").GetProperty("sizes").EnumerateArray().Select(s => s.GetString()), Does.Contain("small"));
    }
}
