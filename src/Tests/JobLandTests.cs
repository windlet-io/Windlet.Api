using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Windlet.Api.Auth;

namespace Windlet.Tests;

/// <summary>
/// An order that lands its results (Windlet.Ui#108): run-job takes Land, a node says it offers it in its readings, and the node an order runs on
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
        _host = _renter;
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _renter));
        _node = _factory.WithKey((await Testbed.OwnCardFor(_factory, _host, "lab-a", up: false)).Key);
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
        var data = new Dictionary<string, object?> { ["CorrelationId"] = order, ["TenantId"] = _renter, ["Model"] = Testbed.OwnModel, ["Image"] = "ghcr.io/example/train:1.2", ["DeadlineSeconds"] = 600 };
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
                specversion = "1.0", id = Guid.NewGuid().ToString(), source = "windlet-node/lab-a", type, time = DateTime.UtcNow.ToString("O"), datacontenttype = "application/json",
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
    public async Task An_account_with_its_own_store_has_its_node_write_each_file_there_and_the_platform_keeps_where_and_nothing_else()
    {
        const string store = "azure-blob:https://teamacct.blob.core.windows.net/runs/windlet";
        await Ok(Send(_agent, _renter, "set-setting", new { TenantId = _renter, Name = "storage.own_store", Value = store }));
        var order = await Placed();

        var answer = (await Ok(Begin(order, "model.bin", 10))).GetProperty("answer");
        var upload = answer.GetProperty("upload").GetString()!;
        Assert.Multiple(() =>
        {
            Assert.That((answer.GetProperty("store").GetProperty("url").GetString(), answer.GetProperty("store").GetProperty("key").GetString()), Is.EqualTo((store, $"windlet/landed/{order}/model.bin")));
            Assert.That(answer.TryGetProperty("url", out _), Is.False, "no url of the platform's storage");
        });
        Assert.That((await Ok(Begin(order, "model.bin", 10))).GetProperty("answer").GetProperty("upload").GetString(), Is.EqualTo(upload), "asked again before it completes, the same upload");
        await Ok(Complete(order, upload));
        await Ok(Complete(order, upload));

        var landed = (await Query(_agent, _renter, $"get-job-output?order={order}")).GetProperty("landed");
        var storage = (await Query(_agent, _renter, "get-storage")).ToString();
        var read = (await Query(_agent, _renter, $"get-order?order={order}")).GetProperty("order");
        Assert.Multiple(() =>
        {
            Assert.That((landed.GetProperty("count").GetInt32(), landed.GetProperty("bytes").GetInt64()), Is.EqualTo((1, 10L)), "completing twice counts once");
            Assert.That((landed.GetProperty("store").GetProperty("url").GetString(), landed.GetProperty("store").GetProperty("prefix").GetString()), Is.EqualTo((store, $"windlet/landed/{order}/")));
            Assert.That(landed.TryGetProperty("prefix", out _), Is.False);
            Assert.That(storage, Does.Not.Contain($"landed/{order}/"), "nothing on the platform's storage");
            Assert.That(read.GetProperty("landed_store").GetProperty("prefix").GetString(), Is.EqualTo($"windlet/landed/{order}/"));
        });
        Assert.That(await Refused(Begin(order, "huge.bin", 5000L * 1024 * 1024 + 1)), Does.Contain("in the account's own store"), "past one Put Blob");

        await Ok(Begin(order, "left.bin", 10));
        var sweeper = new Windlet.Services.Storage.UploadSweeper(_factory.Objects, _factory.Accounting, new Windlet.Contracts.Model.AppSettings { Storage = { Endpoint = "x", Bucket = "b" } }, new Later(DateTime.UtcNow.AddHours(25)), Microsoft.Extensions.Logging.Abstractions.NullLogger<Windlet.Services.Storage.UploadSweeper>.Instance);
        Assert.That(await sweeper.SweepAsync(), Is.EqualTo(1), "the landing begun and never completed goes; the one that landed stays");
        Assert.That((await _factory.Objects.ListAsync("_landed/")).Count, Is.EqualTo(1), "the record of the name that landed, apart from the open uploads");
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        await Ok(admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "jobs.landed_per_order", Value = 2 })));
        Assert.That((await Ok(Begin(order, "left.bin", 10))).GetProperty("answer").GetProperty("upload").GetString(), Is.Not.Empty, "a landing begun and not completed holds no slot, so the last one may be asked again");
        await Ok(admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "storage.max_open_uploads", Value = 1 })));
        Assert.That((await Ok(Begin(order, "left.bin", 10))).GetProperty("answer").TryGetProperty("store", out _), Is.True, "the same name asked again is not one more");
        Assert.That(await Refused(Begin(order, "other.bin", 10)), Does.Contain("storage.max_open_uploads"), "a second begun and not completed is one too many");
        Assert.That(await Refused(Begin(order, "model.bin", 10)), Does.Contain("landed already"), "a name that landed is still refused after the sweep");
    }

    [Test]
    public async Task An_orders_files_all_land_where_its_first_did_when_the_setting_changes_while_it_runs()
    {
        var order = await Placed();
        await Land(order, "a.bin");
        await Ok(Send(_agent, _renter, "set-setting", new { TenantId = _renter, Name = "storage.own_store", Value = "s3:https://s3.team.example/runs?region=eu-west-1" }));
        Assert.That(await Refused(Begin(order, "a.bin")), Does.Contain("landed already"));
        var next = (await Ok(Begin(order, "b.bin"))).GetProperty("answer");
        Assert.That((next.TryGetProperty("url", out _), next.TryGetProperty("store", out _)), Is.EqualTo((true, false)), "still the platform's storage");

        var other = await Placed();
        var first = (await Ok(Begin(other, "c.bin"))).GetProperty("answer");
        await Ok(Complete(other, first.GetProperty("upload").GetString()!));
        await Ok(Send(_agent, _renter, "set-setting", new { TenantId = _renter, Name = "storage.own_store", Value = "azure-blob:https://teamacct.blob.core.windows.net/runs" }));
        var then = (await Ok(Begin(other, "d.bin"))).GetProperty("answer");
        Assert.That(then.GetProperty("store").GetProperty("url").GetString(), Is.EqualTo("s3:https://s3.team.example/runs?region=eu-west-1"), "still the store its first file went to");
        await Ok(Send(_agent, _renter, "set-setting", new { TenantId = _renter, Name = "storage.own_store", Value = "windlet" }));
        Assert.That(await Refused(Begin(other, "c.bin")), Does.Contain("landed already"));
        Assert.That((await Ok(Begin(other, "e.bin"))).GetProperty("answer").TryGetProperty("store", out _), Is.True, "and after the setting goes back to windlet");
    }

    [Test]
    public async Task An_order_whose_first_file_is_still_uploading_to_the_platform_lands_its_next_there_too()
    {
        var order = await Placed();
        var first = (await Ok(Begin(order, "a.bin", 10))).GetProperty("answer");
        Assert.That(first.TryGetProperty("url", out _), Is.True);
        await Ok(Send(_agent, _renter, "set-setting", new { TenantId = _renter, Name = "storage.own_store", Value = "s3:https://s3.team.example/runs?region=eu-west-1" }));
        var next = (await Ok(Begin(order, "b.bin", 10))).GetProperty("answer");
        Assert.That((next.TryGetProperty("url", out _), next.TryGetProperty("store", out _)), Is.EqualTo((true, false)), "where its first file went, though that one has not completed");
    }

    private sealed class Later(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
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
        var message = await Refused(agent.PostAsync($"{Surface(_renter)}/commands", Testbed.Envelope("run-job", "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _renter, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", DeadlineSeconds = 600, Land = true })));
        Assert.That(message, Does.Contain("lands nothing here"));
    }

    [Test]
    public async Task The_menu_gives_the_input_window()
    {
        var menu = await Query(_agent, _renter, "get-menu");
        Assert.That(menu.GetProperty("input_seconds").GetInt32(), Is.EqualTo(3600));
        Assert.That(menu.TryGetProperty("sizes", out _) || menu.TryGetProperty("job_land", out _), Is.False, "no size, and no job_land: a node of the account's says it lands (Windlet.Ui#234)");
    }

}
