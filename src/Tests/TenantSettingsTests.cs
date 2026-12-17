using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Windlet.Tests;

/// <summary>
/// An account's own settings on its own lane (Windlet.Ui#47 decision 9): its agent reads every setting with its values and default,
/// sets one, and reads it back. Automatic node upgrades (Windlet.Ui#34) are the first.
/// </summary>
[TestFixture]
public class TenantSettingsTests
{
    private const string Upgrades = "node.upgrades";
    private WindletServerFactory _factory = null!;
    private string _person = null!;

    [SetUp]
    public void SetUp()
    {
        _person = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private async Task<HttpClient> Agent(string? person = null) => _factory.WithKey(await Testbed.KeyFor(_factory, person ?? _person));

    private Task<HttpResponseMessage> Set(HttpClient client, object value, string name = Upgrades, string? tenant = null) =>
        client.PostAsync($"/api/best/tenants/{tenant ?? _person}/commands",
            Testbed.Envelope("set-setting", "SetSetting", new { TenantId = tenant ?? _person, Name = name, Value = value }));

    private async Task<JsonElement> Setting(HttpClient client, string? tenant = null)
    {
        var read = await client.GetAsync($"/api/best/tenants/{tenant ?? _person}/queries/get-settings");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("name").GetString() == Upgrades);
    }

