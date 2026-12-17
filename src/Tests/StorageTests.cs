using System.Net;
using System.Text.Json;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Storage;

namespace Windlet.Tests;

[TestFixture]
public class StorageTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private WindletServerFactory _factory = null!;
    private string _account = null!;
    private string _other = null!;
    private string _host = null!;
    private HttpClient _agent = null!;
    private HttpClient _otherAgent = null!;
    private HttpClient _node = null!;
    private HttpClient _platform = null!;

    private FakeObjectStore Store => _factory.Objects;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _account = Guid.NewGuid().ToString();
        _other = Guid.NewGuid().ToString();
        _host = _account;
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _account));
        _otherAgent = _factory.WithKey(await Testbed.KeyFor(_factory, _other));
        _node = _factory.WithKey((await Testbed.OwnCardFor(_factory, _host, "lab-a", up: false)).Key);
        _platform = _factory.AsPlatform();
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _otherAgent.Dispose();
        _node.Dispose();
        _platform.Dispose();
        _factory.Dispose();
    }

    private static string Surface(string account) => $"/api/best/tenants/{account}";

    private Task<HttpResponseMessage> Send(HttpClient client, string account, string schema, object data) =>
        client.PostAsync($"{Surface(account)}/commands", Testbed.Envelope(schema, schema, data));

    private async Task<JsonElement> Ok(Task<HttpResponseMessage> response)
    {
        var r = await response;
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        return await Testbed.Json(r);
    }

    private async Task<(HttpStatusCode Status, string Code, string Message)> Refused(Task<HttpResponseMessage> response)
    {
        var r = await response;
        var body = await Testbed.Json(r);
        var error = body.GetProperty("error");
        return (r.StatusCode, error.GetProperty("code").GetString()!, error.GetProperty("message").GetString()!);
    }

    private async Task<JsonElement> Query(HttpClient client, string account, string path)
    {
        var r = await client.GetAsync($"{Surface(account)}/queries/{path}");
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK), await r.Content.ReadAsStringAsync());
        return await Testbed.Json(r);
    }

    private static string Stage(JsonElement answer) => $"_uploads/stage/{answer.GetProperty("upload").GetString()}";

    private async Task Store1(string account, HttpClient client, string key, long bytes, bool put = true)
    {
        var answer = (await Ok(Send(client, account, "request-upload", new { TenantId = account, Key = key, Bytes = bytes }))).GetProperty("answer");
        if (put) Store.PutSize(Stage(answer), bytes);
        await Ok(Send(client, account, "complete-upload", new { TenantId = account, Upload = answer.GetProperty("upload").GetString() }));
    }

    private async Task<string> Order(HttpClient client, string account, object? inputs = null)
    {
        var id = Guid.NewGuid().ToString();
        var data = new Dictionary<string, object?>
        {
            ["CorrelationId"] = id, ["TenantId"] = account, ["Model"] = Testbed.OwnModel, ["Image"] = "ghcr.io/example/train:1.2", ["DeadlineSeconds"] = 600
        };
        if (inputs is not null) data["Inputs"] = inputs;
        await Ok(Send(client, account, "run-job", data));
        return id;
    }

    private async Task<string> RunToEnd(string order, string end = "JobFinished")
    {
        _factory.Market.Up(_host, "lab-a");
        _factory.Market.Place(order, _host, "lab-a");
        await Ok(Send(_node, _host, "report-facts", new { TenantId = _host, Node = "lab-a", Facts = new[] { Fact("JobStarted", order), Fact(end, order) } }));
        return order;
    }

    private static object Fact(string type, string order, object? data = null) => new
    {
        specversion = "1.0", id = Guid.NewGuid().ToString(), source = "windlet-node/lab-a", type, time = DateTime.UtcNow.ToString("O"), datacontenttype = "application/json",
        correlationid = order, data = data ?? new { job = order }
    };

    [TestCase("data/train.csv", true)]
    [TestCase("a.b_c-d/E.txt", true)]
    [TestCase("", false)]
    [TestCase("/abs", false)]
    [TestCase("dir/", false)]
    [TestCase("a//b", false)]
    [TestCase("a/./b", false)]
    [TestCase("a/../b", false)]
    [TestCase("sp ace", false)]
    [TestCase("ünï", false)]
    [TestCase("orders/x", false)]
    public void A_key_is_held_to_the_rules(string key, bool ok) =>
        Assert.That(ObjectKeys.Refusal(key, "Key") is null, Is.EqualTo(ok), key);

    [Test]
    public void A_key_is_bounded_in_bytes_and_segments()
    {
        Assert.That(ObjectKeys.Refusal(new string('a', 256), "Key"), Is.Null);
        Assert.That(ObjectKeys.Refusal(new string('a', 257), "Key"), Does.Contain("256"));
        Assert.That(ObjectKeys.Refusal(string.Join('/', Enumerable.Repeat("a", 32)), "Key"), Is.Null);
        Assert.That(ObjectKeys.Refusal(string.Join('/', Enumerable.Repeat("a", 33)), "Key"), Does.Contain("segments"));
    }

    [Test]
    public async Task A_refused_key_is_a_400_naming_its_field()
    {
        var (status, code, message) = await Refused(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "../x", Bytes = 10 }));
        Assert.That((status, code), Is.EqualTo((HttpStatusCode.BadRequest, "INVALID_PAYLOAD")));
        Assert.That(message, Does.StartWith("Key:"));
        Assert.That((await Refused(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "orders/x", Bytes = 10 }))).Message, Does.Contain("platform's"));
    }

    [Test]
    public async Task A_small_object_is_one_put_and_stored_once_completed_and_listed_from_the_facts()
    {
        var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "data/train.csv", Bytes = 1000 }))).GetProperty("answer");
        var upload = answer.GetProperty("upload").GetString()!;
        Assert.Multiple(() =>
        {
            Assert.That(answer.GetProperty("single").GetProperty("url").GetString(), Does.StartWith($"https://store.test/{Stage(answer)}").And.Contain("X-Amz-Expires=900").And.Contain("content-length=1000"), "staged, and the declared size signed");
            Assert.That(answer.TryGetProperty("multipart", out _), Is.False);
            Assert.That(answer.GetProperty("expires_at").GetDateTime(), Is.GreaterThan(DateTime.UtcNow));
        });

        Assert.That((await Query(_agent, _account, "get-storage")).GetProperty("objects").GetArrayLength(), Is.Zero, "not stored until completed");
        Store.PutBytes(Stage(answer), new byte[1000]);
        await Ok(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = upload }));
        await Ok(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = upload }));

        var storage = await Query(_agent, _account, "get-storage");
        Assert.Multiple(() =>
        {
            Assert.That(storage.GetProperty("objects").EnumerateArray().Select(o => (o.GetProperty("key").GetString(), o.GetProperty("bytes").GetInt64())), Is.EqualTo(new[] { ("data/train.csv", 1000L) }));
            Assert.That(storage.GetProperty("used_bytes").GetInt64(), Is.EqualTo(1000));
            Assert.That(storage.GetProperty("quota_bytes").GetInt64(), Is.EqualTo(50 * GiB));
            Assert.That(storage.GetProperty("over_quota").GetBoolean(), Is.False);
            Assert.That(_factory.Accounting.Sent.Count(r => r.DataSchema!.ToString().StartsWith("record-object-stored")), Is.EqualTo(2), "sent again, recorded once by its upload");
            Assert.That(_factory.Accounting.ObjectsOf(_account), Has.Count.EqualTo(1));
        });
        var url = await Query(_agent, _account, "get-object-url?key=data/train.csv");
        Assert.That(url.GetProperty("url").GetString(), Does.StartWith($"https://store.test/{_account}/data/train.csv"));
    }

    [Test]
    public async Task Get_object_url_on_a_file_of_an_order_output_names_get_job_output_with_its_path()
    {
        var order = Guid.NewGuid().ToString();
        var (status, code, message) = await Refused(_agent.GetAsync($"{Surface(_account)}/queries/get-object-url?key={Uri.EscapeDataString($"orders/{order}/peft/adapter_config.json")}"));
        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(code, Is.EqualTo("INVALID_PARAMETER"));
            Assert.That(message, Does.Contain($"get-job-output with order = {order} and path = peft/adapter_config.json").And.Contain("range"));
        });
        async Task<string> MessageOf(string key) => (await Refused(_agent.GetAsync($"{Surface(_account)}/queries/get-object-url?key={Uri.EscapeDataString(key)}"))).Message;
        Assert.That(await MessageOf($"orders/{order}/../x"), Does.Contain(". or ..").And.Not.Contain("get-job-output"), "a key's shape is refused first");
        Assert.That(await MessageOf($"orders/{order}//x"), Does.Contain("empty segment").And.Not.Contain("get-job-output"));
        Assert.That(await MessageOf($"orders/{order}/output.tar"), Does.Not.Contain("path ="), "the archive is not a file of it");
        Assert.That(await MessageOf($"orders/{order}/output.tar.gz"), Does.Not.Contain("path ="));
        Assert.That(await MessageOf($"orders/{order}/results.md"), Does.Not.Contain("path ="), "the order's results are get-order-results'");
        Assert.That(await MessageOf($"orders/{order}/peft/results.md"), Does.Contain($"get-job-output with order = {order} and path = peft/results.md"), "a model's results not uploaded may still be a file of the output");
    }

    [Test]
    public async Task An_upload_whose_bytes_differ_from_the_declared_size_is_deleted_and_refused_by_field_Bytes()
    {
        var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "d.bin", Bytes = 1000 }))).GetProperty("answer");
        Store.PutBytes(Stage(answer), new byte[999]);
        var (status, _, message) = await Refused(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = answer.GetProperty("upload").GetString() }));
        Assert.That((status, message), Is.EqualTo((HttpStatusCode.BadRequest, message)));
        Assert.That(message, Does.StartWith("Bytes:"));
        Assert.That(Store.Has($"{_account}/d.bin"), Is.False);
        Assert.That(_factory.Accounting.ObjectsOf(_account), Is.Empty);
    }

    [Test]
    public async Task A_large_object_is_a_multipart_plan_with_a_part_size_that_grows_and_fresh_urls_on_request()
    {
        await SetQuota(10 * 1024 * GiB);
        var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "big.bin", Bytes = 2 * GiB }))).GetProperty("answer");
        var multipart = answer.GetProperty("multipart");
        Assert.Multiple(() =>
        {
            Assert.That(multipart.GetProperty("part_bytes").GetInt64(), Is.EqualTo(64L * 1024 * 1024));
            Assert.That(multipart.GetProperty("parts_total").GetInt32(), Is.EqualTo(32));
            Assert.That(multipart.GetProperty("parts").GetArrayLength(), Is.EqualTo(32));
            Assert.That(multipart.GetProperty("parts")[0].GetProperty("url").GetString(), Does.Contain("partNumber=1"));
            Assert.That(answer.TryGetProperty("single", out _), Is.False);
        });
        var upload = answer.GetProperty("upload").GetString()!;
        var more = await Query(_agent, _account, $"get-upload-parts?upload={upload}&from=31&limit=10");
        Assert.That(more.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("number").GetInt32()), Is.EqualTo(new[] { 31, 32 }));
        Assert.That(more.GetProperty("next").ValueKind, Is.EqualTo(JsonValueKind.Null));

        var huge = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "huge.bin", Bytes = 5L * 1024 * GiB }))).GetProperty("answer");
        Assert.That(huge.GetProperty("multipart").GetProperty("part_bytes").GetInt64(), Is.EqualTo((5L * 1024 * GiB + 9999) / 10000), "past 640 GB the part size grows so 10,000 parts hold it");
        Assert.That(huge.GetProperty("multipart").GetProperty("parts").GetArrayLength(), Is.EqualTo(1000), "the answer carries the first thousand; get-upload-parts the rest");
    }

    [Test]
    public async Task A_shape_single_upload_takes_up_to_five_GiB_in_one_put_and_a_multipart_one_completes_from_its_parts()
    {
        var single = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "five.bin", Bytes = 3 * GiB, Shape = "single" }))).GetProperty("answer");
        Assert.That(single.TryGetProperty("single", out _), Is.True);

        var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "multi.bin", Bytes = GiB + 1 }))).GetProperty("answer");
        var id = answer.GetProperty("upload").GetString()!;
        var open = Store.Keys.Count;
        var uploadId = answer.GetProperty("multipart").GetProperty("parts")[0].GetProperty("url").GetString()!.Split("uploadId=")[1].Split('&')[0];
        var total = answer.GetProperty("multipart").GetProperty("parts_total").GetInt32();
        var partBytes = answer.GetProperty("multipart").GetProperty("part_bytes").GetInt64();
        for (var n = 1; n <= total; n++) Store.PutPart(uploadId, n, n < total ? partBytes : GiB + 1 - partBytes * (total - 1));
        var parts = Enumerable.Range(1, total).Select(n => new { Number = n, ETag = $"\"e{n}\"" }).ToArray();
        await Ok(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = id, Parts = parts }));
        Assert.That(_factory.Accounting.ObjectsOf(_account).Single(o => o.Key == "multi.bin").Bytes, Is.EqualTo(GiB + 1));
        Assert.That(open, Is.GreaterThan(0));
        Assert.That((await Refused(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = single.GetProperty("upload").GetString() }))).Message, Does.StartWith("Upload:"), "nothing PUT yet");
    }

    [Test]
    public async Task Another_account_reads_none_of_it_and_cannot_complete_or_abort_its_upload()
    {
        var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "mine.bin", Bytes = 10 }))).GetProperty("answer");
        Store.PutSize(Stage(answer), 10);
        var upload = answer.GetProperty("upload").GetString();
        Assert.That((await Refused(Send(_otherAgent, _other, "complete-upload", new { TenantId = _other, Upload = upload }))).Message, Does.StartWith("Upload:"));
        Assert.That((await Refused(Send(_otherAgent, _other, "abort-upload", new { TenantId = _other, Upload = upload }))).Message, Does.StartWith("Upload:"));
        await Ok(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = upload }));

        Assert.That((await Query(_otherAgent, _other, "get-storage")).GetProperty("objects").GetArrayLength(), Is.Zero);
        var url = await _otherAgent.GetAsync($"{Surface(_other)}/queries/get-object-url?key=mine.bin");
        Assert.That(url.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await Testbed.Json(url)).GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("OBJECT_NOT_FOUND"));
        var tenantMismatch = await Send(_otherAgent, _account, "request-upload", new { TenantId = _account, Key = "x", Bytes = 1 });
        Assert.That(tenantMismatch.StatusCode, Is.AnyOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized), "the route's account is the caller's");
    }

    [Test]
    public async Task An_upload_its_client_lost_is_found_counted_and_aborted_through_the_surface_alone()
    {
        await SetQuota(GiB);
        await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "lost.bin", Bytes = GiB - 10 }));

        var (_, _, message) = await Refused(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "next.bin", Bytes = GiB / 2 }));
        Assert.That(message, Does.Contain($"Open uploads hold {GiB - 10}").And.Contain("get-open-uploads").And.Contain("abort-upload"));

        var storage = await Query(_agent, _account, "get-storage");
        Assert.That((storage.GetProperty("used_bytes").GetInt64(), storage.GetProperty("open_uploads_bytes").GetInt64()), Is.EqualTo((0L, GiB - 10)));

        var open = await Query(_agent, _account, "get-open-uploads");
        var lost = open.GetProperty("uploads").EnumerateArray().Single();
        Assert.That((lost.GetProperty("key").GetString(), lost.GetProperty("bytes").GetInt64(), open.GetProperty("open_bytes").GetInt64()), Is.EqualTo(("lost.bin", GiB - 10, GiB - 10)));
        Assert.That(lost.GetProperty("swept_at").GetDateTime(), Is.GreaterThan(lost.GetProperty("opened_at").GetDateTime()));

        Assert.That((await Query(_otherAgent, _other, "get-open-uploads")).GetProperty("uploads").GetArrayLength(), Is.Zero, "an account reads its own alone");

        await Ok(Send(_agent, _account, "abort-upload", new { TenantId = _account, Upload = lost.GetProperty("upload").GetString() }));
        Assert.That((await Query(_agent, _account, "get-open-uploads")).GetProperty("open_bytes").GetInt64(), Is.Zero);
        await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "next.bin", Bytes = GiB / 2 }));
    }

    [Test]
    [NonParallelizable] // it changes a process-wide static the other fixtures read (Windlet.Ui#193)
    public async Task A_completion_slower_than_a_clients_wait_says_to_ask_again_and_finishes()
    {
        var wait = StorageCommands.FinishWait;
        StorageCommands.FinishWait = TimeSpan.FromMilliseconds(100);
        try
        {
            var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "large.bin", Bytes = 5 }))).GetProperty("answer");
            var upload = answer.GetProperty("upload").GetString();
            Store.PutSize(Stage(answer), 5);
            Store.SlowCopy = new TaskCompletionSource();

            for (var i = 0; i < 2; i++)
            {
                var (status, code, message) = await Refused(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = upload }));
                Assert.That((status, code), Is.EqualTo((HttpStatusCode.ServiceUnavailable, "UNAVAILABLE")));
                Assert.That(message, Does.Contain("being finished").And.Contain("safe"));
            }
            Assert.That(Store.Copies, Is.EqualTo(1), "asking again joins the move under way");

            Store.SlowCopy.SetResult();
            Store.SlowCopy = null;
            await Ok(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = upload }));
            Assert.That((await Query(_agent, _account, "get-storage")).GetProperty("objects").EnumerateArray().Select(o => o.GetProperty("key").GetString()), Does.Contain("large.bin"));
            Assert.That(Store.Copies, Is.EqualTo(1));
        }
        finally
        {
            StorageCommands.FinishWait = wait;
        }
    }

    [Test]
    [NonParallelizable] // it changes a process-wide static the other fixtures read (Windlet.Ui#193)
    public async Task A_completion_asked_again_as_its_move_ends_answers_success_and_never_says_to_upload()
    {
        var wait = StorageCommands.FinishWait;
        StorageCommands.FinishWait = TimeSpan.FromMilliseconds(100);
        try
        {
            var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "large.bin", Bytes = 5 }))).GetProperty("answer");
            var upload = answer.GetProperty("upload").GetString();
            var stage = Stage(answer);
            Store.PutSize(stage, 5);
            var slow = Store.SlowCopy = new TaskCompletionSource();
            await Refused(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = upload }));

            Store.BeforeSize = async () =>
            {
                Store.SlowCopy = null;
                slow.SetResult();
                while (Store.Has(stage)) await Task.Delay(5);
            };
            await Ok(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = upload }));
            Assert.That((await Query(_agent, _account, "get-storage")).GetProperty("objects").EnumerateArray().Select(o => o.GetProperty("key").GetString()), Does.Contain("large.bin"));
        }
        finally
        {
            StorageCommands.FinishWait = wait;
        }
    }

    [Test]
    public async Task What_open_uploads_hold_is_told_on_the_first_page_and_a_store_that_cannot_answer_leaves_the_objects_readable()
    {
        await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "open.bin", Bytes = 5 }));
        Assert.That((await Query(_agent, _account, "get-storage")).GetProperty("open_uploads_bytes").GetInt64(), Is.EqualTo(5));
        Assert.That((await Query(_agent, _account, "get-storage?after=a")).GetProperty("open_uploads_bytes").ValueKind, Is.EqualTo(JsonValueKind.Null), "the first page says it");

        Store.Down = true;
        try
        {
            var storage = await Query(_agent, _account, "get-storage");
            Assert.That(storage.GetProperty("open_uploads_bytes").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(storage.GetProperty("objects").ValueKind, Is.EqualTo(JsonValueKind.Array));
        }
        finally
        {
            Store.Down = false;
        }
    }

    [Test]
    public async Task An_open_upload_is_aborted_by_the_renter_and_by_the_sweep_after_24_hours()
    {
        var multipart = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "big.bin", Bytes = 2 * GiB }))).GetProperty("answer");
        var single = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "later.bin", Bytes = 10 }))).GetProperty("answer");
        await Ok(Send(_agent, _account, "abort-upload", new { TenantId = _account, Upload = multipart.GetProperty("upload").GetString() }));
        Assert.That(Store.Aborted, Has.Count.EqualTo(1));
        Assert.That(Store.Keys, Is.EquivalentTo(new[] { $"_uploads/open/{_account}/{single.GetProperty("upload").GetString()}" }));

        var open = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "again.bin", Bytes = 2 * GiB }))).GetProperty("answer");
        var clock = new FakeClock(DateTime.UtcNow.AddHours(25));
        var sweeper = new UploadSweeper(Store, _factory.Accounting, new Windlet.Contracts.Model.AppSettings { Storage = { Endpoint = "x", Bucket = "b" } }, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<UploadSweeper>.Instance);
        Assert.That(await sweeper.SweepAsync(), Is.EqualTo(2));
        Assert.That(Store.Aborted, Has.Count.EqualTo(2));
        Assert.That(Store.Keys, Is.Empty);
        Assert.That(open.GetProperty("upload").GetString(), Is.Not.Null);
    }

    private sealed class FakeClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    [Test]
    public async Task Objects_are_deleted_by_key_and_by_prefix_from_the_store_and_the_facts()
    {
        await Store1(_account, _agent, "data/a.csv", 10);
        await Store1(_account, _agent, "data/b.csv", 20);
        await Store1(_account, _agent, "keep.txt", 5);
        await Ok(Send(_agent, _account, "delete-objects", new { TenantId = _account, Key = "keep.txt" }));
        Assert.That(Store.Has($"{_account}/keep.txt"), Is.False);
        await Ok(Send(_agent, _account, "delete-objects", new { TenantId = _account, Prefix = "data/" }));
        Assert.That(_factory.Accounting.ObjectsOf(_account), Is.Empty);
        Assert.That(Store.Keys.Where(k => k.StartsWith(_account)), Is.Empty);
        Assert.That((await Refused(Send(_agent, _account, "delete-objects", new { TenantId = _account, Prefix = "orders/" }))).Message, Does.StartWith("Prefix:"));
        Assert.That((await Refused(Send(_agent, _account, "delete-objects", new { TenantId = _account, Prefix = "nothing/" }))).Message, Does.Contain("nothing is stored"));
        Assert.That((await Refused(Send(_agent, _account, "delete-objects", new { TenantId = _account, Key = "a", Prefix = "b/" }))).Message, Does.StartWith("Key:"));
    }

    private async Task SetSetting(string name, long value)
    {
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        var r = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = name, Value = value }));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
    }

    private async Task SetQuota(long bytes)
    {
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        var r = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = "storage.quota_bytes", Value = bytes }));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task Over_its_quota_an_account_is_refused_an_upload_and_an_order_by_name_and_under_it_an_upload_past_what_is_left()
    {
        await SetQuota(GiB);
        _factory.Accounting.Seed(_account, "held.bin", GiB / 2);
        var (status, code, message) = await Refused(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "x.bin", Bytes = GiB }));
        Assert.That((status, code), Is.EqualTo((HttpStatusCode.BadRequest, "INVALID_PAYLOAD")));
        Assert.That(message, Does.StartWith("Bytes:").And.Contain("quota"));

        _factory.Accounting.Seed(_account, "held2.bin", GiB / 2);
        var full = await Refused(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "x.bin", Bytes = 1 }));
        Assert.That((full.Status, full.Code), Is.EqualTo((HttpStatusCode.BadRequest, "QUOTA_EXCEEDED")));
        var order = await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2" }));
        Assert.That(order.Code, Is.EqualTo("QUOTA_EXCEEDED"));
        Assert.That((await Query(_agent, _account, "get-storage")).GetProperty("over_quota").GetBoolean(), Is.True);
    }

    [Test]
    public async Task A_replaced_key_is_counted_once_and_a_run_already_ordered_stores_its_output_over_the_quota()
    {
        await Store1(_account, _agent, "d.bin", 100);
        await Store1(_account, _agent, "d.bin", 40);
        Assert.That((await Query(_agent, _account, "get-storage")).GetProperty("used_bytes").GetInt64(), Is.EqualTo(40));

        var order = await Order(_agent, _account);
        await SetQuota(GiB);
        _factory.Accounting.Seed(_account, "fill.bin", 2 * GiB);
        await RunToEnd(order);
        await BeginAndComplete(order, 4096);
        Assert.That((await Query(_agent, _account, $"get-job-output?order={order}")).GetProperty("state").GetString(), Is.EqualTo("stored"));
    }

    [Test]
    public async Task An_order_names_its_inputs_by_key_and_prefix_and_the_expansion_is_fixed_on_the_order()
    {
        await Store1(_account, _agent, "data/a.csv", 10);
        await Store1(_account, _agent, "data/b.csv", 20);
        await Store1(_account, _agent, "model.pt", 30);
        var id = await Order(_agent, _account, new[] { "data/", "model.pt", "data/a.csv" });
        await Store1(_account, _agent, "data/c.csv", 99);

        var order = _factory.Market.Order(id)!;
        Assert.Multiple(() =>
        {
            Assert.That(order.Inputs, Is.EqualTo(new[] { "data/", "model.pt", "data/a.csv" }));
            Assert.That(order.ResolvedInputs.Select(i => (i.Key, i.Bytes)), Is.EqualTo(new[] { ("data/a.csv", 10L), ("data/b.csv", 20L), ("model.pt", 30L) }));
            Assert.That(order.DiskBytes, Is.EqualTo(50 * GiB), "an own card's disk, market.own_disk_bytes");
        });
    }

    [Test]
    public async Task An_input_that_does_not_read_is_refused_by_field_Inputs()
    {
        await Store1(_account, _agent, "data/a.csv", 10);
        await Store1(_other, _otherAgent, "theirs.csv", 10);
        await Testbed.OwnCardFor(_factory, _other, "their-node");
        var otherOrder = await Order(_otherAgent, _other);
        foreach (var bad in new[] { "missing.csv", "empty/", "theirs.csv", "../x", "orders/", "orders/nope/", $"orders/{otherOrder}/", $"orders/{Guid.NewGuid()}/" })
        {
            var r = await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", Inputs = new[] { bad } }));
            Assert.That((r.Status, r.Code, r.Message), Is.EqualTo((HttpStatusCode.BadRequest, "INVALID_PAYLOAD", r.Message)), bad);
            Assert.That(r.Message, Does.StartWith("Inputs:"), bad);
        }
        var tooMany = await Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", Inputs = Enumerable.Range(0, 101).Select(i => $"k{i}").ToArray() });
        Assert.That(tooMany.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Inputs_past_the_disk_or_a_thousand_objects_are_refused()
    {
        _factory.Accounting.Seed(_account, "huge.bin", 30 * GiB);
        var r = await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", Inputs = new[] { "huge.bin" }, DiskBytes = 20 * GiB }));
        Assert.That(r.Message, Does.StartWith("Inputs:").And.Contain("disk"));

        _factory.Accounting.Seed(_account, "x.bin", 1);
        await SetQuota(10 * GiB * 1024);
        for (var i = 0; i < 1001; i++) _factory.Accounting.Seed(_account, $"many/{i:D4}", 1);
        var many = await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", Inputs = new[] { "many/" } }));
        Assert.That(many.Message, Does.StartWith("Inputs:").And.Contain("1000"));
    }

    [Test]
    public async Task An_order_names_its_own_disk_up_to_the_menus_most_and_its_inputs_may_fill_it()
    {
        var menu = (Windlet.Services.Platform.Menu)_factory.Services.GetService(typeof(Windlet.Services.Platform.Menu))!;
        var served = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_account}/queries/get-menu"));
        Assert.That(served.GetProperty("max_disk_bytes").GetInt64(), Is.EqualTo(menu.MaxDiskBytes!.Value));

        await SetQuota(100 * GiB);
        _factory.Accounting.Seed(_account, "huge.bin", 60 * GiB);
        var id = Guid.NewGuid().ToString();
        await Ok(Send(_agent, _account, "run-job", new { CorrelationId = id, TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", Inputs = new[] { "huge.bin" }, DiskBytes = 60 * GiB + 1 }));
        var order = _factory.Market.Order(id)!;
        Assert.That((order.DiskBytes, order.PricePerSecond), Is.EqualTo((60 * GiB + 1, 0d)), "past the own card's 50 GiB, at no price");
        var read = (await Query(_agent, _account, $"get-order?order={id}")).GetProperty("order");
        Assert.That(read.GetProperty("inputs").EnumerateArray().Select(i => i.GetString()), Is.EqualTo(new[] { "huge.bin" }), "the order leads to the data it read (Windlet.Ui#235)");
        Assert.That(read.GetProperty("args").GetArrayLength(), Is.Zero, "no args sent: the image's own CMD ran (Windlet.Ui#261)");
        var listed = (await Query(_agent, _account, "get-orders")).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == id);
        Assert.That(listed.GetProperty("inputs").EnumerateArray().Select(i => i.GetString()), Is.EqualTo(new[] { "huge.bin" }));
        Assert.That(Windlet.Services.Queries.AccountQueries.OrderSchema, Does.Contain("\"inputs\"").And.Contain("get-object-url").And.Contain("get-job-output by that order"));

        var less = Guid.NewGuid().ToString();
        await Ok(Send(_agent, _account, "run-job", new { CorrelationId = less, TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", DiskBytes = 10 * GiB }));
        Assert.That(_factory.Market.Order(less)!.DiskBytes, Is.EqualTo(10 * GiB), "less than the own card's is the account's own to ask");

        var r = await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", DiskBytes = menu.MaxDiskBytes!.Value + 1 }));
        Assert.That((r.Status, r.Message), Is.EqualTo((HttpStatusCode.BadRequest, r.Message)));
        Assert.That(r.Message, Does.StartWith("DiskBytes:"));
    }

    [Test]
    public async Task A_node_reads_the_inputs_of_the_order_placed_on_it_before_it_starts_and_no_other_node_or_account_does()
    {
        await Store1(_account, _agent, "data/a.csv", 10);
        var id = await Order(_agent, _account, new[] { "data/a.csv" });
        _factory.Market.Up(_host, "lab-a");
        _factory.Market.Place(id, _host, "lab-a");

        var response = await _node.GetAsync($"{Surface(_host)}/queries/get-job-inputs?order={id}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
        var inputs = (await Testbed.Json(response)).EnumerateArray().ToList();
        Assert.That(inputs, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(inputs[0].GetProperty("key").GetString(), Is.EqualTo("data/a.csv"));
            Assert.That(inputs[0].GetProperty("bytes").GetInt64(), Is.EqualTo(10));
            Assert.That(inputs[0].GetProperty("unpack").GetBoolean(), Is.False);
            Assert.That(inputs[0].GetProperty("url").GetString(), Does.StartWith($"https://store.test/{_account}/data/a.csv"), "the ordering account's prefix, never the host's");
        });

        var (otherKey, _, _) = await Testbed.NodeKeyFor(_factory, _other, "lab-b");
        using var otherNode = _factory.WithKey(otherKey);
        Assert.That((await otherNode.GetAsync($"{Surface(_other)}/queries/get-job-inputs?order={id}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await _agent.GetAsync($"{Surface(_account)}/queries/get-job-inputs?order={id}")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK), "no renter reads the node's surface");

        await Ok(Send(_node, _host, "report-facts", new { TenantId = _host, Node = "lab-a", Facts = new[] { Fact("InputsFetched", id, new { job = id, objects = 1, bytes = 10, seconds = 2 }), Fact("JobStarted", id) } }));
        Assert.That((await _node.GetAsync($"{Surface(_host)}/queries/get-job-inputs?order={id}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "once started, nothing more to fetch");
        var late = await Send(_node, _host, "report-facts", new { TenantId = _host, Node = "lab-a", Facts = new[] { Fact("InputsFetched", id) } });
        Assert.That(late.StatusCode, Is.EqualTo(HttpStatusCode.Created), "accepted at the edge; the market records nothing once started");
    }

    private async Task<string> BeginAndComplete(string order, long bytes, string path = "checkpoint.pt")
    {
        var begun = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order }))).GetProperty("answer");
        var accountOfOrder = _factory.Market.Order(order)!.AccountId;
        var upload = begun.GetProperty("upload").GetString()!;
        Store.PutPart(upload, 1, bytes);
        var part = await Query(_node, _host, $"get-job-output-part?order={order}&part=1");
        Assert.That(part.GetProperty("url").GetString(), Does.StartWith($"https://store.test/{accountOfOrder}/orders/{order}/output.tar.gz").And.Contain("partNumber=1"));
        await Ok(Send(_node, _host, "complete-job-output", new
        {
            TenantId = _host, Order = order, Parts = new[] { new { Number = 1, ETag = "\"e1\"" } }, Files = new[] { new { Path = path, Bytes = bytes } }, FilesTruncated = false, Seconds = 3
        }));
        return upload;
    }

    [Test]
    public async Task An_account_that_names_its_own_store_has_its_nodes_write_outputs_there_and_the_platform_records_where_and_keeps_nothing()
    {
        await Ok(Send(_agent, _account, "set-setting", new { TenantId = _account, Name = "storage.own_store", Value = "s3:https://s3.team.example/models/runs?region=eu-west-1" }));
        var order = await RunToEnd(await Order(_agent, _account));

        var begun = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order, Archive = "output.tar" }))).GetProperty("answer");
        Assert.Multiple(() =>
        {
            Assert.That(begun.GetProperty("store").GetProperty("url").GetString(), Is.EqualTo("s3:https://s3.team.example/models/runs?region=eu-west-1"));
            Assert.That(begun.GetProperty("store").GetProperty("key").GetString(), Is.EqualTo($"runs/orders/{order}/output.tar"));
            Assert.That(begun.TryGetProperty("upload", out _), Is.False, "no upload in the platform's store");
            Assert.That(begun.GetProperty("part_bytes").GetInt64(), Is.GreaterThan(0));
        });
        Assert.That((await _node.GetAsync($"{Surface(_host)}/queries/get-job-output-part?order={order}&part=1")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "no part of the platform's store to sign");

        var asParts = await Refused(Send(_node, _host, "complete-job-output", new
        {
            TenantId = _host, Order = order, Parts = new[] { new { Number = 1, ETag = "\"e1\"" } }, Files = new[] { new { Path = "model.bin", Bytes = 9L, Offset = 512L } }, FilesTruncated = false, Seconds = 3
        }));
        Assert.That(asParts.Message, Does.StartWith("Store:"));

        var hash = new string('c', 64);
        await Ok(Send(_node, _host, "complete-job-output", new
        {
            TenantId = _host, Order = order, Store = "own", Bytes = 2048L, Sha256 = hash, Files = new[] { new { Path = "model.bin", Bytes = 9L, Offset = 512L } }, FilesTruncated = false, Seconds = 3
        }));
        var output = await Query(_agent, _account, $"get-job-output?order={order}&path=model.bin");
        Assert.Multiple(() =>
        {
            Assert.That(output.GetProperty("state").GetString(), Is.EqualTo("stored"));
            Assert.That(output.GetProperty("bytes").GetInt64(), Is.EqualTo(2048));
            Assert.That(output.GetProperty("store").GetProperty("key").GetString(), Is.EqualTo($"runs/orders/{order}/output.tar"));
            Assert.That(output.GetProperty("sha256").GetString(), Is.EqualTo(hash));
            Assert.That(output.GetProperty("file").GetProperty("range").GetString(), Is.EqualTo("512-520"));
            Assert.That(output.TryGetProperty("url", out _), Is.False, "no download from the platform");
            Assert.That(output.GetProperty("expires_at").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(Testbed.Json(_agent.GetAsync($"{Surface(_account)}/queries/get-order?order={order}").Result).Result.GetProperty("order").GetProperty("output_store").GetProperty("sha256").GetString(), Is.EqualTo(hash), "get-order names it too");
            Assert.That(Store.Keys.Where(k => k.Contains($"orders/{order}/")), Is.Empty, "nothing of it in the platform's store");
        });
        Assert.That((await Testbed.Json(await _agent.GetAsync($"{Surface(_account)}/queries/get-storage"))).GetProperty("used_bytes").GetInt64(), Is.Zero, "the platform's quota counts nothing of it");

        var keep = await Refused(Send(_agent, _account, "set-expiry", new { TenantId = _account, Order = order, Until = "deleted" }));
        Assert.That(keep.Message, Does.StartWith("Order:").And.Contain("own store"));
        var reads = await Order(_agent, _account, new[] { $"orders/{order}/", "store:data/train.csv" });
        Assert.That(_factory.Market.Order(reads)!.ResolvedInputs, Is.EqualTo(new[]
        {
            new InputObject($"orders/{order}/output.tar", 2048, "s3:https://s3.team.example/models/runs?region=eu-west-1"),
            new InputObject("data/train.csv", 0, "s3:https://s3.team.example/models/runs?region=eu-west-1")
        }), "an earlier order's output in the store and a file of it are inputs, recorded with the store");
        _factory.Market.Place(reads, _host, "lab-a");
        var fetched = (await Testbed.Json(await _node.GetAsync($"{Surface(_host)}/queries/get-job-inputs?order={reads}"))).EnumerateArray().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(fetched.Select(f => f.GetProperty("store").GetProperty("key").GetString()), Is.EqualTo(new[] { $"runs/orders/{order}/output.tar", "runs/data/train.csv" }), "under the store's prefix");
            Assert.That(fetched.Select(f => f.GetProperty("store").GetProperty("url").GetString()).Distinct(), Is.EqualTo(new[] { "s3:https://s3.team.example/models/runs?region=eu-west-1" }));
            Assert.That(fetched.Any(f => f.TryGetProperty("url", out _)), Is.False, "nothing to sign on the platform's store");
            Assert.That((fetched[0].GetProperty("bytes").GetInt64(), fetched[0].GetProperty("unpack").GetBoolean()), Is.EqualTo((2048L, true)), "the earlier output's size is known and it is unpacked");
            Assert.That((fetched[1].GetProperty("bytes").ValueKind, fetched[1].GetProperty("unpack").GetBoolean()), Is.EqualTo((JsonValueKind.Null, false)), "a file's size is not");
        });
        foreach (var (entry, says) in new[] { ("store:data/", "prefix"), ("store:orders/x/output.tar", "without store:"), ("store:", "Inputs:") })
        {
            var bad = await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", DiskBytes = GiB, Inputs = new[] { entry } }));
            Assert.That(bad.Message, Does.StartWith("Inputs:").And.Contain(says), entry);
        }
        await Store1(_account, _agent, "data/train.csv", 10);
        var both = await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", DiskBytes = GiB, Inputs = new[] { "data/train.csv", "store:data/train.csv" } }));
        Assert.That(both.Message, Does.StartWith("Inputs:").And.Contain("both"));

        await Ok(Send(_agent, _account, "set-setting", new { TenantId = _account, Name = "storage.own_store", Value = "windlet" }));
        var none = await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", DiskBytes = GiB, Inputs = new[] { "store:data/train.csv" } }));
        Assert.That(none.Message, Does.StartWith("Inputs:").And.Contain("names none"));
        var next = await RunToEnd(await Order(_agent, _account));
        Assert.That((await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = next }))).GetProperty("answer").GetProperty("upload").GetString(), Is.Not.Empty, "the platform's store again");

        await Ok(Send(_agent, _account, "forget-job-output", new { TenantId = _account, Order = order }));
        var forgotten = await Testbed.Json(await _agent.GetAsync($"{Surface(_account)}/queries/get-job-output?order={order}"));
        Assert.That((forgotten.GetProperty("state").GetString(), forgotten.GetProperty("store").GetProperty("key").GetString()), Is.EqualTo(("forgotten", $"runs/orders/{order}/output.tar")), "a forgotten one still says where the archive stays");
    }

    [Test]
    public async Task A_store_on_a_nodes_own_disk_holds_the_accounts_orders_to_that_node_and_only_that_node_writes_or_lands_there()
    {
        const string local = "local:lab-a:/srv/team";
        await Ok(Send(_agent, _account, "set-setting", new { TenantId = _account, Name = "storage.own_store", Value = local }));
        var order = await Order(_agent, _account);
        Assert.That(_factory.Market.Order(order)!.HeldToNode, Is.EqualTo("lab-a"), "held to the node the store is on");

        await RunToEnd(order);
        var begun = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order, Archive = "output.tar" }))).GetProperty("answer");
        Assert.That((begun.GetProperty("store").GetProperty("url").GetString(), begun.GetProperty("store").GetProperty("key").GetString()),
            Is.EqualTo((local, $"srv/team/orders/{order}/output.tar")));

        var reads = await Order(_agent, _account, new[] { $"store:data/train.csv" });
        Assert.That(_factory.Market.Order(reads)!.ResolvedInputs.Single().Store, Is.EqualTo(local));

        var other = await Testbed.OwnCardFor(_factory, _account, "lab-b", up: false);
        using var otherNode = _factory.WithKey(other.Key);
        var elsewhere = await Order(_agent, _account);
        _factory.Market.Up(_host, "lab-b");
        _factory.Market.Place(elsewhere, _host, "lab-b");
        await Ok(Send(otherNode, _host, "report-facts", new { TenantId = _host, Node = "lab-b", Facts = new[] { Fact("JobStarted", elsewhere), Fact("JobFinished", elsewhere) } }));
        var refused = await Refused(Send(otherNode, _host, "begin-job-output", new { TenantId = _host, Order = elsewhere, Archive = "output.tar" }));
        Assert.That(refused.Message, Does.Contain("lab-a"), "a node other than the store's writes nothing to it");

        await Ok(Send(_agent, _account, "set-setting", new { TenantId = _account, Name = "storage.own_store", Value = "local:lab-z:/srv/team" }));
        var nowhere = await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2" }));
        Assert.That(nowhere.Message, Does.Contain("lab-z"), "the store's node is not one of the account's");

        await Ok(Send(_agent, _account, "set-setting", new { TenantId = _account, Name = "storage.own_store", Value = "windlet" }));
        var input = await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", DiskBytes = GiB, Inputs = new[] { "store:data/train.csv" } }));
        Assert.That(input.Message, Does.StartWith("Inputs:"));
        var free = await Order(_agent, _account);
        Assert.That(_factory.Market.Order(free)!.HeldToNode, Is.Null, "the platform's store holds an order to no node");
    }

    [Test]
    public async Task An_output_bound_for_the_accounts_own_store_past_its_disk_fails_and_a_door_answer_is_refused_without_Store()
    {
        await Ok(Send(_agent, _account, "set-setting", new { TenantId = _account, Name = "storage.own_store", Value = "azure-blob:https://teamacct.blob.core.windows.net/models" }));
        var order = await RunToEnd(await Order(_agent, _account));
        await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order, Archive = "output.tar" }));
        var disk = _factory.Market.Order(order)!.DiskBytes!.Value;
        await Ok(Send(_node, _host, "complete-job-output", new
        {
            TenantId = _host, Order = order, Store = "own", Bytes = disk + 1, Sha256 = new string('d', 64), Files = Array.Empty<object>(), FilesTruncated = false, Seconds = 1
        }));
        var output = await Query(_agent, _account, $"get-job-output?order={order}");
        Assert.That((output.GetProperty("state").GetString(), output.GetProperty("reason").GetString()), Is.EqualTo(("failed", "its output was larger than its disk")));
    }

    [Test]
    public async Task A_job_that_failed_on_a_node_that_lives_has_its_output_stored_and_one_that_says_nothing_has_none()
    {
        var order = await Order(_agent, _account);
        _factory.Market.Up(_host, "lab-a");
        _factory.Market.Place(order, _host, "lab-a");
        await Ok(Send(_node, _host, "report-facts", new { TenantId = _host, Node = "lab-a", Facts = new[] { Fact("JobStarted", order), Fact("JobFailed", order, new { job = order, reason = "the container engine says its container failed", output_follows = true }) } }));
        Assert.That((await Query(_agent, _account, $"get-job-output?order={order}")).GetProperty("state").GetString(), Is.EqualTo("pending"));
        await BeginAndComplete(order, 4096);
        Assert.That((await Query(_agent, _account, $"get-job-output?order={order}")).GetProperty("state").GetString(), Is.EqualTo("stored"));

        var other = await RunToEnd(await Order(_agent, _account), "JobFailed");
        Assert.That((await Query(_agent, _account, $"get-job-output?order={other}")).GetProperty("state").GetString(), Is.EqualTo("none"));
    }

    [Test]
    public async Task A_finished_run_leaves_a_pending_output_the_node_uploads_in_parts_and_the_renter_downloads()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        Assert.That((await Query(_agent, _account, $"get-job-output?order={order}")).GetProperty("state").GetString(), Is.EqualTo("pending"));
        Assert.That(_factory.Market.Order(order)!.Output, Is.EqualTo("pending"));

        var begun = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order }))).GetProperty("answer");
        Assert.That(begun.GetProperty("part_bytes").GetInt64(), Is.EqualTo(64L * 1024 * 1024));
        await BeginAndComplete(order, 4096);

        var output = await Query(_agent, _account, $"get-job-output?order={order}");
        Assert.Multiple(() =>
        {
            Assert.That(output.GetProperty("state").GetString(), Is.EqualTo("stored"));
            Assert.That(output.GetProperty("bytes").GetInt64(), Is.EqualTo(4096));
            Assert.That(output.GetProperty("files").EnumerateArray().Select(f => (f.GetProperty("path").GetString(), f.GetProperty("bytes").GetInt64())), Is.EqualTo(new[] { ("checkpoint.pt", 4096L) }));
            Assert.That(output.GetProperty("files_truncated").GetBoolean(), Is.False);
            Assert.That(output.GetProperty("url").GetString(), Does.StartWith($"https://store.test/{_account}/orders/{order}/output.tar.gz"));
            Assert.That(output.TryGetProperty("url_expires_at", out _), Is.True);
        });
        var orders = await Query(_agent, _account, "get-orders");
        Assert.That(orders.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == order).GetProperty("output_state").GetString(), Is.EqualTo("stored"));
        var storage = await Query(_agent, _account, "get-storage");
        Assert.That(storage.GetProperty("used_bytes").GetInt64(), Is.EqualTo(4096), "an output counts toward the account's storage");
        Assert.That(storage.GetProperty("outputs").EnumerateArray().Select(o => (o.GetProperty("order").GetString(), o.GetProperty("bytes").GetInt64())), Is.EqualTo(new[] { (order, 4096L) }), "listed beside the objects (Windlet.Ui#215)");
        Assert.That((await Query(_agent, _account, "get-storage?after=a")).GetProperty("outputs").ValueKind, Is.EqualTo(JsonValueKind.Null), "the first page lists them");
        Assert.That(storage.GetProperty("outputs")[0].GetProperty("files").ValueKind, Is.EqualTo(JsonValueKind.Null), "no file asked for, none listed");
        var named = (await Query(_agent, _account, "get-storage?files_named=model.gguf,checkpoint.pt")).GetProperty("outputs")[0];
        Assert.That(named.GetProperty("files").EnumerateArray().Select(f => (f.GetProperty("path").GetString(), f.GetProperty("bytes").GetInt64())), Is.EqualTo(new[] { ("checkpoint.pt", 4096L) }), "each output's files of the names asked, in one read (Windlet.Ui#220)");
        Assert.That(named.GetProperty("files_truncated").GetBoolean(), Is.False);
        Assert.That((await Query(_agent, _account, "get-storage?files_named=losses.json")).GetProperty("outputs")[0].GetProperty("files").GetArrayLength(), Is.Zero, "a name it does not hold lists none");
        Assert.That((await Query(_otherAgent, _other, "get-storage")).GetProperty("outputs").GetArrayLength(), Is.Zero, "another account's are not");
        Assert.That((await _otherAgent.GetAsync($"{Surface(_other)}/queries/get-job-output?order={order}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task An_output_packed_as_a_plain_tar_answers_one_file_by_its_byte_range_and_refuses_one_it_does_not_list()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        var upload = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order, Archive = "output.tar" }))).GetProperty("answer").GetProperty("upload").GetString()!;
        Store.PutPart(upload, 1, 10_240);
        Assert.That((await Query(_node, _host, $"get-job-output-part?order={order}&part=1")).GetProperty("url").GetString(), Does.StartWith($"https://store.test/{_account}/orders/{order}/output.tar?"));
        await Ok(Send(_node, _host, "complete-job-output", new
        {
            TenantId = _host, Order = order, Parts = new[] { new { Number = 1, ETag = "\"e1\"" } }, FilesTruncated = false, Seconds = 3,
            Files = new object[] { new { Path = "losses.json", Bytes = 1964L, Offset = 512L }, new { Path = "adapter/model.safetensors", Bytes = 4096L, Offset = 3072L }, new { Path = "empty.txt", Bytes = 0L, Offset = 7680L } }
        }));
        Assert.That(_factory.Market.SentOf("store-job-output").Last()["Archive"]!.GetValue<string>(), Is.EqualTo("output.tar"));

        var whole = await Query(_agent, _account, $"get-job-output?order={order}");
        var one = await Query(_agent, _account, $"get-job-output?order={order}&path=losses.json");
        Assert.Multiple(async () =>
        {
            Assert.That((whole.GetProperty("archive").GetString(), whole.TryGetProperty("file", out _)), Is.EqualTo(("output.tar", false)));
            Assert.That(whole.GetProperty("url").GetString(), Does.StartWith($"https://store.test/{_account}/orders/{order}/output.tar?"));
            Assert.That((one.GetProperty("file").GetProperty("path").GetString(), one.GetProperty("file").GetProperty("bytes").GetInt64(), one.GetProperty("file").GetProperty("range").GetString()), Is.EqualTo(("losses.json", 1964L, "512-2475")));
            Assert.That(one.GetProperty("url").GetString(), Does.StartWith($"https://store.test/{_account}/orders/{order}/output.tar?"), "the same archive, read by its range");
            Assert.That((await Query(_agent, _account, $"get-job-output?order={order}&path={Uri.EscapeDataString("adapter/model.safetensors")}")).GetProperty("file").GetProperty("range").GetString(), Is.EqualTo("3072-7167"));
            Assert.That((await Query(_agent, _account, $"get-job-output?order={order}&path=empty.txt")).GetProperty("file").GetProperty("range").ValueKind, Is.EqualTo(JsonValueKind.Null), "an empty file has nothing to read");
        });
        var unlisted = await _agent.GetAsync($"{Surface(_account)}/queries/get-job-output?order={order}&path=nope.json");
        Assert.That(unlisted.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await unlisted.Content.ReadAsStringAsync(), Does.Contain("FILE_NOT_FOUND").And.Contain("nope.json"));
        Assert.That((await _otherAgent.GetAsync($"{Surface(_other)}/queries/get-job-output?order={order}&path=losses.json")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        var next = await Order(_agent, _account, new[] { $"orders/{order}/" });
        Assert.That(_factory.Market.Order(next)!.ResolvedInputs.Single(), Is.EqualTo(new InputObject($"orders/{order}/output.tar", 10_240)), "a later order reads it by its own name");
        await Ok(Send(_agent, _account, "forget-job-output", new { TenantId = _account, Order = order }));
        Assert.That(Store.Has($"{_account}/orders/{order}/output.tar"), Is.False);
    }

    private async Task<string> StoredTar(string results)
    {
        var order = await RunToEnd(await Order(_agent, _account));
        var bytes = System.Text.Encoding.UTF8.GetByteCount(results);
        var size = 512 + bytes + 1024;
        var upload = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order, Archive = "output.tar" }))).GetProperty("answer").GetProperty("upload").GetString()!;
        Store.PutPart(upload, 1, size);
        await Ok(Send(_node, _host, "complete-job-output", new
        {
            TenantId = _host, Order = order, Parts = new[] { new { Number = 1, ETag = "\"e1\"" } }, FilesTruncated = false, Seconds = 3,
            Files = new object[] { new { Path = "results.md", Bytes = (long)bytes, Offset = 512L }, new { Path = "nested/results.md", Bytes = 4L, Offset = 512L + bytes } }
        }));
        await Store.PutAsync($"{_account}/orders/{order}/output.tar", new string('x', 512) + results + new string('y', 1024));
        return order;
    }

    [Test]
    public async Task An_order_s_results_are_the_results_md_its_run_wrote_until_some_are_set_which_count_in_its_storage_and_outlive_its_output()
    {
        var order = await StoredTar("# Found\n\nThe loss falls. ✓\n");
        var run = await Query(_agent, _account, $"get-order-results?order={order}");
        Assert.That((run.GetProperty("source").GetString(), run.GetProperty("markdown").GetString(), run.GetProperty("set_at").ValueKind), Is.EqualTo(("run", "# Found\n\nThe loss falls. ✓\n", JsonValueKind.Null)));
        var usedBefore = (await Query(_agent, _account, "get-storage")).GetProperty("used_bytes").GetInt64();

        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = order, Markdown = "## Later\n" }));
        var set = await Query(_agent, _account, $"get-order-results?order={order}");
        var listed = await Query(_agent, _account, $"get-order?order={order}");
        Assert.Multiple(() =>
        {
            Assert.That((set.GetProperty("source").GetString(), set.GetProperty("markdown").GetString()), Is.EqualTo(("set", "## Later\n")), "what was set reads before the run's own");
            Assert.That(set.GetProperty("set_at").GetDateTime(), Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
            Assert.That(listed.GetProperty("order").GetProperty("results_set_at").GetDateTime(), Is.EqualTo(set.GetProperty("set_at").GetDateTime()), "the order says when, so its page reads them again");
            Assert.That(listed.GetProperty("order").GetProperty("results_bytes").GetInt64(), Is.EqualTo(9), "and how much, so an account over its quota finds them");
            Assert.That(Store.Has($"{_account}/orders/{order}/results.md"), Is.True, "beside the output, never inside it");
            Assert.That(_factory.Market.SentOf("record-order-results").Count, Is.EqualTo(1), "the market records them");
        });
        Assert.That((await Query(_agent, _account, "get-storage")).GetProperty("used_bytes").GetInt64(), Is.EqualTo(usedBefore + 9), "set results count in the account's storage");

        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = order, Markdown = "" }));
        Assert.That((await Query(_agent, _account, $"get-order-results?order={order}")).GetProperty("source").GetString(), Is.EqualTo("run"), "empty clears what was set");
        Assert.That((await Query(_agent, _account, $"get-order?order={order}")).GetProperty("order").GetProperty("results_set_at").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That((await Query(_agent, _account, "get-storage")).GetProperty("used_bytes").GetInt64(), Is.EqualTo(usedBefore));
        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = order, Markdown = "" }));
        Assert.That(_factory.Market.SentOf("record-order-results").Count, Is.EqualTo(3), "a clear is always told to the market, which records nothing when none is set, so a set it has not folded yet is cleared too");

        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = order, Markdown = "## Again\n" }));
        await Ok(Send(_agent, _account, "forget-job-output", new { TenantId = _account, Order = order }));
        var kept = await Query(_agent, _account, $"get-order-results?order={order}");
        Assert.Multiple(() =>
        {
            Assert.That((kept.GetProperty("source").GetString(), kept.GetProperty("markdown").GetString()), Is.EqualTo(("set", "## Again\n")), "set results stay until cleared or the account closes");
            Assert.That(Store.Has($"{_account}/orders/{order}/output.tar"), Is.False);
        });
        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = order, Markdown = "" }));
        var gone = await Query(_agent, _account, $"get-order-results?order={order}");
        Assert.Multiple(() =>
        {
            Assert.That((gone.GetProperty("source").ValueKind, gone.GetProperty("markdown").ValueKind), Is.EqualTo((JsonValueKind.Null, JsonValueKind.Null)), "the run's went with its output");
            Assert.That(Store.Has($"{_account}/orders/{order}/results.md"), Is.False);
        });
    }

    [Test]
    public async Task Results_past_what_the_quota_leaves_are_refused_and_nothing_is_stored()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        await SetQuota(GiB);
        await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "big.bin", Bytes = GiB - 4 }));
        var full = await Refused(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = order, Markdown = "# Too much\n" }));
        Assert.Multiple(() =>
        {
            Assert.That(full.Message, Does.StartWith("Markdown:").And.Contain("quota").And.Contain("set-order-results with an empty Markdown"));
            Assert.That(Store.Has($"{_account}/orders/{order}/results.md"), Is.False);
        });
    }

    [Test]
    public async Task An_order_with_no_results_answers_none_and_set_order_results_refuses_what_it_cannot_keep()
    {
        var plain = await RunToEnd(await Order(_agent, _account));
        var none = await Query(_agent, _account, $"get-order-results?order={plain}");
        Assert.That((none.GetProperty("source").ValueKind, none.GetProperty("markdown").ValueKind, none.GetProperty("unread").ValueKind), Is.EqualTo((JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null)), "no results is no error");
        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = plain, Markdown = "Set on a run that stored nothing.\n" }));
        Assert.That((await Query(_agent, _account, $"get-order-results?order={plain}")).GetProperty("source").GetString(), Is.EqualTo("set"));

        var queued = await Order(_agent, _account);
        var early = await Refused(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = queued, Markdown = "# Too soon\n" }));
        Assert.That(early.Status, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(early.Message, Does.StartWith("Order:").And.Contain("ended"));

        var large = await Refused(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = plain, Markdown = new string('é', 128 * 1024 + 1) }));
        Assert.That(large.Status, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(large.Message, Does.StartWith("Markdown:").And.Contain("256 KiB"));

        var foreign = await Refused(Send(_otherAgent, _other, "set-order-results", new { TenantId = _other, Order = plain, Markdown = "# Not mine\n" }));
        Assert.That(foreign.Message, Does.StartWith("Order: no order"));
        Assert.That((await _otherAgent.GetAsync($"{Surface(_other)}/queries/get-order-results?order={plain}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task A_run_s_results_md_that_cannot_be_read_alone_is_none_saying_why()
    {
        var large = await StoredTar(new string('a', 256 * 1024 + 1));
        var over = await Query(_agent, _account, $"get-order-results?order={large}");
        Assert.That(over.GetProperty("source").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(over.GetProperty("unread").GetString(), Does.Contain("256 KiB"));

        var gz = await RunToEnd(await Order(_agent, _account));
        var gzUpload = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = gz }))).GetProperty("answer").GetProperty("upload").GetString()!;
        Store.PutPart(gzUpload, 1, 4096);
        await Ok(Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = gz, Parts = new[] { new { Number = 1, ETag = "\"e1\"" } }, FilesTruncated = false, Seconds = 1, Files = new object[] { new { Path = "results.md", Bytes = 10L } } }));
        var whole = await Query(_agent, _account, $"get-order-results?order={gz}");
        Assert.That(whole.GetProperty("source").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(whole.GetProperty("unread").GetString(), Does.Contain("output.tar.gz"));

        var cut = await RunToEnd(await Order(_agent, _account));
        var cutUpload = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = cut, Archive = "output.tar" }))).GetProperty("answer").GetProperty("upload").GetString()!;
        Store.PutPart(cutUpload, 1, 10_240);
        await Ok(Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = cut, Parts = new[] { new { Number = 1, ETag = "\"e1\"" } }, FilesTruncated = true, Seconds = 1, Files = new object[] { new { Path = "losses.json", Bytes = 10L, Offset = 512L } } }));
        var unlisted = await Query(_agent, _account, $"get-order-results?order={cut}");
        Assert.That(unlisted.GetProperty("source").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(unlisted.GetProperty("unread").ValueKind, Is.EqualTo(JsonValueKind.Null), "a cut listing does not say the run left a results.md");

        var readable = await StoredTar("# Found\n");
        Store.Down = true;
        var down = await _agent.GetAsync($"{Surface(_account)}/queries/get-order-results?order={readable}");
        Store.Down = false;
        Assert.That(down.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "a store that cannot be read is said, not thrown");
    }

    [Test]
    public async Task A_listing_that_does_not_fit_its_archive_is_refused_by_files_or_fails_the_output()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        var upload = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order, Archive = "output.tar" }))).GetProperty("answer").GetProperty("upload").GetString()!;
        Store.PutPart(upload, 1, 10_240);
        var parts = new[] { new { Number = 1, ETag = "\"e1\"" } };
        var unplaced = await Refused(Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = order, Parts = parts, FilesTruncated = false, Seconds = 1, Files = new object[] { new { Path = "losses.json", Bytes = 10L } } }));
        Assert.That(unplaced.Message, Does.StartWith("Files:").And.Contain("losses.json").And.Contain("Offset"));
        Assert.That(Store.IsOpen(upload), Is.True, "nothing was assembled");
        await Ok(Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = order, Parts = parts, FilesTruncated = false, Seconds = 1, Files = new object[] { new { Path = "losses.json", Bytes = 10L, Offset = 10_235L } } }));
        var failed = await Query(_agent, _account, $"get-job-output?order={order}");
        Assert.That((failed.GetProperty("state").GetString(), failed.GetProperty("reason").GetString()), Is.EqualTo(("failed", "its listing named bytes past the end of its archive")));
        Assert.That(Store.Has($"{_account}/orders/{order}/output.tar"), Is.False);

        var huge = await RunToEnd(await Order(_agent, _account));
        var hugeUpload = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = huge, Archive = "output.tar" }))).GetProperty("answer").GetProperty("upload").GetString()!;
        Store.PutPart(hugeUpload, 1, 10_240);
        await Ok(Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = huge, Parts = parts, FilesTruncated = false, Seconds = 1, Files = new object[] { new { Path = "x", Bytes = 9_000_000_000_000_000_000L, Offset = 9_000_000_000_000_000_000L } } }));
        Assert.That((await Query(_agent, _account, $"get-job-output?order={huge}")).GetProperty("state").GetString(), Is.EqualTo("failed"), "a sum past a long fails it too");

        var gz = await RunToEnd(await Order(_agent, _account));
        var gzUpload = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = gz }))).GetProperty("answer").GetProperty("upload").GetString()!;
        Store.PutPart(gzUpload, 1, 4096);
        var placed = await Refused(Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = gz, Parts = parts, FilesTruncated = false, Seconds = 1, Files = new object[] { new { Path = "a", Bytes = 10L, Offset = 0L } } }));
        Assert.That(placed.Message, Does.StartWith("Files:").And.Contain("output.tar.gz").And.Contain("Archive output.tar"));
    }

    [Test]
    public async Task An_output_tar_upload_is_swept_and_kept_by_its_own_key()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order, Archive = "output.tar" }));
        var sweeper = new UploadSweeper(Store, _factory.Accounting, new Windlet.Contracts.Model.AppSettings { Storage = { Endpoint = "x", Bucket = "b" } }, new FakeClock(DateTime.UtcNow.AddHours(3)), Microsoft.Extensions.Logging.Abstractions.NullLogger<UploadSweeper>.Instance);
        Assert.That(await sweeper.SweepAsync(), Is.EqualTo(1));
        Assert.That(Store.AbortedKeys, Is.EqualTo(new[] { $"{_account}/orders/{order}/output.tar" }));

        var kept = await RunToEnd(await Order(_agent, _account));
        _factory.Market.Applies = false;
        var begun = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = kept, Archive = "output.tar" }))).GetProperty("answer");
        Store.PutPart(begun.GetProperty("upload").GetString()!, 1, 1024);
        var late = await Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = kept, Parts = new[] { new { Number = 1, ETag = "e" } }, Files = Array.Empty<object>(), FilesTruncated = false, Seconds = 1 });
        Assert.That(late.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        await _platform.PostAsync($"{Surface(_account)}/commands", Testbed.Envelope("fail-job-output", "FailJobOutput", new { TenantId = _account, Order = kept, Reason = "its output was not uploaded within storage.output_seconds" }));
        Assert.That(Store.Has($"{_account}/orders/{kept}/output.tar"), Is.True, "a failure after the completion never deletes the archive");
    }

    [Test]
    public async Task An_output_stored_as_one_tar_gz_is_read_whole_and_a_file_of_it_alone_is_refused_saying_so()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        await BeginAndComplete(order, 4096);
        Assert.That(_factory.Market.SentOf("store-job-output").Last().ContainsKey("Archive"), Is.False, "the market records it as before");
        Assert.That((await Query(_agent, _account, $"get-job-output?order={order}")).GetProperty("archive").GetString(), Is.EqualTo("output.tar.gz"));
        var alone = await _agent.GetAsync($"{Surface(_account)}/queries/get-job-output?order={order}&path=checkpoint.pt");
        Assert.That(alone.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await alone.Content.ReadAsStringAsync(), Does.Contain("FILE_NOT_FOUND").And.Contain("output.tar.gz").And.Contain("whole"));
    }

    [TestCase("a/checkpoint.pt")]
    [TestCase("a,,b")]
    [TestCase("1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17")]
    [TestCase("..")]
    [TestCase("checkpoint.pt, model.gguf")]
    [TestCase("checkpoint.pt ")]
    [TestCase("model.gguf\u0085")]
    [TestCase("\uFEFFmodel.gguf")]
    public async Task A_file_name_get_storage_cannot_match_is_refused_naming_files_named(string names)
    {
        var answer = await _agent.GetAsync($"{Surface(_account)}/queries/get-storage?files_named={Uri.EscapeDataString(names)}");
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), names);
        Assert.That(await answer.Content.ReadAsStringAsync(), Does.Contain("files_named").And.Contain("1 to 256 UTF-16 code units").And.Contain("at most 16"));
    }

    [Test]
    public async Task Sixteen_file_names_of_the_longest_a_name_may_be_are_taken_and_a_longer_one_refused_saying_how_long()
    {
        var names = string.Join(',', Enumerable.Range(0, Windlet.Services.Queries.StorageQueries.FileNamesMax).Select(i => $"{i:D2}".PadRight(256, 'm')));
        var answer = await _agent.GetAsync($"{Surface(_account)}/queries/get-storage?files_named={Uri.EscapeDataString(names)}");
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK), await answer.Content.ReadAsStringAsync());
        var longer = await _agent.GetAsync($"{Surface(_account)}/queries/get-storage?files_named={new string('m', 257)}");
        Assert.That(longer.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await longer.Content.ReadAsStringAsync(), Does.Contain("files_named").And.Contain("1 to 256 UTF-16 code units"));
    }

    [Test]
    public async Task Completing_an_output_again_answers_success_and_stores_it_once()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        await BeginAndComplete(order, 10);
        await Ok(Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = order, Parts = new[] { new { Number = 1, ETag = "\"e1\"" } }, Files = Array.Empty<object>(), FilesTruncated = false, Seconds = 1 }));
        Assert.That(_factory.Market.SentOf("store-job-output"), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task An_output_past_its_disk_fails_with_its_reason_and_the_run_stands()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        await BeginAndComplete(order, 50 * GiB + 1);
        var output = await Query(_agent, _account, $"get-job-output?order={order}");
        Assert.That((output.GetProperty("state").GetString(), output.GetProperty("reason").GetString()), Is.EqualTo(("failed", "its output was larger than its disk")));
        Assert.That(Store.Has($"{_account}/orders/{order}/output.tar.gz"), Is.False);
        Assert.That(_factory.Market.Order(order)!.Outcome, Is.EqualTo("finished"));
        Assert.That(_factory.Accounting.OutputFailures.Single(), Is.EqualTo((_account, order, "its output was larger than its disk")));
    }

    [Test]
    public async Task A_stopped_run_stores_its_output_and_a_run_that_failed_or_never_started_has_none()
    {
        var stopped = await RunToEnd(await Order(_agent, _account), "JobStopped");
        Assert.That(_factory.Market.Order(stopped)!.Output, Is.EqualTo("pending"));

        var failed = await Order(_agent, _account);
        _factory.Market.Place(failed, _host, "lab-a");
        await Ok(Send(_node, _host, "report-facts", new { TenantId = _host, Node = "lab-a", Facts = new[] { Fact("JobStarted", failed), Fact("JobFailed", failed) } }));
        Assert.That(_factory.Market.Order(failed)!.Output, Is.EqualTo("none"));
        var refused = await Refused(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = failed }));
        Assert.That(refused.Message, Does.StartWith("Order:"));

        var never = await Order(_agent, _account);
        await Ok(Send(_agent, _account, "stop-job", new { CorrelationId = never, TenantId = _account }));
        Assert.That((await Query(_agent, _account, $"get-job-output?order={never}")).GetProperty("state").GetString(), Is.EqualTo("none"));
    }

    [Test]
    public async Task Only_the_node_the_order_is_placed_on_begins_its_output_and_within_the_window()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        var (otherKey, _, _) = await Testbed.NodeKeyFor(_factory, _other, "lab-b");
        using var otherNode = _factory.WithKey(otherKey);
        Assert.That((await Refused(Send(otherNode, _other, "begin-job-output", new { TenantId = _other, Order = order }))).Message, Does.StartWith("Order:"));
        Assert.That((await otherNode.GetAsync($"{Surface(_other)}/queries/get-job-output-part?order={order}&part=1")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await Refused(Send(_agent, _account, "begin-job-output", new { TenantId = _account, Order = order }))).Code, Is.EqualTo("UNKNOWN_COMMAND"));

        await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order }));
        await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order }));
        Assert.That(Store.Aborted, Has.Count.EqualTo(1), "a second begin aborts the earlier upload");
    }

    [Test]
    public async Task The_process_manager_fails_a_pending_output_and_the_upload_is_aborted()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        var begun = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order }))).GetProperty("answer");
        var r = await _platform.PostAsync($"{Surface(_account)}/commands", Testbed.Envelope("fail-job-output", "FailJobOutput", new { TenantId = _account, Order = order, Reason = "its output was not uploaded within storage.output_seconds" }));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        Assert.That(Store.Aborted, Does.Contain(begun.GetProperty("upload").GetString()));
        var output = await Query(_agent, _account, $"get-job-output?order={order}");
        Assert.That(output.GetProperty("reason").GetString(), Is.EqualTo("its output was not uploaded within storage.output_seconds"));
        Assert.That((await Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = order, Parts = new[] { new { Number = 1, ETag = "e" } }, Files = Array.Empty<object>(), FilesTruncated = false, Seconds = 1 })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var invalid = await Send(_node, _host, "fail-job-output", new { TenantId = _host, Order = order, Reason = "because" });
        Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the reasons are three");
    }

    [Test]
    public async Task A_stored_output_is_forgotten_deleted_from_the_store_and_chained_as_the_next_orders_input()
    {
        var first = await RunToEnd(await Order(_agent, _account));
        await BeginAndComplete(first, 4096);

        var second = await Order(_agent, _account, new[] { $"orders/{first}/" });
        Assert.That(_factory.Market.Order(second)!.ResolvedInputs.Single(), Is.EqualTo(new InputObject($"orders/{first}/output.tar.gz", 4096)));
        _factory.Market.Place(second, _host, "lab-a");
        var inputs = (await Testbed.Json(await _node.GetAsync($"{Surface(_host)}/queries/get-job-inputs?order={second}"))).EnumerateArray().Single();
        Assert.That((inputs.GetProperty("unpack").GetBoolean(), inputs.GetProperty("url").GetString()), Is.EqualTo((true, inputs.GetProperty("url").GetString())));
        Assert.That(inputs.GetProperty("url").GetString(), Does.StartWith($"https://store.test/{_account}/orders/{first}/output.tar.gz"));

        await Ok(Send(_agent, _account, "forget-job-output", new { TenantId = _account, Order = first }));
        Assert.That(Store.Has($"{_account}/orders/{first}/output.tar.gz"), Is.False);
        Assert.That((await Query(_agent, _account, $"get-job-output?order={first}")).GetProperty("state").GetString(), Is.EqualTo("forgotten"));
        Assert.That((await Refused(Send(_agent, _account, "forget-job-output", new { TenantId = _account, Order = first }))).Message, Does.StartWith("Order:"));
        Assert.That((await Refused(Send(_agent, _account, "run-job", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", Inputs = new[] { $"orders/{first}/" } }))).Message, Does.StartWith("Inputs:"));
        Assert.That((await Refused(Send(_otherAgent, _other, "forget-job-output", new { TenantId = _other, Order = first }))).Message, Does.StartWith("Order:"));
    }

    [Test]
    public async Task The_object_store_being_down_is_a_503_and_never_a_verdict()
    {
        Store.Down = true;
        var r = await Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "x", Bytes = 1 });
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task The_market_board_carries_the_disk_the_outputs_pending_and_the_storage_windows()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        await _node.PostAsync($"{Surface(_host)}/commands", Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = _host, Node = "lab-a", Devices = Array.Empty<object>(), FreeDiskBytes = 500 * GiB }));
        var board = await Query(_platform, "platform-001", "get-market-board");
        Assert.Multiple(() =>
        {
            Assert.That(board.GetProperty("settings").GetProperty("storage_input_seconds").GetInt32(), Is.EqualTo(3600));
            Assert.That(board.GetProperty("settings").GetProperty("storage_output_seconds").GetInt32(), Is.EqualTo(7200));
            var pending = board.GetProperty("outputs").EnumerateArray().Single();
            Assert.That((pending.GetProperty("order").GetString(), pending.GetProperty("tenant_id").GetString(), pending.GetProperty("disk_bytes").GetInt64()), Is.EqualTo((order, _account, 50 * GiB)));
            Assert.That(board.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == "lab-a").GetProperty("free_disk_bytes").GetInt64(), Is.EqualTo(500 * GiB));
        });
    }

    [Test]
    public void The_storage_settings_are_in_the_catalogue_with_the_defaults_the_contract_names()
    {
        var all = Windlet.Services.Platform.PlatformSettings.All.ToDictionary(d => d.Name, d => d.Default);
        Assert.That((all["storage.quota_bytes"], all["storage.url_seconds"], all["storage.output_seconds"], all["storage.input_seconds"]), Is.EqualTo((50 * GiB, 900L, 7200L, 3600L)));
    }

    [Test]
    public async Task The_recipe_leads_an_agent_through_the_whole_loop_and_is_hidden_where_there_is_no_storage()
    {
        var recipe = await Testbed.Json(await _agent.GetAsync($"{Surface(_account)}/workflows/io.windlet.workflows.train-on-your-data"));
        var steps = recipe.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("dataschema").GetString()!.Split('/')[^2]).ToList();
        Assert.That(steps, Is.EqualTo(new[] { "request-upload", "complete-upload", "get-open-uploads", "get-storage", "set-expiry", "run-job", "get-order", "get-job-logs", "get-job-training", "get-training-runs", "get-job-output", "get-order-results", "set-order-results", "run-job", "get-model-scores", "get-models", "get-model-results", "tag-model", "name-model", "run-job", "forget-job-output" }));
        Assert.That(recipe.GetProperty("description").GetString(), Does.Contain("node registered on an account"));

        using var bare = new WindletServerFactory { Settings = { ["Storage:Endpoint"] = "", ["Storage:Bucket"] = "" } };
        var account = Guid.NewGuid().ToString();
        using var agent = bare.WithKey(await Testbed.KeyFor(bare, account));
        var ids = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{account}/workflows"))).GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ToList();
        Assert.That(ids, Does.Not.Contain("io.windlet.workflows.train-on-your-data"));
        Assert.That((await Send(agent, account, "request-upload", new { TenantId = account, Key = "x", Bytes = 1 })).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task A_failed_completion_never_destroys_the_object_already_stored()
    {
        await Store1(_account, _agent, "d.bin", 100);
        var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "d.bin", Bytes = 40 }))).GetProperty("answer");
        Store.PutSize(Stage(answer), 39);
        Assert.That((await Refused(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = answer.GetProperty("upload").GetString() }))).Message, Does.StartWith("Bytes:"));
        Assert.That(Store.Has($"{_account}/d.bin"), Is.True);
        Assert.That(_factory.Accounting.ObjectsOf(_account).Single().Bytes, Is.EqualTo(100));
        Assert.That(Store.Has(Stage(answer)), Is.False);
    }

    [Test]
    public async Task An_aborted_single_upload_frees_what_was_put()
    {
        var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "x.bin", Bytes = 10 }))).GetProperty("answer");
        Store.PutSize(Stage(answer), 10);
        await Ok(Send(_agent, _account, "abort-upload", new { TenantId = _account, Upload = answer.GetProperty("upload").GetString() }));
        Assert.That(Store.Keys, Is.Empty);
    }

    [Test]
    public async Task Open_uploads_count_toward_the_quota_and_a_completion_is_checked_again()
    {
        await SetQuota(GiB);
        await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "a.bin", Bytes = 600L * 1024 * 1024 }));
        var second = await Refused(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "b.bin", Bytes = 600L * 1024 * 1024 }));
        Assert.That(second.Message, Does.StartWith("Bytes:").And.Contain("quota"));
    }

    [Test]
    public async Task A_key_of_257_bytes_is_refused_naming_the_limit_and_begin_job_output_answers_its_window()
    {
        var r = await Refused(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = new string('a', 257), Bytes = 1 }));
        Assert.That(r.Message, Does.Contain("Key"));
        var order = await RunToEnd(await Order(_agent, _account));
        var begun = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order }))).GetProperty("answer");
        Assert.That(begun.GetProperty("output_seconds").GetInt64(), Is.EqualTo(7200));
    }

    [Test]
    public async Task A_closed_account_completes_nothing_and_what_it_put_is_removed()
    {
        var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "x.bin", Bytes = 10 }))).GetProperty("answer");
        Store.PutSize(Stage(answer), 10);
        _factory.Accounting.Close(_account);
        var storageCommands = _factory.Services.GetService(typeof(StorageCommands)) as StorageCommands;
        var request = new CloudEventData.CloudEventRequest
        {
            Id = "x", Type = "CompleteUpload", DataSchema = new Uri("complete-upload/1.0", UriKind.Relative),
            Data = new System.Text.Json.Nodes.JsonObject { ["TenantId"] = _account, ["Upload"] = answer.GetProperty("upload").GetString(), ["SenderId"] = "p", ["SenderKind"] = "person" }
        };
        await Task.Run(() => Assert.ThrowsAsync<Windlet.Services.InvalidPayloadException>(() => storageCommands!.SendAsync(request)));
        Assert.That(Store.Keys.Where(k => k.Contains("stage")), Is.Empty);
        Assert.That(_factory.Accounting.ObjectsOf(_account), Is.Empty);
    }

    [Test]
    public async Task Deleting_an_accounts_storage_removes_its_prefix_and_records_each_deletion_by_its_upload()
    {
        await Store1(_account, _agent, "a/1", 1);
        await Store1(_account, _agent, "a/2", 2);
        var storageCommands = _factory.Services.GetService(typeof(StorageCommands)) as StorageCommands;
        var request = new CloudEventData.CloudEventRequest { Id = "x", Type = "CloseAccount", Data = new System.Text.Json.Nodes.JsonObject { ["SenderId"] = "platform", ["SenderKind"] = "system" } };
        await storageCommands!.DeleteAccountStorageAsync(_account, request);
        Assert.That(_factory.Accounting.ObjectsOf(_account), Is.Empty);
        Assert.That(Store.Keys.Where(k => k.StartsWith(_account)), Is.Empty);
    }

    [Test]
    public async Task A_prefix_past_a_thousand_objects_is_listed_and_deleted_in_full()
    {
        await SetQuota(10 * 1024 * GiB);
        for (var i = 0; i < 2500; i++) _factory.Accounting.Seed(_account, $"m/{i:D5}", 1);
        await Ok(Send(_agent, _account, "delete-objects", new { TenantId = _account, Prefix = "m/" }));
        Assert.That(_factory.Accounting.ObjectsOf(_account), Is.Empty);
    }

    [Test]
    public async Task An_order_id_in_capitals_chains_with_its_case_kept()
    {
        var id = Guid.NewGuid().ToString().ToUpperInvariant();
        await Ok(Send(_agent, _account, "run-job", new { CorrelationId = id, TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", DeadlineSeconds = 600 }));
        await RunToEnd(id);
        await BeginAndComplete(id, 10);
        var second = await Order(_agent, _account, new[] { $"orders/{id}/" });
        Assert.That(_factory.Market.Order(second)!.ResolvedInputs.Single().Key, Is.EqualTo($"orders/{id}/output.tar.gz"));
        Assert.That(Store.Has($"{_account}/orders/{id}/output.tar.gz"), Is.True);
    }

    [Test]
    public async Task The_process_manager_fails_a_placed_order_for_its_fetch_through_the_API()
    {
        var id = await Order(_agent, _account);
        _factory.Market.Up(_host, "lab-a");
        _factory.Market.Place(id, _host, "lab-a");
        var r = await _platform.PostAsync($"{Surface(_account)}/commands", Testbed.Envelope("fail-job", "FailJob", new { CorrelationId = id, TenantId = _account, Why = "inputs-not-fetched" }));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.Order(id)!.Reason, Does.Contain("storage.input_seconds"));
    }

    [Test]
    public async Task The_sweep_leaves_an_output_upload_open_within_its_window()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order }));
        var sweeper = new UploadSweeper(Store, _factory.Accounting, new Windlet.Contracts.Model.AppSettings { Storage = { Endpoint = "x", Bucket = "b" } }, new FakeClock(DateTime.UtcNow.AddHours(1)), Microsoft.Extensions.Logging.Abstractions.NullLogger<UploadSweeper>.Instance);
        Assert.That(await sweeper.SweepAsync(), Is.Zero, "the window is 7200 s from its begin");
    }

    [Test]
    public async Task A_failure_after_the_output_was_completed_never_deletes_the_archive()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        _factory.Market.Applies = false;
        var begun = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order }))).GetProperty("answer");
        Store.PutPart(begun.GetProperty("upload").GetString()!, 1, 10);
        var late = await Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = order, Parts = new[] { new { Number = 1, ETag = "e" } }, Files = Array.Empty<object>(), FilesTruncated = false, Seconds = 1 });
        Assert.That(late.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "the market has not recorded it yet");
        await _platform.PostAsync($"{Surface(_account)}/commands", Testbed.Envelope("fail-job-output", "FailJobOutput", new { TenantId = _account, Order = order, Reason = "its output was not uploaded within storage.output_seconds" }));
        Assert.That(Store.Has($"{_account}/orders/{order}/output.tar.gz"), Is.True);
    }

    [Test]
    public async Task The_sweep_deletes_a_stage_object_nothing_holds_open_and_keeps_one_an_open_upload_waits_for()
    {
        var open = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "o.bin", Bytes = 10 }))).GetProperty("answer");
        Store.PutSize(Stage(open), 10);
        Store.PutSize("_uploads/stage/ffffffffffffffffffffffffffffffff", 10);
        var sweeper = new UploadSweeper(Store, _factory.Accounting, new Windlet.Contracts.Model.AppSettings { Storage = { Endpoint = "x", Bucket = "b" } }, new FakeClock(DateTime.UtcNow.AddHours(1)), Microsoft.Extensions.Logging.Abstractions.NullLogger<UploadSweeper>.Instance);
        await sweeper.SweepAsync();
        Assert.That(Store.Has(Stage(open)), Is.True);
        Assert.That(Store.Has("_uploads/stage/ffffffffffffffffffffffffffffffff"), Is.False);
    }

    [Test]
    public async Task A_completion_refused_for_quota_closes_its_record_and_the_open_cap_is_named()
    {
        await SetQuota(GiB);
        var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "a.bin", Bytes = 600L * 1024 * 1024 }))).GetProperty("answer");
        Store.PutSize(Stage(answer), 600L * 1024 * 1024);
        _factory.Accounting.Seed(_account, "other.bin", 500L * 1024 * 1024);
        Assert.That((await Refused(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = answer.GetProperty("upload").GetString() }))).Code, Is.EqualTo("QUOTA_EXCEEDED"));
        Assert.That(Store.Keys, Is.Empty, "no record keeps reserving the quota");

        await SetSetting("storage.max_open_uploads", 1);
        await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "b.bin", Bytes = 1 }));
        var capped = await Refused(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "c.bin", Bytes = 1 }));
        Assert.That(capped.Message, Does.Contain("storage.max_open_uploads").And.Contain("abort-upload"));
    }


    [Test]
    public async Task A_completion_before_any_put_reports_nothing_stored_and_a_repeat_of_a_completed_one_is_idempotent()
    {
        await Store1(_account, _agent, "k.bin", 1000);
        var again = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "k.bin", Bytes = 1000 }))).GetProperty("answer");
        var refused = await Refused(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = again.GetProperty("upload").GetString() }));
        Assert.That(refused.Message, Does.StartWith("Upload:").And.Contain("nothing is stored"));
        Assert.That(_factory.Accounting.ObjectsOf(_account).Single().Bytes, Is.EqualTo(1000));
        Assert.That(_factory.Accounting.Sent.Count(r => r.DataSchema!.ToString().StartsWith("record-object-stored")), Is.EqualTo(1), "the replacement was never sent");
    }

    [Test]
    public async Task A_failure_over_a_completed_output_stores_it_and_records_no_failure_and_deletes_it_only_when_the_market_already_failed_it()
    {
        var order = await RunToEnd(await Order(_agent, _account));
        _factory.Market.Applies = false;
        var begun = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = order }))).GetProperty("answer");
        Store.PutPart(begun.GetProperty("upload").GetString()!, 1, 10);
        await Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = order, Parts = new[] { new { Number = 1, ETag = "e" } }, Files = new[] { new { Path = "a", Bytes = 10 } }, FilesTruncated = false, Seconds = 1 });
        _factory.Market.Applies = true;
        var r = await _platform.PostAsync($"{Surface(_account)}/commands", Testbed.Envelope("fail-job-output", "FailJobOutput", new { TenantId = _account, Order = order, Reason = "its output was not uploaded within storage.output_seconds" }));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
        var output = await Query(_agent, _account, $"get-job-output?order={order}");
        Assert.That((output.GetProperty("state").GetString(), output.GetProperty("files")[0].GetProperty("path").GetString()), Is.EqualTo(("stored", "a")));
        Assert.That(_factory.Accounting.OutputFailures, Is.Empty);
        Assert.That(Store.Has($"{_account}/orders/{order}/output.tar.gz"), Is.True);

        var second = await RunToEnd(await Order(_agent, _account));
        var begunTwo = (await Ok(Send(_node, _host, "begin-job-output", new { TenantId = _host, Order = second }))).GetProperty("answer");
        Store.PutPart(begunTwo.GetProperty("upload").GetString()!, 1, 10);
        _factory.Market.Applies = false;
        await Send(_node, _host, "complete-job-output", new { TenantId = _host, Order = second, Parts = new[] { new { Number = 1, ETag = "e" } }, Files = Array.Empty<object>(), FilesTruncated = false, Seconds = 1 });
        _factory.Market.Applies = true;
        _factory.Market.Fail(second, "its output was not uploaded within storage.output_seconds");
        await _platform.PostAsync($"{Surface(_account)}/commands", Testbed.Envelope("fail-job-output", "FailJobOutput", new { TenantId = _account, Order = second, Reason = "the store refused its output" }));
        Assert.That(Store.Has($"{_account}/orders/{second}/output.tar.gz"), Is.False);
    }

    private async Task SetAccountKeep(string account, object value)
    {
        using var admin = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        var r = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("set-account-setting", "SetAccountSetting", new { TenantId = account, Name = "storage.keep_days", Value = value }));
        Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.Created), await r.Content.ReadAsStringAsync());
    }

    private string StoredOutput(string account, DateTime storedAt, long bytes = 1000)
    {
        var id = Guid.NewGuid().ToString();
        _factory.Market.Seed(new Windlet.Contracts.Model.Platform.Order
        {
            Id = id, AccountId = account, Size = "own", Image = "i", Currency = "EUR", DiskBytes = GiB, Phase = OrderPhases.Ended, EndedAt = storedAt,
            OutputState = OutputStates.Stored, OutputAt = storedAt, OutputBytes = bytes, OutputArchive = "output.tar", QueuedAt = storedAt.AddMinutes(-5)
        });
        Store.PutSize($"{account}/orders/{id}/output.tar", bytes);
        return id;
    }

    private string TrainedModel(string account, string image, params string[] args)
    {
        var (id, at) = (Guid.NewGuid().ToString(), DateTime.UtcNow);
        _factory.Market.Seed(new Windlet.Contracts.Model.Platform.Order
        {
            Id = id, AccountId = account, Size = "own", Image = image, Args = args, Currency = "EUR", DiskBytes = GiB, Phase = OrderPhases.Ended, EndedAt = at,
            OutputState = OutputStates.Stored, OutputAt = at, OutputBytes = 1010, OutputArchive = "output.tar", QueuedAt = at.AddMinutes(-5),
            OutputFiles = [new("20261126-161634/checkpoint.pt", 1000), new("20261126-161634/losses.json", 10)], OutputFileCount = 2
        });
        Store.PutSize($"{account}/orders/{id}/output.tar", 1010);
        return id;
    }

    private async Task<(string? Name, string? Named)> ModelName(string order)
    {
        var output = (await Query(_agent, _account, "get-storage?files_named=checkpoint.pt")).GetProperty("outputs").EnumerateArray().Single(o => o.GetProperty("order").GetString() == order);
        var file = output.GetProperty("files")[0];
        return (file.GetProperty("name").GetString(), file.GetProperty("named").GetString());
    }

    [Test]
    public async Task A_trained_model_reads_a_name_made_from_its_order_until_a_person_names_it_and_back_when_they_clear_it()
    {
        var couch = StackCatalogue.Load(Testbed.StacksPath()).Templates.Single(t => t.Name == "couch");
        var order = TrainedModel(_account, couch.Image, "--input-data-path", "/input/data/tiny.txt", "--output-dir", "/output", "--max-steps", "2000", "--learning-rate", "0.001");
        Assert.That(await ModelName(order), Is.EqualTo(("tiny.txt · Training steps 2000 · 20261126-161634", "made")), "the input file, then what differs from the template, by its title, then its folder");
        var plain = TrainedModel(_account, couch.Image, couch.Args);
        Assert.That(await ModelName(plain), Is.EqualTo(("shakespeare.txt · 20261126-161634", "made")), "as the template ran it");
        var long_ = TrainedModel(_account, couch.Image, "--input-data-path", "/input/" + new string('a', 78) + "\U0001F600.txt", "--max-steps", "7");
        var (longName, _) = await ModelName(long_);
        Assert.That(longName!.Length, Is.LessThanOrEqualTo(80));
        Assert.That(longName, Does.Contain("… · ").And.EndWith(" · 20261126-161634").And.Not.Contain("\uD83D…"), "cut at a whole character, never half of one, keeping its folder");
        var earlier = TrainedModel(_account, couch.Image.Split('@')[0] + "@sha256:" + new string('0', 64), "--input-data-path", "/input/data/tiny.txt");
        Assert.That(await ModelName(earlier), Is.EqualTo(("tiny.txt · 20261126-161634", "made")), "an earlier build of the template's image is read by the template");
        var busybox = TrainedModel(_account, "busybox:1.37", "--anything", "1");
        Assert.That(await ModelName(busybox), Is.EqualTo(($"Order {busybox[..6]} · 20261126-161634", "made")), "a public image a template runs too is not that template's");
        var other = TrainedModel(_account, "ghcr.io/example/own:1", "--anything", "1");
        Assert.That(await ModelName(other), Is.EqualTo(($"Order {other[..6]} · 20261126-161634", "made")), "no template: its short id");

        var named = (await Ok(Send(_agent, _account, "name-model", new { Order = order, Path = "20261126-161634/checkpoint.pt", Name = "  Shakespeare, small  " }))).GetProperty("answer");
        Assert.That((named.GetProperty("name").GetString(), named.GetProperty("named").GetString()), Is.EqualTo(("Shakespeare, small", "own")));
        Assert.That(await ModelName(order), Is.EqualTo(("Shakespeare, small", "own")));
        Assert.That(await ModelName(plain), Is.EqualTo(("shakespeare.txt · 20261126-161634", "made")), "another order's model keeps its own");

        var cleared = (await Ok(Send(_agent, _account, "name-model", new { Order = order, Path = "20261126-161634/checkpoint.pt", Name = " " }))).GetProperty("answer");
        Assert.That(cleared.GetProperty("named").GetString(), Is.EqualTo("made"));
        Assert.That(await ModelName(order), Is.EqualTo(("tiny.txt · Training steps 2000 · 20261126-161634", "made")));
    }

    [Test]
    public async Task An_output_says_what_ran_and_with_files_named_the_orders_that_read_it_so_a_team_s_own_model_finds_its_scores()
    {
        var at = DateTime.UtcNow;
        var model = Guid.NewGuid().ToString();
        _factory.Market.Seed(new Windlet.Contracts.Model.Platform.Order
        {
            Id = model, AccountId = _account, Size = "own", Image = "registry.test/team/finetune:1", Args = ["--data", "/input/data/train/", "--epochs", "1"], Inputs = ["data/train/"],
            Currency = "EUR", DiskBytes = GiB, Phase = OrderPhases.Ended, EndedAt = at.AddMinutes(-30), QueuedAt = at.AddHours(-2),
            OutputState = OutputStates.Stored, OutputAt = at.AddMinutes(-30), OutputBytes = 1010, OutputArchive = "output.tar",
            OutputFiles = [new("peft/adapter_config.json", 10), new("peft/adapter_model.safetensors", 1000)], OutputFileCount = 2
        });
        Store.PutSize($"{_account}/orders/{model}/output.tar", 1010);
        string Reader(int minutes, params string[] inputs)
        {
            var id = Guid.NewGuid().ToString();
            _factory.Market.Seed(new Windlet.Contracts.Model.Platform.Order
            {
                Id = id, AccountId = _account, Size = "own", Image = "registry.test/team/finetune:1", Args = ["--epochs", "0"], Inputs = inputs,
                Currency = "EUR", DiskBytes = GiB, Phase = OrderPhases.Ended, EndedAt = at.AddMinutes(minutes), QueuedAt = at.AddMinutes(minutes - 1)
            });
            return id;
        }
        var first = Reader(-20, "data/eval/", $"orders/{model}/");
        var second = Reader(-10, $"orders/{model}/");
        Reader(-5, "data/eval/");

        var output = (await Query(_agent, _account, "get-storage?files_named=adapter_config.json")).GetProperty("outputs").EnumerateArray().Single(o => o.GetProperty("order").GetString() == model);
        var plain = (await Query(_agent, _account, "get-storage")).GetProperty("outputs").EnumerateArray().Single(o => o.GetProperty("order").GetString() == model);
        Assert.Multiple(() =>
        {
            Assert.That(output.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString()), Is.EqualTo(new[] { "peft/adapter_config.json" }), "a PEFT adapter found by its config's name");
            Assert.That(output.GetProperty("read_by").EnumerateArray().Select(r => r.GetString()), Is.EqualTo(new[] { second, first }), "the orders that read it, newest first: its scores and continuations");
            Assert.That(plain.GetProperty("image").GetString(), Is.EqualTo("registry.test/team/finetune:1"), "what ran");
            Assert.That(plain.GetProperty("args").EnumerateArray().Select(a => a.GetString()), Is.EqualTo(new[] { "--data", "/input/data/train/", "--epochs", "1" }));
            Assert.That(plain.GetProperty("inputs").EnumerateArray().Select(i => i.GetString()), Is.EqualTo(new[] { "data/train/" }), "what it read, so a page names the model by its data (Windlet.Ui#275)");
            Assert.That(plain.GetProperty("read_by").ValueKind, Is.EqualTo(JsonValueKind.Null), "no files asked for, no readers read");
        });
    }

    [Test]
    public async Task Name_model_is_refused_by_the_field_for_what_it_cannot_name()
    {
        var order = TrainedModel(_account, "i");
        const string path = "20261126-161634/checkpoint.pt";
        Assert.That((await Refused(Send(_agent, _account, "name-model", new { Order = order, Path = "elsewhere/checkpoint.pt", Name = "x" }))).Message, Does.StartWith("Path:"));
        Assert.That((await Refused(Send(_agent, _account, "name-model", new { Order = order, Path = "./20261126-161634/checkpoint.pt", Name = "x" }))).Message, Does.Contain("cannot be named"), "a path the market would drop is refused in words, not left to time out");
        Assert.That((await Refused(Send(_agent, _account, "name-model", new { Order = order, Path = path, Name = new string('a', 81) }))).Message, Does.StartWith("Name:"));
        var pending = await RunToEnd(await Order(_agent, _account));
        Assert.That((await Refused(Send(_agent, _account, "name-model", new { Order = pending, Path = path, Name = "x" }))).Message, Does.StartWith("Order:"));
        var others = TrainedModel(_other, "i");
        Assert.That((await Refused(Send(_agent, _account, "name-model", new { Order = others, Path = path, Name = "x" }))).Message, Does.StartWith("Order:"));
    }

    private static (string? At, string By) Expiry(JsonElement item) =>
        (item.GetProperty("expires_at").ValueKind == JsonValueKind.Null ? null : item.GetProperty("expires_at").GetDateTime().ToString("yyyy-MM-dd"), item.GetProperty("expiry").GetString()!);

    [Test]
    public async Task An_items_own_value_wins_over_the_accounts_and_the_accounts_over_the_platforms_and_zero_keeps_until_deleted()
    {
        var stored = DateTime.UtcNow.AddDays(-10);
        _factory.Accounting.Seed(_account, "data/a.csv", 100, stored);
        var order = StoredOutput(_account, stored);
        JsonElement Object(JsonElement storage) => storage.GetProperty("objects")[0];
        JsonElement Output(JsonElement storage) => storage.GetProperty("outputs")[0];

        var storage = await Query(_agent, _account, "get-storage");
        Assert.That(new[] { Expiry(Object(storage)), Expiry(Output(storage)) }, Is.EqualTo(new[] { ((string?)null, "platform"), ((string?)null, "platform") }), "the platform keeps until deleted by default");

        await SetSetting("storage.keep_days", 30);
        storage = await Query(_agent, _account, "get-storage");
        Assert.That(Expiry(Object(storage)), Is.EqualTo((stored.AddDays(30).ToString("yyyy-MM-dd"), "platform")));
        Assert.That(Expiry(Output(storage)), Is.EqualTo((stored.AddDays(30).ToString("yyyy-MM-dd"), "platform")));
        Assert.That(Expiry((await Query(_agent, _account, $"get-job-output?order={order}"))), Is.EqualTo((stored.AddDays(30).ToString("yyyy-MM-dd"), "platform")));
        var listed = (await Query(_agent, _account, "get-orders")).GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("order").GetString() == order);
        Assert.That(listed.GetProperty("output_expires_at").GetDateTime().ToString("yyyy-MM-dd"), Is.EqualTo(stored.AddDays(30).ToString("yyyy-MM-dd")));
        var stats = (await Query(_agent, _account, $"get-job-stats?order={order}")).GetProperty("order");
        Assert.That(stats.GetProperty("output_expires_at").GetDateTime().ToString("yyyy-MM-dd"), Is.EqualTo(stored.AddDays(30).ToString("yyyy-MM-dd")), "get-job-stats says it as get-orders does");

        await SetAccountKeep(_account, 0);
        storage = await Query(_agent, _account, "get-storage");
        Assert.That(Expiry(Object(storage)), Is.EqualTo(((string?)null, "account")), "the account's own 0 keeps until deleted whatever the platform's");

        var until = DateTime.UtcNow.AddDays(100);
        var set = (await Ok(Send(_agent, _account, "set-expiry", new { Key = "data/a.csv", Until = until.ToString("O") }))).GetProperty("answer");
        Assert.That(set.GetProperty("expiry").GetString(), Is.EqualTo("own"));
        await Ok(Send(_agent, _account, "set-expiry", new { Order = order, Until = "deleted" }));
        storage = await Query(_agent, _account, "get-storage");
        Assert.That(Expiry(Object(storage)), Is.EqualTo((until.ToString("yyyy-MM-dd"), "own")));
        Assert.That(Expiry(Output(storage)), Is.EqualTo(((string?)null, "own")));

        await Ok(Send(_agent, _account, "set-expiry", new { Key = "data/a.csv", Until = "default" }));
        await SetAccountKeep(_account, "default");
        Assert.That(Expiry(Object(await Query(_agent, _account, "get-storage"))), Is.EqualTo((stored.AddDays(30).ToString("yyyy-MM-dd"), "platform")));
    }

    [Test]
    public async Task Set_expiry_is_refused_by_the_field_for_what_it_cannot_set()
    {
        _factory.Accounting.Seed(_account, "data/a.csv", 100);
        Assert.That((await Refused(Send(_agent, _account, "set-expiry", new { Key = "data/none.csv", Until = "deleted" }))).Message, Does.StartWith("Key:"));
        Assert.That((await Refused(Send(_agent, _account, "set-expiry", new { Key = "data/a.csv", Until = DateTime.UtcNow.AddMinutes(-1).ToString("O") }))).Message, Does.StartWith("Until:").And.Contain("delete-objects"));
        Assert.That((await Refused(Send(_agent, _account, "set-expiry", new { Key = "data/a.csv", Until = DateTime.UtcNow.AddDays(3651).ToString("O") }))).Message, Does.StartWith("Until:"));
        Assert.That((await Refused(Send(_agent, _account, "set-expiry", new { Key = "data/a.csv", Until = "soon" }))).Message, Does.StartWith("Until:"));
        Assert.That((await Refused(Send(_agent, _account, "set-expiry", new { Key = "data/a.csv", Order = "x", Until = "deleted" }))).Message, Does.StartWith("Key:"));
        var pending = await RunToEnd(await Order(_agent, _account));
        Assert.That((await Refused(Send(_agent, _account, "set-expiry", new { Order = pending, Until = "deleted" }))).Message, Does.StartWith("Order:").And.Contain("KeepDays"));
        var others = StoredOutput(_other, DateTime.UtcNow);
        Assert.That((await Refused(Send(_agent, _account, "set-expiry", new { Order = others, Until = "deleted" }))).Message, Does.StartWith("Order:"));
    }

    [Test]
    public async Task What_is_due_is_listed_first_on_the_platforms_lane_and_expires_once_due_freeing_the_quota_and_never_before()
    {
        var old = DateTime.UtcNow.AddDays(-10);
        _factory.Accounting.Seed(_account, "data/old.csv", 400, old);
        _factory.Accounting.Seed(_account, "data/new.csv", 100);
        _factory.Accounting.Seed(_other, "data/theirs.csv", 100, old);
        var order = StoredOutput(_account, old.AddDays(1), 1000);
        Assert.That((await Query(_platform, "platform-001", "list-expiring-storage")).GetProperty("items").GetArrayLength(), Is.Zero, "nothing expires while every value is 0");
        Assert.That((await _agent.GetAsync($"{Surface(_account)}/queries/list-expiring-storage")).IsSuccessStatusCode, Is.False, "the platform's lane only");

        await SetAccountKeep(_account, 7);
        var items = (await Query(_platform, "platform-001", "list-expiring-storage")).GetProperty("items").EnumerateArray().ToList();
        Assert.That(items.Select(i => (i.GetProperty("account").GetString(), i.GetProperty("key").GetString() ?? i.GetProperty("order").GetString())),
            Is.EqualTo(new[] { (_account, "data/old.csv"), (_account, order), (_account, "data/new.csv") }), "the first to expire first; another account keeps the platform's 0");

        var early = await Refused(Send(_platform, _account, "expire-storage", new { TenantId = _account, Key = "data/new.csv" }));
        Assert.That((early.Code, early.Message), Is.EqualTo(("NOT_DUE", early.Message)));
        Assert.That(_factory.Accounting.ObjectsOf(_account).Select(o => o.Key), Does.Contain("data/new.csv"));

        var before = (await Query(_agent, _account, "get-storage")).GetProperty("used_bytes").GetInt64();
        await Ok(Send(_platform, _account, "expire-storage", new { TenantId = _account, Key = "data/old.csv" }));
        await Ok(Send(_platform, _account, "expire-storage", new { TenantId = _account, Order = order }));
        Assert.That(Store.Has($"{_account}/data/old.csv"), Is.False);
        Assert.That(Store.Has($"{_account}/orders/{order}/output.tar"), Is.False);
        Assert.That((await Query(_agent, _account, "get-storage")).GetProperty("used_bytes").GetInt64(), Is.EqualTo(before - 1400));
        var output = await Query(_agent, _account, $"get-job-output?order={order}");
        Assert.That((output.GetProperty("state").GetString(), output.GetProperty("reason").GetString()), Is.EqualTo(("forgotten", "it expired 7 days after it was stored, as the account keeps what it stores (storage.keep_days)")));
        await Ok(Send(_platform, _account, "expire-storage", new { TenantId = _account, Order = order }));
        await Ok(Send(_platform, _account, "expire-storage", new { TenantId = _account, Key = "data/old.csv" }));
        Assert.That(((await Query(_agent, _account, $"get-job-output?order={order}")).GetProperty("state").GetString(), (await Query(_agent, _account, "get-storage")).GetProperty("used_bytes").GetInt64()),
            Is.EqualTo(("forgotten", before - 1400)), "sent again, it is answered as done and deletes nothing more");
        Assert.That((await Send(_agent, _account, "expire-storage", new { TenantId = _account, Key = "data/new.csv" })).StatusCode, Is.Not.EqualTo(HttpStatusCode.Created), "the platform's alone");
    }

    [Test]
    public async Task An_uploads_and_an_orders_KeepDays_are_each_items_own_value_and_an_order_lands_its_files_with_it()
    {
        var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = "data/k.csv", Bytes = 10L, KeepDays = 3 }))).GetProperty("answer");
        Store.PutSize(Stage(answer), 10);
        await Ok(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = answer.GetProperty("upload").GetString() }));
        var kept = _factory.Accounting.ObjectsOf(_account).Single();
        Assert.That(kept.KeepDays, Is.EqualTo(3));
        var written = (await Ok(Send(_agent, _account, "request-upload", System.Text.Json.Nodes.JsonNode.Parse($$"""{"TenantId":"{{_account}}","Key":"data/k2.csv","Bytes":10,"KeepDays":3.0}""")!))).GetProperty("answer");
        Store.PutSize(Stage(written), 10);
        await Ok(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = written.GetProperty("upload").GetString() }));
        Assert.That(_factory.Accounting.ObjectsOf(_account).Single(o => o.Key == "data/k2.csv").KeepDays, Is.EqualTo(3), "3.0 is the whole number 3, never dropped");
        Assert.That(Expiry((await Query(_agent, _account, "get-storage")).GetProperty("objects")[0]), Is.EqualTo((kept.StoredAt.AddDays(3).ToString("yyyy-MM-dd"), "own")));

        var id = Guid.NewGuid().ToString();
        await Ok(Send(_agent, _account, "run-job", new { CorrelationId = id, TenantId = _account, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1.2", DeadlineSeconds = 600, KeepDays = 0, Land = true, DiskBytes = 10 * GiB }));
        Assert.That(_factory.Market.Order(id)!.KeepDays, Is.EqualTo(0));
    }

    private string OutputOf(string account, DateTime storedAt, string archive = "output.tar", IReadOnlyList<OutputName>? names = null, params (string Path, string Text)[] files)
    {
        var id = Guid.NewGuid().ToString();
        long offset = 512;
        var listed = new List<OutputFile>();
        var body = new System.Text.StringBuilder(new string('x', 512));
        foreach (var (path, text) in files)
        {
            var bytes = System.Text.Encoding.UTF8.GetByteCount(text);
            listed.Add(new OutputFile(path, bytes, archive == "output.tar" ? offset : null));
            body.Append(text);
            offset += bytes;
        }
        _factory.Market.Seed(new Windlet.Contracts.Model.Platform.Order
        {
            Id = id, AccountId = account, Size = "own", Image = "registry.test/team/finetune:1", Args = ["--epochs", "3"], Inputs = ["data/train.jsonl"], Currency = "EUR", DiskBytes = GiB,
            Phase = OrderPhases.Ended, EndedAt = storedAt, OutputState = OutputStates.Stored, OutputAt = storedAt, OutputBytes = offset, OutputArchive = archive, QueuedAt = storedAt.AddMinutes(-5),
            OutputFiles = listed, OutputFileCount = listed.Count, OutputNames = names ?? []
        });
        Store.PutAsync($"{account}/orders/{id}/{archive}", body.ToString()).GetAwaiter().GetResult();
        return id;
    }

    private void Uploaded(string account, string key, string text, DateTime storedAt, string upload = "seed")
    {
        _factory.Accounting.Seed(account, key, System.Text.Encoding.UTF8.GetByteCount(text), storedAt, upload);
        Store.PutAsync($"{account}/{key}", text).GetAwaiter().GetResult();
    }

    private async Task<List<JsonElement>> ModelsOf(string query = "")
    {
        var rows = new List<JsonElement>();
        string? after = null;
        do
        {
            var page = await Query(_agent, _account, $"get-models?limit=2{query}{(after is null ? "" : "&after=" + Uri.EscapeDataString(after))}");
            rows.AddRange(page.GetProperty("models").EnumerateArray().Select(m => m.Clone()));
            after = page.GetProperty("next").GetString();
        } while (after is not null);
        return rows;
    }

    private static string Prefix(JsonElement model) => model.GetProperty("model").GetString()!;

    private static string[] Tags(JsonElement model) => model.GetProperty("tags").EnumerateArray().Select(t => t.GetString()!).ToArray();

    [Test]
    public async Task Get_models_lists_each_folder_that_holds_a_model_newest_first_a_page_at_a_time_and_nothing_else()
    {
        var at = DateTime.UtcNow.AddHours(-3);
        var epochs = OutputOf(_account, at.AddHours(1), files: [("peft-epoch-1/adapter_config.json", "{}"), ("peft-epoch-1/adapter_model.safetensors", "w"), ("peft-epoch-2/adapter_config.json", "{}"), ("peft-epoch-3/adapter_config.json", "{}"), ("losses.json", "[]")]);
        var couch = OutputOf(_account, at.AddHours(2), files: [("20261126-161634/checkpoint.pt", "w")]);
        OutputOf(_account, at.AddHours(2.5), files: [("score.json", "{}")]);
        Uploaded(_account, "models/synion/full154-epoch-3/config.json", "{}", at.AddMinutes(30), "upload-a");
        Uploaded(_account, "models/synion/full154-epoch-3/results.md", "# 70%\n", at.AddHours(2.75), "upload-b");
        Uploaded(_account, "models/synion/full154-epoch-3/model.safetensors", "w", at.AddMinutes(30), "upload-c");
        Uploaded(_account, "models/notes/readme.txt", "x", at, "upload-d");
        Uploaded(_account, "data/x/config.json", "{}", at.AddHours(2.9), "upload-e");
        OutputOf(_other, at.AddHours(2.9), files: [("adapter_config.json", "{}")]);

        var models = await ModelsOf();
        Assert.Multiple(() =>
        {
            Assert.That(models.Select(Prefix), Is.EqualTo(new[] { $"orders/{couch}/20261126-161634/", $"orders/{epochs}/peft-epoch-1/", $"orders/{epochs}/peft-epoch-2/", $"orders/{epochs}/peft-epoch-3/", "models/synion/full154-epoch-3/" }),
                "newest stored first, by prefix among one output's; a page of two at a time loses and repeats none; a scoring order, a folder outside models/ and another account's are not models");
            var upload = models[^1];
            Assert.That((upload.GetProperty("kind").GetString(), upload.GetProperty("order").ValueKind, upload.GetProperty("name").GetString(), upload.GetProperty("named").GetString(), upload.GetProperty("has_results").GetBoolean()),
                Is.EqualTo(("upload", JsonValueKind.Null, "full154-epoch-3", "made", true)));
            Assert.That(upload.GetProperty("stored_at").GetDateTime(), Is.EqualTo(at.AddMinutes(30)).Within(TimeSpan.FromSeconds(1)), "its first model file's, not its results' uploaded later");
            Assert.That((models[1].GetProperty("kind").GetString(), models[1].GetProperty("order").GetString(), models[1].GetProperty("has_results").GetBoolean(), models[1].GetProperty("files_truncated").GetBoolean()),
                Is.EqualTo(("order", epochs, false, false)));
            Assert.That(models[1].GetProperty("expiry").GetString(), Is.EqualTo("platform"));
        });
        Assert.That((await _agent.GetAsync($"{Surface(_account)}/queries/get-models?after=nope")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await _agent.GetAsync($"{Surface(_account)}/queries/get-models?tag=Bad")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task A_models_results_are_the_results_md_in_its_folder_for_either_kind_and_an_outputs_root_reads_its_orders_results()
    {
        var at = DateTime.UtcNow.AddHours(-1);
        var epochs = OutputOf(_account, at, files: [("peft-epoch-1/adapter_config.json", "{}"), ("peft-epoch-1/results.md", "# Epoch 1 ✓\n"), ("peft-epoch-2/adapter_config.json", "{}")]);
        var root = OutputOf(_account, at, files: [("adapter_config.json", "{}"), ("results.md", "# Run\n")]);
        var packed = OutputOf(_account, at, archive: "output.tar.gz", files: [("adapter_config.json", "{}"), ("results.md", "# Packed\n")]);
        Uploaded(_account, "models/team/x/adapter_config.json", "{}", at);
        Uploaded(_account, "models/team/x/results.md", "# Uploaded\n", at);
        Uploaded(_account, "models/team/bad/results.md", "ÿ", at);
        _factory.Accounting.Seed(_account, "models/team/bad/results.md", 1, at);
        Store.PutBytes($"{_account}/models/team/bad/results.md", [0xff]);

        async Task<(string? Source, string? Markdown, string? Unread)> Results(string model)
        {
            var r = await Query(_agent, _account, $"get-model-results?model={Uri.EscapeDataString(model)}");
            return (r.GetProperty("source").GetString(), r.GetProperty("markdown").GetString(), r.GetProperty("unread").GetString());
        }
        Assert.That(await Results($"orders/{epochs}/peft-epoch-1/"), Is.EqualTo(("run", "# Epoch 1 ✓\n", (string?)null)));
        Assert.That(await Results($"orders/{epochs}/peft-epoch-2/"), Is.EqualTo(((string?)null, (string?)null, (string?)null)), "none is no error");
        Assert.That(await Results("models/team/x/"), Is.EqualTo(("upload", "# Uploaded\n", (string?)null)));
        Assert.That((await Results("models/team/bad/")).Unread, Is.EqualTo("its results.md is not valid UTF-8"));
        Assert.That(await Results($"orders/{root}/"), Is.EqualTo(("run", "# Run\n", (string?)null)));
        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = root, Markdown = "## Set\n" }));
        Assert.That(await Results($"orders/{root}/"), Is.EqualTo(("set", "## Set\n", (string?)null)), "at an output's root, its order's results set first");
        Assert.That((await Results($"orders/{packed}/")).Unread, Does.Contain("output.tar.gz"), "an output stored whole is still listed and says why");
        Assert.That((await ModelsOf()).Single(m => Prefix(m) == $"orders/{root}/").GetProperty("has_results").GetBoolean(), Is.True);

        var missing = await _agent.GetAsync($"{Surface(_account)}/queries/get-model-results?model={Uri.EscapeDataString("models/team/none/")}");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await missing.Content.ReadAsStringAsync(), Does.Contain("MODEL_NOT_FOUND"));
        foreach (var bad in new[] { "", "models/x", "models/../x/" })
            Assert.That((await _agent.GetAsync($"{Surface(_account)}/queries/get-model-results?model={Uri.EscapeDataString(bad)}")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), bad);
        Assert.That((await _otherAgent.GetAsync($"{Surface(_other)}/queries/get-model-results?model={Uri.EscapeDataString($"orders/{epochs}/peft-epoch-1/")}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task A_model_in_a_folder_with_no_results_of_its_own_reads_its_orders_results_set_first_then_the_runs_at_the_root()
    {
        var at = DateTime.UtcNow.AddHours(-1);
        var epochs = OutputOf(_account, at, files: [("peft-epoch-1/adapter_config.json", "{}"), ("peft-epoch-1/results.md", "# Epoch 1\n"), ("peft-epoch-2/adapter_config.json", "{}"), ("results.md", "# Run\n")]);
        var bare = OutputOf(_account, at, files: [("peft-epoch-1/adapter_config.json", "{}")]);
        var packed = OutputOf(_account, at, archive: "output.tar.gz", files: [("peft-epoch-1/adapter_config.json", "{}"), ("results.md", "# Packed\n")]);
        var large = OutputOf(_account, at, files: [("peft-epoch-1/adapter_config.json", "{}"), ("results.md", new string('x', ObjectKeys.ResultsMaxBytes + 1))]);
        var empty = OutputOf(_account, at, files: [("peft-epoch-1/adapter_config.json", "{}"), ("results.md", "")]);
        var ownEmpty = OutputOf(_account, at, files: [("peft-epoch-1/adapter_config.json", "{}"), ("peft-epoch-1/results.md", ""), ("results.md", "# Root\n")]);
        Uploaded(_account, "models/team/blank/config.json", "{}", at);
        Uploaded(_account, "models/team/blank/results.md", "", at);
        var ownLarge = OutputOf(_account, at, files: [("peft-epoch-1/adapter_config.json", "{}"), ("peft-epoch-1/results.md", new string('x', ObjectKeys.ResultsMaxBytes + 1)), ("results.md", "# Run\n")]);

        async Task<(string? Source, string? Markdown)> Results(string model)
        {
            var r = await Query(_agent, _account, $"get-model-results?model={Uri.EscapeDataString(model)}");
            return (r.GetProperty("source").GetString(), r.GetProperty("markdown").GetString());
        }
        bool Has(List<JsonElement> models, string model) => models.Single(m => Prefix(m) == model).GetProperty("has_results").GetBoolean();

        Assert.That(await Results($"orders/{epochs}/peft-epoch-2/"), Is.EqualTo(("order", "# Run\n")), "the run's results.md at its output's root");
        Assert.That(await Results($"orders/{bare}/peft-epoch-1/"), Is.EqualTo(((string?)null, (string?)null)));
        var unread = (await Query(_agent, _account, $"get-model-results?model={Uri.EscapeDataString($"orders/{packed}/peft-epoch-1/")}")).GetProperty("unread").GetString();
        Assert.That(unread, Does.StartWith("its order's output is one output.tar.gz"), "says the results it cannot read are its order's");
        var tooLarge = (await Query(_agent, _account, $"get-model-results?model={Uri.EscapeDataString($"orders/{large}/peft-epoch-1/")}")).GetProperty("unread").GetString();
        Assert.That(tooLarge, Does.StartWith("its order's results.md is "));
        Assert.That(await Results($"orders/{empty}/peft-epoch-1/"), Is.EqualTo(((string?)null, (string?)null)));
        var listed = await ModelsOf();
        Assert.That(Has(listed, $"orders/{empty}/peft-epoch-1/"), Is.False, "an empty results.md is none, as get-model-results reads it");
        Assert.That(Has(listed, "models/team/blank/"), Is.False, "an empty uploaded results.md too");
        Assert.That(await Results("models/team/blank/"), Is.EqualTo(((string?)null, (string?)null)));
        Assert.That(await Results($"orders/{ownEmpty}/peft-epoch-1/"), Is.EqualTo(("order", "# Root\n")), "an empty results.md of its own is none, so its order's show");
        Assert.That(Has(listed, $"orders/{ownEmpty}/peft-epoch-1/"), Is.True);
        Assert.That((Has(listed, $"orders/{large}/peft-epoch-1/"), Has(listed, $"orders/{ownLarge}/peft-epoch-1/")), Is.EqualTo((true, true)), "results not read still count, unread saying why");
        var before = await ModelsOf();
        Assert.That((Has(before, $"orders/{epochs}/peft-epoch-2/"), Has(before, $"orders/{bare}/peft-epoch-1/")), Is.EqualTo((true, false)));

        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = epochs, Markdown = "## Set\n" }));
        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = bare, Markdown = "## Bare\n" }));
        Assert.That(await Results($"orders/{epochs}/peft-epoch-2/"), Is.EqualTo(("set", "## Set\n")), "results set on its order, before the run's");
        Assert.That(await Results($"orders/{bare}/peft-epoch-1/"), Is.EqualTo(("set", "## Bare\n")));
        Assert.That(await Results($"orders/{epochs}/peft-epoch-1/"), Is.EqualTo(("run", "# Epoch 1\n")), "its own folder's results.md first");
        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = ownLarge, Markdown = "## Set\n" }));
        var own = await Query(_agent, _account, $"get-model-results?model={Uri.EscapeDataString($"orders/{ownLarge}/peft-epoch-1/")}");
        Assert.That((own.GetProperty("source").GetString(), own.GetProperty("markdown").GetString(), own.GetProperty("unread").GetString()), Is.EqualTo(((string?)null, (string?)null, $"its results.md is {ObjectKeys.ResultsMaxBytes + 1} bytes, over 256 KiB ({ObjectKeys.ResultsMaxBytes} bytes)")),
            "its own results.md, not read, says why rather than showing its order's");
        Assert.That(Has(await ModelsOf(), $"orders/{bare}/peft-epoch-1/"), Is.True);

        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = bare, Markdown = "" }));
        Assert.That(await Results($"orders/{bare}/peft-epoch-1/"), Is.EqualTo(((string?)null, (string?)null)), "cleared from its order, cleared from its models");
        Assert.That(Has(await ModelsOf(), $"orders/{bare}/peft-epoch-1/"), Is.False);
    }

    [Test]
    public async Task A_results_md_uploaded_into_a_trained_models_folder_is_read_before_its_runs_and_its_orders_and_only_there_under_orders()
    {
        var at = DateTime.UtcNow.AddHours(-1);
        var order = OutputOf(_account, at, files: [("peft/adapter_config.json", "{}"), ("peft-epoch-1/adapter_config.json", "{}"), ("peft-epoch-1/results.md", "# Run\n"), ("peft-epoch-2/adapter_config.json", "{}"), ("adapter_config.json", "{}")]);
        var others = OutputOf(_other, at, files: [("peft/adapter_config.json", "{}")]);
        await Ok(Send(_agent, _account, "set-order-results", new { TenantId = _account, Order = order, Markdown = "## Order\n" }));

        async Task Upload(string key, string text)
        {
            var answer = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = key, Bytes = System.Text.Encoding.UTF8.GetByteCount(text) }))).GetProperty("answer");
            await Store.PutAsync(Stage(answer), text);
            await Ok(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = answer.GetProperty("upload").GetString() }));
        }
        async Task<(string? Source, string? Markdown)> Results(string model)
        {
            var r = await Query(_agent, _account, $"get-model-results?model={Uri.EscapeDataString(model)}");
            return (r.GetProperty("source").GetString(), r.GetProperty("markdown").GetString());
        }
        async Task<string> Refusal(string key, long bytes = 10) => (await Refused(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = key, Bytes = bytes }))).Message;

        await Upload($"orders/{order}/peft-epoch-1/results.md", "## Scored: epoch 1\n");
        await Upload($"orders/{order}/peft/results.md", "## Scored: best\n");
        Assert.That(await Results($"orders/{order}/peft-epoch-1/"), Is.EqualTo(("upload", "## Scored: epoch 1\n")), "before the results.md its run left in the folder");
        Assert.That(await Results($"orders/{order}/peft/"), Is.EqualTo(("upload", "## Scored: best\n")), "before its order's");
        Assert.That(await Results($"orders/{order}/peft-epoch-2/"), Is.EqualTo(("set", "## Order\n")), "another of the order's models keeps its order's");
        Assert.That((await ModelsOf()).Where(m => Prefix(m).StartsWith($"orders/{order}/")).Select(Prefix), Is.EquivalentTo(new[] { $"orders/{order}/", $"orders/{order}/peft/", $"orders/{order}/peft-epoch-1/", $"orders/{order}/peft-epoch-2/" }), "no model of its own");

        Assert.That(await Refusal($"orders/{order}/results.md"), Does.Contain("platform's").And.Contain("<the model's folder>/results.md"), "the root's results are set on the order");
        Assert.That(await Refusal($"orders/{order}/peft/adapter_config.json"), Does.Contain("platform's"), "nothing but results.md");
        Assert.That(await Refusal($"orders/{order}/notes/results.md"), Does.StartWith("Key:").And.Contain("not one of"), "beside a model only");
        Assert.That(await Refusal($"orders/{others}/peft/results.md"), Does.StartWith("Order:"), "another account's order");
        Assert.That(await Refusal($"orders/{order}/peft-epoch-2/results.md", ObjectKeys.ResultsMaxBytes + 1), Does.StartWith("Bytes:"));

        await Ok(Send(_agent, _account, "delete-objects", new { TenantId = _account, Key = $"orders/{order}/peft-epoch-1/results.md" }));
        Assert.That(await Results($"orders/{order}/peft-epoch-1/"), Is.EqualTo(("run", "# Run\n")), "deleted, its run's show again");

        var bare = OutputOf(_account, at, files: [("peft/adapter_config.json", "{}")]);
        Assert.That((await ModelsOf()).Single(m => Prefix(m) == $"orders/{bare}/peft/").GetProperty("has_results").GetBoolean(), Is.False);
        await Upload($"orders/{bare}/peft/results.md", "## Bare\n");
        Assert.That((await ModelsOf()).Single(m => Prefix(m) == $"orders/{bare}/peft/").GetProperty("has_results").GetBoolean(), Is.True);
        Assert.That((await Query(_agent, _account, $"get-object-url?key={Uri.EscapeDataString($"orders/{bare}/peft/results.md")}")).GetProperty("url").GetString(), Is.Not.Empty, "read as any object of the account");
        await Ok(Send(_agent, _account, "forget-job-output", new { TenantId = _account, Order = bare }));
        Assert.That(Store.Has($"{_account}/orders/{bare}/peft/results.md"), Is.False, "forgotten with its output");
        Assert.That((await Query(_agent, _account, $"get-storage?prefix={Uri.EscapeDataString($"orders/{bare}/")}")).GetProperty("objects").GetArrayLength(), Is.EqualTo(0), "and no longer counted");
        Assert.That(await Refusal($"orders/{bare}/peft/results.md"), Does.StartWith("Key:").And.Contain("not stored"), "an output forgotten holds no model");

        var late = OutputOf(_account, at, files: [("peft/adapter_config.json", "{}")]);
        var opened = (await Ok(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = $"orders/{late}/peft/results.md", Bytes = 5 }))).GetProperty("answer");
        await Ok(Send(_agent, _account, "forget-job-output", new { TenantId = _account, Order = late }));
        await Store.PutAsync(Stage(opened), "# Late");
        Assert.That((await Refused(Send(_agent, _account, "complete-upload", new { TenantId = _account, Upload = opened.GetProperty("upload").GetString() }))).Message, Does.Contain("not stored"), "forgotten while its upload was open");
        Assert.That(Store.Has($"{_account}/orders/{late}/peft/results.md"), Is.False);

        var left = OutputOf(_account, at, files: [("peft/adapter_config.json", "{}")]);
        await Upload($"orders/{left}/peft/results.md", "# Left\n");
        _factory.Market.Order(left)!.OutputState = OutputStates.Forgotten;
        Assert.That((await Refused(Send(_agent, _account, "forget-job-output", new { TenantId = _account, Order = left }))).Message, Does.StartWith("Order:"));
        Assert.That(Store.Has($"{_account}/orders/{left}/peft/results.md"), Is.False, "a forget sent again clears what a failed one left");

        var nested = OutputOf(_account, at, files: [("a/b/adapter_config.json", "{}")]);
        await Upload($"orders/{nested}/a/b/results.md", "# First\n");
        await Upload($"orders/{nested}/a/b/results.md", "# Second\n");
        Assert.That(await Results($"orders/{nested}/a/b/"), Is.EqualTo(("upload", "# Second\n")), "a folder in a folder, replaced as any key is");
        Assert.That(Expiry((await Query(_agent, _account, $"get-storage?prefix={Uri.EscapeDataString($"orders/{nested}/")}")).GetProperty("objects")[0]), Is.EqualTo(((string?)null, "own")), "kept as long as its output");
        Assert.That((await Refused(Send(_agent, _account, "request-upload", new { TenantId = _account, Key = $"orders/{nested}/a/b/results.md", Bytes = 5, KeepDays = 3 }))).Message, Does.StartWith("KeepDays:"));
        Assert.That((await Refused(Send(_agent, _account, "delete-objects", new { TenantId = _account, Prefix = $"orders/{nested}/a/b/" }))).Message, Does.Contain("platform's"), "by its Key only");
        Assert.That((await Refused(Send(_agent, _account, "set-expiry", new { TenantId = _account, Key = $"orders/{nested}/a/b/results.md", Until = "deleted" }))).Message, Does.Contain("set the output's expiry"));
    }

    [Test]
    public async Task The_fake_Accounting_refuses_a_model_command_for_an_anchor_stored_before_the_one_held_while_that_one_still_holds_as_the_aggregate_does()
    {
        var accounting = _factory.Accounting;
        var at = DateTime.UtcNow;
        accounting.Seed(_account, "models/s/x/a.pt", 1, at, "u1");
        accounting.Seed(_account, "models/s/x/b.pt", 1, at.AddHours(1), "u2");
        Task Tag(string upload, string file, string tag) => accounting.SendAsync(new CloudEventData.CloudEventRequest
        {
            Id = Guid.NewGuid().ToString(), Type = "AddModelTag", Source = new Uri("accounting", UriKind.Relative), Time = at, DataContentType = "application/json",
            DataSchema = new Uri("add-model-tag/1.0", UriKind.Relative),
            Data = new System.Text.Json.Nodes.JsonObject { ["TenantId"] = _account, ["Model"] = "models/s/x/", ["Anchor"] = upload, ["AnchorKey"] = $"models/s/x/{file}", ["Tag"] = tag }
        });
        await Tag("u2", "b.pt", "keep");
        await Tag("u1", "a.pt", "stale");
        Assert.That(accounting.ModelFactsOf(_account).Select(f => (f.Anchor, string.Join(",", f.Tags))), Is.EqualTo(new[] { ("u2", "keep") }));
    }

    [Test]
    public void The_outputs_read_for_models_ask_one_more_than_they_list_within_what_the_store_answers_at_once_so_a_cut_is_seen() =>
        Assert.That(Models.OutputsMost + 1, Is.LessThanOrEqualTo(Windlet.DataReader.Elastic.ElasticStorageStore.Window));

    [Test]
    public async Task A_model_tagged_hidden_leaves_get_models_unless_hidden_is_asked_and_shows_again_untagged()
    {
        var at = DateTime.UtcNow.AddHours(-1);
        var order = OutputOf(_account, at, files: [("peft/adapter_config.json", "{}")]);
        var trained = $"orders/{order}/peft/";
        Uploaded(_account, "models/team/x/config.json", "{}", at, "upload-h");
        const string upload = "models/team/x/";
        await Ok(Send(_agent, _account, "tag-model", new { Model = upload, Tag = "synion" }));
        await Ok(Send(_agent, _account, "tag-model", new { Model = trained, Tag = "synion" }));

        await Ok(Send(_agent, _account, "tag-model", new { Model = upload, Tag = "hidden" }));
        Assert.That((await ModelsOf()).Select(Prefix), Is.EqualTo(new[] { trained }), "a hidden model leaves the list");
        Assert.That((await ModelsOf("&tag=synion")).Select(Prefix), Is.EqualTo(new[] { trained }), "and every other tag's");
        Assert.That((await ModelsOf("&tag=hidden")).Select(Prefix), Is.EqualTo(new[] { upload }), "only hidden ones under hidden");
        Assert.That((await Query(_agent, _account, "get-models")).GetProperty("tags").EnumerateArray().Select(t => t.GetString()), Is.EqualTo(new[] { "hidden", "synion" }), "hidden is a chip to find them");

        await Ok(Send(_agent, _account, "untag-model", new { Model = upload, Tag = "hidden" }));
        Assert.That((await ModelsOf()).Select(Prefix), Is.EquivalentTo(new[] { trained, upload }), "untagged, it shows again with its tags");
        Assert.That(Tags((await ModelsOf()).Single(m => Prefix(m) == upload)), Is.EqualTo(new[] { "synion" }));
    }

    [Test]
    public async Task Tags_go_on_either_kind_one_at_a_time_filter_get_models_and_a_folder_uploaded_again_starts_with_none()
    {
        var at = DateTime.UtcNow.AddHours(-1);
        var order = OutputOf(_account, at, files: [("peft/adapter_config.json", "{}")]);
        var trained = $"orders/{order}/peft/";
        Uploaded(_account, "models/synion/x/results.md", "# 70%\n", at.AddMinutes(-30), "upload-r");
        Uploaded(_account, "models/synion/x/config.json", "{}", at, "upload-a");
        const string upload = "models/synion/x/";

        var answers = await Task.WhenAll(Ok(Send(_agent, _account, "tag-model", new { Model = upload, Tag = "synion" })), Ok(Send(_agent, _account, "tag-model", new { Model = upload, Tag = "v5" })));
        Assert.That(answers.Select(a => a.GetProperty("answer").GetProperty("model").GetString()), Is.All.EqualTo(upload));
        var sentKeys = _factory.Accounting.Sent.Where(r => r.DataSchema?.ToString() == "add-model-tag/1.0").Select(r => ((System.Text.Json.Nodes.JsonObject)r.Data!)["AnchorKey"]?.GetValue<string>()).ToList();
        Assert.That(sentKeys, Is.All.EqualTo("models/synion/x/config.json"), "an upload's anchor is its model file's, though its results.md was uploaded first");
        await Ok(Send(_agent, _account, "tag-model", new { Model = trained, Tag = "synion" }));
        await Ok(Send(_agent, _account, "tag-model", new { Model = trained, Tag = "synion" }));
        Assert.That(Tags((await ModelsOf()).Single(m => Prefix(m) == upload)), Is.EqualTo(new[] { "synion", "v5" }), "two sent at once both hold");
        Assert.That((await ModelsOf("&tag=v5")).Select(Prefix), Is.EqualTo(new[] { upload }));
        Assert.That((await ModelsOf("&tag=synion")).Select(Prefix), Is.EquivalentTo(new[] { upload, trained }));
        var tagsOf = async (string query) => (await Query(_agent, _account, $"get-models?limit=1{query}")).GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToArray();
        Assert.That(await tagsOf(""), Is.EqualTo(new[] { "synion", "v5" }), "every tag of the account, sorted, past the first page");
        Assert.That(await tagsOf("&tag=v5"), Is.EqualTo(new[] { "synion", "v5" }), "whatever tag was asked");

        var untagged = await Ok(Send(_agent, _account, "untag-model", new { Model = upload, Tag = "v5" }));
        Assert.That(untagged.GetProperty("answer").GetProperty("tags").EnumerateArray().Select(t => t.GetString()), Is.EqualTo(new[] { "synion" }));
        await Ok(Send(_agent, _account, "untag-model", new { Model = upload, Tag = "never" }));

        foreach (var bad in new[] { "Synion", "a=b", "a:b", new string('a', 33), "with space", "v5\n" })
            Assert.That((await Refused(Send(_agent, _account, "tag-model", new { Model = upload, Tag = bad }))).Message, Does.StartWith("Tag:"), bad);
        Assert.That((await Refused(Send(_agent, _account, "tag-model", new { Model = "models/synion/none/", Tag = "x" }))).Message, Does.StartWith("Model:"));
        Assert.That((await Refused(Send(_agent, _account, "tag-model", new { Model = "models/synion/x", Tag = "x" }))).Message, Does.StartWith("Model:"));
        Assert.That((await Refused(Send(_otherAgent, _other, "tag-model", new { Model = trained, Tag = "x" }))).Message, Does.StartWith("Model:"), "another account's model is none of this one's");
        for (var i = 0; i < 15; i++) await Ok(Send(_agent, _account, "tag-model", new { Model = upload, Tag = $"t{i}" }));
        Assert.That((await Refused(Send(_agent, _account, "tag-model", new { Model = upload, Tag = "seventeen" }))).Message, Does.StartWith("Tag:").And.Contain("16"));
        await Ok(Send(_agent, _account, "tag-model", new { Model = upload, Tag = "hidden" }));
        Assert.That(Tags((await ModelsOf("&tag=hidden")).Single(m => Prefix(m) == upload)), Has.Length.EqualTo(17), "hidden does not count, so a model of 16 tags can be hidden");
        Assert.That((await Refused(Send(_agent, _account, "tag-model", new { Model = upload, Tag = "seventeen" }))).Message, Does.StartWith("Tag:"), "nor does it give room for a 17th");
        await Ok(Send(_agent, _account, "untag-model", new { Model = upload, Tag = "hidden" }));

        Uploaded(_account, "models/synion/x/results.md", "# 72%\n", at.AddMinutes(4), "upload-r2");
        Assert.That(Tags((await ModelsOf()).Single(m => Prefix(m) == upload)), Has.Length.EqualTo(16), "new results in its folder are the same model");

        for (var i = 0; i < 14; i++) await Ok(Send(_agent, _account, "tag-model", new { Model = trained, Tag = $"t{i}" }));
        var behind = true;
        _factory.Accounting.Applying = (schema, data) =>
        {
            if (schema != "add-model-tag" || !behind) return;
            behind = false;
            _factory.Accounting.TagBehind(_account, trained, "rival");
        };
        try
        {
            Assert.That((await Refused(Send(_agent, _account, "tag-model", new { Model = trained, Tag = "late" }))).Message, Does.StartWith("Tag:").And.Contain("took the last place"),
                "a tag that lost the last place to one sent at once is refused, not left waiting");
        }
        finally
        {
            _factory.Accounting.Applying = null;
        }

        _factory.Accounting.Seed(_account, "models/synion/x/config.json", 2, at.AddMinutes(5), "upload-b");
        Assert.That(Tags((await ModelsOf()).Single(m => Prefix(m) == upload)), Is.Empty, "stored again, it is another model");
        _factory.Market.Order(order)!.OutputState = OutputStates.Forgotten;
        Assert.That((await ModelsOf()).Select(Prefix), Does.Not.Contain(trained), "a forgotten output's models leave the list, and their tags with them");
    }

    [Test]
    public async Task Name_model_2_names_either_kind_by_its_prefix_and_1_names_the_folder_of_its_path_so_both_show_everywhere()
    {
        var at = DateTime.UtcNow.AddHours(-1);
        var order = OutputOf(_account, at, files: [("peft/adapter_config.json", "{}"), ("peft/adapter_model.safetensors", "w")]);
        var trained = $"orders/{order}/peft/";
        Uploaded(_account, "models/team/x/adapter_config.json", "{}", at);
        const string upload = "models/team/x/";
        Task<JsonElement> NameV2(string model, string? name) => Ok(Send2(model, name));
        Task<HttpResponseMessage> Send2(string model, string? name) =>
            _agent.PostAsync($"{Surface(_account)}/commands", Testbed.Envelope("name-model", "name-model", new { Model = model, Name = name }, "name-model/2.0"));
        async Task<(string, string)> Listed(string model) { var m = (await ModelsOf()).Single(r => Prefix(r) == model); return (m.GetProperty("name").GetString()!, m.GetProperty("named").GetString()!); }
        async Task<(string?, string?)> FileName(string path)
        {
            var output = (await Query(_agent, _account, "get-storage?files_named=adapter_config.json,adapter_model.safetensors")).GetProperty("outputs").EnumerateArray().Single(o => o.GetProperty("order").GetString() == order);
            var file = output.GetProperty("files").EnumerateArray().Single(f => f.GetProperty("path").GetString() == path);
            return (file.GetProperty("name").GetString(), file.GetProperty("named").GetString());
        }

        var made = await Listed(trained);
        Assert.That(made, Is.EqualTo((made.Item1, "made")));
        Assert.That(await Listed(upload), Is.EqualTo(("x", "made")), "an upload's made name is its folder's");

        var answer = (await NameV2(upload, "  Synion full 154  ")).GetProperty("answer");
        Assert.That((answer.GetProperty("model").GetString(), answer.GetProperty("name").GetString(), answer.GetProperty("named").GetString()), Is.EqualTo((upload, "Synion full 154", "own")));
        Assert.That(await Listed(upload), Is.EqualTo(("Synion full 154", "own")));
        await NameV2(trained, "Blog epoch 1");
        Assert.That(await Listed(trained), Is.EqualTo(("Blog epoch 1", "own")));
        Assert.That(await FileName("peft/adapter_model.safetensors"), Is.EqualTo(("Blog epoch 1", "own")), "each file of the folder shows its model's name");

        await Ok(Send(_agent, _account, "name-model", new { Order = order, Path = "peft/adapter_config.json", Name = "Named by path" }));
        Assert.That(await Listed(trained), Is.EqualTo(("Named by path", "own")), "1.0 names the folder of its path");
        Assert.That(await FileName("peft/adapter_config.json"), Is.EqualTo(("Named by path", "own")));
        await NameV2(trained, null);
        Assert.That(await Listed(trained), Is.EqualTo(made), "given back, the name made for it");
        Assert.That(await FileName("peft/adapter_config.json"), Is.EqualTo(((string?)made.Item1, (string?)"made")));
        Assert.That((await Refused(Send2("models/team/none/", "x"))).Message, Does.StartWith("Model:"));
        Assert.That((await Refused(Send2(upload, new string('a', 81)))).Message, Does.StartWith("Name:"));
        Assert.That(_factory.Market.SentOf("set-job-output-name"), Is.Empty, "names are the account's now, not the market's");

        var catalogue = (await Testbed.Json(await _agent.GetAsync($"{Surface(_account)}/commands"))).GetProperty("commands").EnumerateArray()
            .Where(c => c.GetProperty("schema").GetString() == "name-model").ToDictionary(c => c.GetProperty("version").GetString()!, c => c.GetProperty("description").GetString()!);
        Assert.That(catalogue.Keys, Is.EquivalentTo(new[] { "1.0", "2.0" }), "the catalogue lists both versions");
        Assert.That(catalogue["1.0"], Does.Contain("Order").And.Contain("stays for clients that name by Order and Path"));
        Assert.That(catalogue["2.0"], Does.Contain("by its prefix as get-models lists it"));
    }

    [Test]
    public async Task A_name_given_before_names_moved_to_the_model_shows_on_its_folder_until_one_is_given_again()
    {
        var order = OutputOf(_account, DateTime.UtcNow.AddHours(-1), names: [new OutputName("peft/adapter_model.safetensors", "Old name")], files: [("peft/adapter_config.json", "{}"), ("peft/adapter_model.safetensors", "w")]);
        var model = (await ModelsOf()).Single(m => Prefix(m) == $"orders/{order}/peft/");
        Assert.That((model.GetProperty("name").GetString(), model.GetProperty("named").GetString()), Is.EqualTo(("Old name", "own")));
        var file = (await Query(_agent, _account, "get-storage?files_named=adapter_config.json")).GetProperty("outputs").EnumerateArray().Single(o => o.GetProperty("order").GetString() == order).GetProperty("files")[0];
        Assert.That((file.GetProperty("name").GetString(), file.GetProperty("named").GetString()), Is.EqualTo(("Old name", "own")), "the folder's name, from the file it was given to");
        await _agent.PostAsync($"{Surface(_account)}/commands", Testbed.Envelope("name-model", "name-model", new { Model = $"orders/{order}/peft/" }, "name-model/2.0"));
        Assert.That((await ModelsOf()).Single(m => Prefix(m) == $"orders/{order}/peft/").GetProperty("named").GetString(), Is.EqualTo("made"), "given back, it stands over the old one");
    }
}