    [Test]
    public async Task A_setting_never_set_holds_its_default_and_says_the_values_it_takes()
    {
        using var agent = await Agent();
        var upgrades = await Setting(agent);
        Assert.Multiple(() =>
        {
            Assert.That(upgrades.GetProperty("value").GetString(), Is.EqualTo("manual"));
            Assert.That(upgrades.GetProperty("default").GetString(), Is.EqualTo("manual"));
            Assert.That(upgrades.GetProperty("values").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "manual", "automatic" }));
            Assert.That(upgrades.GetProperty("is_default").GetBoolean(), Is.True);
            Assert.That(upgrades.GetProperty("set_by").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(upgrades.GetProperty("description").GetString(), Does.Contain("install.sh"));
        });
    }

    [Test]
    public async Task The_accounts_agent_opts_into_automatic_upgrades_and_reads_it_back_and_another_account_keeps_its_own()
    {
        using var agent = await Agent();
        var set = await Set(agent, "automatic");
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());

        var upgrades = await Setting(agent);
        Assert.Multiple(() =>
        {
            Assert.That(upgrades.GetProperty("value").GetString(), Is.EqualTo("automatic"));
            Assert.That(upgrades.GetProperty("is_default").GetBoolean(), Is.False);
            Assert.That(upgrades.GetProperty("set_by").GetString(), Is.EqualTo(_person));
            Assert.That(upgrades.GetProperty("set_at").ValueKind, Is.EqualTo(JsonValueKind.String));
        });

        var other = Guid.NewGuid().ToString();
        using var otherAgent = await Agent(other);
        Assert.That((await Setting(otherAgent, other)).GetProperty("value").GetString(), Is.EqualTo("manual"));

        var back = await Set(agent, "manual");
        Assert.That(back.StatusCode, Is.EqualTo(HttpStatusCode.Created), await back.Content.ReadAsStringAsync());
        Assert.That((await Setting(agent)).GetProperty("value").GetString(), Is.EqualTo("manual"));
    }

    [Test]
    public async Task Setting_the_default_is_answered_only_once_get_settings_reads_it_as_set()
    {
        using var agent = await Agent();
        _factory.Accounting.Applies = false;
        var held = await Set(agent, "manual");
        Assert.That(held.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), "the default is not the account's choice until the fact shows");

        _factory.Accounting.Deliver();
        var upgrades = await Setting(agent);
        Assert.That((upgrades.GetProperty("value").GetString(), upgrades.GetProperty("is_default").GetBoolean()), Is.EqualTo(("manual", false)));
    }

    [Test]
    public async Task A_value_the_setting_does_not_take_is_a_400_naming_Value_and_the_values_and_nothing_is_sent()
    {
        using var agent = await Agent();
        foreach (var value in new object[] { "auto", "Automatic", 1, true })
        {
            var refused = await Set(agent, value);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{value}");
            var body = await refused.Content.ReadAsStringAsync();
            Assert.That(body, Does.Contain("Value"), $"{value}");
        }
        var named = await Set(agent, "auto");
        Assert.That(await named.Content.ReadAsStringAsync(), Does.Contain("manual, automatic"));
        Assert.That(_factory.Accounting.Sent.Where(r => r.DataSchema!.ToString() == "set-setting/1.0"), Is.Empty);
        Assert.That((await Setting(agent)).GetProperty("is_default").GetBoolean(), Is.True);
    }

    [Test]
    public async Task Another_accounts_settings_are_neither_read_nor_set()
    {
        var other = Guid.NewGuid().ToString();
        using var otherAgent = await Agent(other);
        using var agent = await Agent();
        var read = await agent.GetAsync($"/api/best/tenants/{other}/queries/get-settings");
        Assert.That(read.StatusCode, Is.AnyOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound));
        var set = await Set(agent, "automatic", tenant: other);
        Assert.That(set.StatusCode, Is.AnyOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound));
        Assert.That((await Setting(otherAgent, other)).GetProperty("value").GetString(), Is.EqualTo("manual"));
    }

    private async Task<JsonElement> Named(HttpClient client, string name)
    {
        var read = await client.GetAsync($"/api/best/tenants/{_person}/queries/get-settings");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return (await Testbed.Json(read)).GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);
    }

    [Test]
    public async Task The_account_names_its_own_store_for_its_outputs_written_one_way_and_puts_the_platforms_back()
    {
        using var agent = await Agent();
        var before = await Named(agent, "storage.own_store");
        Assert.That((before.GetProperty("value").GetString(), before.GetProperty("is_default").GetBoolean()), Is.EqualTo(("windlet", true)));
        Assert.That(before.GetProperty("description").GetString(), Does.Contain("WINDLET_NODE_MEMBER_STORE_KEY_ID").And.Contain("azure-blob:").And.Contain("never sent to the platform"));

        var set = await Set(agent, " s3:https://S3.Example.com/team-models/runs/2026?region=eu-west-1 ", "storage.own_store");
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.Created), await set.Content.ReadAsStringAsync());
        var own = await Named(agent, "storage.own_store");
        Assert.That((own.GetProperty("value").GetString(), own.GetProperty("is_default").GetBoolean()),
            Is.EqualTo(("s3:https://s3.example.com/team-models/runs/2026?region=eu-west-1", false)), "written one way: the host in lower case, the region kept");

        var plain = await Set(agent, "s3:https://store.example.org/bucket-1", "storage.own_store");
        Assert.That(plain.StatusCode, Is.EqualTo(HttpStatusCode.Created), await plain.Content.ReadAsStringAsync());
        Assert.That((await Named(agent, "storage.own_store")).GetProperty("value").GetString(), Is.EqualTo("s3:https://store.example.org/bucket-1?region=us-east-1"), "no region: us-east-1");

        var azure = await Set(agent, "azure-blob:https://TeamAcct.blob.core.windows.net/runs/2026", "storage.own_store");
        Assert.That(azure.StatusCode, Is.EqualTo(HttpStatusCode.Created), await azure.Content.ReadAsStringAsync());
        Assert.That((await Named(agent, "storage.own_store")).GetProperty("value").GetString(), Is.EqualTo("azure-blob:https://teamacct.blob.core.windows.net/runs/2026"), "an Azure container, no region");

        var back = await Set(agent, "windlet", "storage.own_store");
        Assert.That(back.StatusCode, Is.EqualTo(HttpStatusCode.Created), await back.Content.ReadAsStringAsync());
        Assert.That((await Named(agent, "storage.own_store")).GetProperty("value").GetString(), Is.EqualTo("windlet"));
    }

    [Test]
    public async Task A_store_that_is_not_a_public_https_bucket_is_a_400_naming_Value_and_nothing_is_sent()
    {
        using var agent = await Agent();
        foreach (var value in new[]
                 {
                     "https://s3.example.com/bucket", "gcs:https://s3.example.com/bucket",
                     "s3:http://s3.example.com/bucket", "s3:https://localhost/bucket", "s3:https://10.0.0.5/bucket", "s3:https://[::1]/bucket", "s3:https://169.254.169.254/bucket", "s3:https://my_host.example/bucket", "s3:https://[2001:db8::1]/bucket", "s3:https://bücket.example/bucket", "s3:https://a..b/bucket",
                     "s3:https://user:secret@s3.example.com/bucket", "s3:https://s3.example.com/", "s3:https://s3.example.com/Bucket", "s3:https://s3.example.com/ab",
                     "s3:https://s3.example.com/bucket/../up", "s3:https://s3.example.com/bucket?region=EU", "s3:https://s3.example.com/bucket?key=1",
                     "s3:https://s3.example.com/bucket#x", "s3://bucket", $"s3:https://s3.example.com/bucket/{new string('a', 300)}", $"s3:https://s3.example.com/bucket/{string.Join('/', Enumerable.Repeat(new string('p', 60), 3))}/{new string('q', 27)}",
                     "azure-blob:https://team-acct.blob.core.windows.net/runs", "azure-blob:https://teamacct.blob.core.windows.net/", "azure-blob:https://teamacct.blob.core.windows.net/my.runs",
                     "azure-blob:https://teamacct.blob.core.windows.net/my--runs", "azure-blob:https://teamacct.blob.core.windows.net/runs?region=x", "azure-blob:https://127.0.0.1/teamacct/runs"
                 })
        {
            var refused = await Set(agent, value, "storage.own_store");
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), value);
            var body = await refused.Content.ReadAsStringAsync();
            Assert.That(body, Does.Contain("Value"), value);
            if (value.Length <= 256) Assert.That(body, Does.Contain("Windlet.Ui#288"), value);
        }
        Assert.That(_factory.Accounting.Sent.Where(r => r.DataSchema!.ToString() == "set-setting/1.0"), Is.Empty);
        Assert.That((await Named(agent, "storage.own_store")).GetProperty("value").GetString(), Is.EqualTo("windlet"));
    }

    [Test]
    public void A_store_puts_each_orders_output_under_its_prefix()
    {
        var (store, refusal) = Windlet.Services.Storage.OwnStore.Parse("s3:https://s3.example.com:9000/team/a/b?region=auto");
        Assert.That(refusal, Is.Null);
        Assert.That((store!.Kind, store.Endpoint, store.Bucket, store.Prefix, store.Region), Is.EqualTo(("s3", "https://s3.example.com:9000", "team", "a/b", "auto")));
        Assert.That(store.OutputKey("o-1", "output.tar"), Is.EqualTo("a/b/orders/o-1/output.tar"));
        Assert.That(Windlet.Services.Storage.OwnStore.Parse("s3:https://s3.example.com/team").Store!.OutputKey("o-1", "output.tar"), Is.EqualTo("orders/o-1/output.tar"));
        var azure = Windlet.Services.Storage.OwnStore.Parse("azure-blob:https://teamacct.blob.core.windows.net/runs/a").Store!;
        Assert.That((azure.Kind, azure.Bucket, azure.Prefix, azure.Url), Is.EqualTo(("azure-blob", "runs", "a", "azure-blob:https://teamacct.blob.core.windows.net/runs/a")));
        Assert.That(azure.OutputKey("o-1", "output.tar"), Is.EqualTo("a/orders/o-1/output.tar"));
        Assert.That(Windlet.Services.Storage.OwnStore.Parse("windlet"), Is.EqualTo(((Windlet.Services.Storage.OwnStore?)null, (string?)null)));
    }

    [Test]
    public void A_store_on_a_nodes_own_disk_names_the_node_and_an_absolute_directory_outside_the_systems()
    {
        var (local, refusal) = Windlet.Services.Storage.OwnStore.Parse(" local:cam-01:/srv/team ");
        Assert.That(refusal, Is.Null);
        Assert.That((local!.Kind, local.Node, local.Prefix, local.Url), Is.EqualTo(("local", "cam-01", "srv/team", "local:cam-01:/srv/team")));
        Assert.That((local.OutputKey("o-1", "output.tar"), local.LandedKey("o-1", "m.bin"), local.InputKey("data.tar")),
            Is.EqualTo(("srv/team/orders/o-1/output.tar", "srv/team/landed/o-1/m.bin", "srv/team/data.tar")));
        foreach (var (value, says) in new[]
        {
            ("local:Cam-01:/srv/team", "node's name"), ("local::/srv/team", "node's name"), ("local:cam-01", "node's name"),
            ("local:cam-01:srv/team", "absolute"), ("local:cam-01:/", "absolute"), ("local:cam-01:/srv/team/", "absolute"), ("local:cam-01:/srv/../etc", "never . or .."),
            ("local:cam-01:/srv//team", "absolute"), ("local:cam-01:/etc/team", "/etc is the system's own"), ("local:cam-01:/home/me/runs", "/home is the system's own"),
            ("local:cam-01:/var/lib/windlet-node-member", "/var is the system's own"), ("local:cam-01\n:/srv/team", "node's name"), ("local:cam-01:/srv\n/team", "absolute"),
        })
        {
            var (store, refused) = Windlet.Services.Storage.OwnStore.Parse(value);
            Assert.That(store, Is.Null, value);
            Assert.That(refused, Does.Contain(says).And.Contain("local:<node>:/<path>"), value);
        }
    }

    [Test]
    public void The_schemas_Name_takes_every_setting_of_the_catalogue_and_no_other()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Testbed.SchemasDir(), "set-setting", "1.0", "schema.json")))!;
        var names = schema["properties"]!["Name"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>());
        Assert.That(names, Is.EquivalentTo(Windlet.Services.Platform.TenantSettings.All.Select(d => d.Name)), "a new setting is an entry in TenantSettings.All and in this enum");
    }
}
