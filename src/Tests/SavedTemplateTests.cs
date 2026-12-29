using System.Net;
using System.Text.Json;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// An account's own training templates on the surface (windlet-io/Windlet.Ui#24): saved and removed by BEST commands, held to the
/// rules a catalogue template is held to, and listed by get-templates beside the platform's, marked as the account's own.
/// </summary>
public class SavedTemplateTests
{
    private const long GiB = 1L << 30;
    private WindletServerFactory _factory = null!;
    private string _person = null!;
    private HttpClient _agent = null!;

    [SetUp]
    public async Task Setup()
    {
        _person = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _person));
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private Dictionary<string, object?> Template(string name = "our-trainer") => new()
    {
        ["TenantId"] = _person,
        ["Name"] = name,
        ["Title"] = "Our trainer",
        ["Description"] = "Fine-tunes our model on the rows we export.",
        ["Image"] = $"{WindletServerFactory.RegistryHost}/{_person}/{name}@sha256:{new string('a', 64)}",
        ["Args"] = new[] { "--epochs", "3", "--data", "/input/data/train.jsonl" },
        ["DeadlineSeconds"] = 28800,
        ["DiskBytes"] = 20 * GiB,
        ["JobMemoryBytes"] = 24 * GiB,
        ["Contract"] = "1.0",
        ["Arguments"] = new object[]
        {
            new { Flag = "--epochs", Title = "Epochs", Description = "How many passes over the rows.", Type = "integer", Min = 1, Max = 10 },
            new { Flag = "--data", Title = "Training rows", Description = "The rows to train on.", Type = "input" }
        },
        ["Measures"] = new object[] { new { Name = "val_loss", Title = "Validation loss", Description = "The loss on the held-out rows.", Better = "lower" } },
        ["Resume"] = new[] { "--resume", "{dir}" },
        ["ResumeFile"] = "last.pt"
    };

    private Task<HttpResponseMessage> Save(Dictionary<string, object?> template, HttpClient? client = null, string? route = null) =>
        (client ?? _agent).PostAsync($"/api/best/tenants/{route ?? _person}/commands", Testbed.Envelope("save-template", "SaveTemplate", template));

    private Task<HttpResponseMessage> Remove(string name) =>
        _agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("remove-template", "RemoveTemplate", new { TenantId = _person, Name = name }));

    private async Task<List<JsonElement>> Templates()
    {
        var read = await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-templates");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return [.. (await Testbed.Json(read)).GetProperty("templates").EnumerateArray()];
    }

    private List<CloudEventData.CloudEventRequest> SentSaves() =>
        [.. _factory.Accounting.Sent.Where(c => c.DataSchema?.ToString().StartsWith("save-template/", StringComparison.Ordinal) == true)];

    private async Task<string> Refused(Dictionary<string, object?> template)
    {
        var sent = await Save(template);
        var body = await sent.Content.ReadAsStringAsync();
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body);
        return body;
    }

    [Test]
    public async Task A_saved_template_is_listed_as_the_accounts_own_in_the_catalogues_shape()
    {
        var sent = await Save(Template());
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());

        var templates = await Templates();
        var own = templates.Single(t => t.GetProperty("own").GetBoolean());
        Assert.Multiple(() =>
        {
            Assert.That(templates.Count(t => !t.GetProperty("own").GetBoolean()), Is.GreaterThan(0), "the platform's are listed still");
            Assert.That(own.GetProperty("name").GetString(), Is.EqualTo("our-trainer"));
            Assert.That(own.GetProperty("image").GetString(), Does.StartWith($"{WindletServerFactory.RegistryHost}/{_person}/our-trainer@sha256:"));
            Assert.That(own.GetProperty("deadline_seconds").GetInt32(), Is.EqualTo(28800));
            Assert.That(own.GetProperty("disk_bytes").GetInt64(), Is.EqualTo(20 * GiB));
            Assert.That(own.GetProperty("job_memory_bytes").GetInt64(), Is.EqualTo(24 * GiB));
            Assert.That(own.GetProperty("contract").GetString(), Is.EqualTo("1.0"));
            Assert.That(own.GetProperty("resume").EnumerateArray().Select(r => r.GetString()), Is.EqualTo(new[] { "--resume", "{dir}" }));
            Assert.That(own.GetProperty("resume_file").GetString(), Is.EqualTo("last.pt"));
            var epochs = own.GetProperty("arguments").EnumerateArray().First();
            Assert.That((epochs.GetProperty("flag").GetString(), epochs.GetProperty("default").GetString(), epochs.GetProperty("max").GetDouble()), Is.EqualTo(("--epochs", "3", 10d)));
            Assert.That(own.GetProperty("measures").EnumerateArray().Single().GetProperty("better").GetString(), Is.EqualTo("lower"));
        });
        var sentOn = (System.Text.Json.Nodes.JsonObject)SentSaves().Last().Data;
        Assert.That(sentOn.Select(p => p.Key), Is.SupersetOf(new[] { "TenantId", "Name", "Template" }).And.None.EqualTo("Image"), "the component takes the template as one JSON object");
        Assert.That(sentOn["Template"]!.GetValue<string>(), Does.Contain("\"job_memory_bytes\":25769803776").And.Contain("\"resume_file\":\"last.pt\""));
    }

    [Test]
    public async Task Saving_a_name_again_replaces_it_and_removing_it_takes_it_off()
    {
        await Save(Template());
        var changed = Template();
        changed["Title"] = "Our trainer, second";
        Assert.That((await Save(changed)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await Templates()).Single(t => t.GetProperty("own").GetBoolean()).GetProperty("title").GetString(), Is.EqualTo("Our trainer, second"));

        Assert.That((await Remove("our-trainer")).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await Templates()).Any(t => t.GetProperty("own").GetBoolean()), Is.False);
        Assert.That((await Remove("our-trainer")).StatusCode, Is.EqualTo(HttpStatusCode.Created), "one it does not hold is answered the same");
    }

    [Test]
    public async Task Another_account_does_not_read_it()
    {
        await Save(Template());
        var other = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, other));
        var read = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{other}/queries/get-templates"));
        Assert.That(read.GetProperty("templates").EnumerateArray().Any(t => t.GetProperty("own").GetBoolean()), Is.False);
    }

    [Test]
    public async Task A_template_an_order_could_not_take_is_refused_naming_the_fix()
    {
        var catalogued = (await Templates()).First().GetProperty("name").GetString()!;
        var taken = Template(catalogued);
        var elsewhere = Template();
        elsewhere["Image"] = $"{WindletServerFactory.RegistryHost}/{Guid.NewGuid()}/trainer:1";
        var playground = Template();
        playground["Image"] = $"{WindletServerFactory.RegistryHost}/playground/fine-tune:1";
        var local = Template();
        local["Image"] = "localhost:5000/trainer:1";
        var noDefault = Template();
        noDefault["Args"] = new[] { "--epochs", "3" };
        var outside = Template();
        outside["Args"] = new[] { "--epochs", "30", "--data", "/input/data/train.jsonl" };
        var halfResume = Template();
        halfResume.Remove("ResumeFile");
        var noContract = Template();
        noContract["Contract"] = "9.9";

        Assert.Multiple(async () =>
        {
            Assert.That(await Refused(taken), Does.Contain("Name").And.Contain("platform's"));
            Assert.That(await Refused(elsewhere), Does.Contain("Image").And.Contain(_person).And.Contain("get-registry"));
            Assert.That(await Refused(playground), Does.Contain("Image").And.Contain("get-templates"));
            Assert.That(await Refused(local), Does.Contain("Image").And.Contain("public"));
            Assert.That(await Refused(noDefault), Does.Contain("--data").And.Contain("args"));
            Assert.That(await Refused(outside), Does.Contain("--epochs").And.Contain("outside"));
            Assert.That(await Refused(halfResume), Does.Contain("resume_file"));
            Assert.That(await Refused(noContract), Does.Contain("contract").And.Contain("1.0"));
        });
        Assert.That(SentSaves(), Is.Empty, "nothing refused reaches the component");
    }

    [Test]
    public async Task Whole_numbers_with_a_fraction_of_zero_and_a_title_of_wide_characters_are_taken()
    {
        var template = Template();
        template["Title"] = string.Concat(Enumerable.Repeat("\U0001F1EE\U0001F1F9", 41));
        var sent = await _agent.PostAsync($"/api/best/tenants/{_person}/commands", new StringContent(
            Testbed.Envelope("save-template", "SaveTemplate", template).ReadAsStringAsync().Result.Replace("\"DeadlineSeconds\":28800", "\"DeadlineSeconds\":28800.0"), System.Text.Encoding.UTF8, "application/cloudevents+json"));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That((await Templates()).Single(t => t.GetProperty("own").GetBoolean()).GetProperty("deadline_seconds").GetInt32(), Is.EqualTo(28800));
    }

    [Test]
    public async Task A_second_template_on_one_repository_and_a_resume_past_what_run_job_takes_are_refused()
    {
        Assert.That((await Save(Template())).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var second = Template("our-other-trainer");
        second["Image"] = $"{WindletServerFactory.RegistryHost}/{_person}/our-trainer:2";
        Assert.That(await Refused(second), Does.Contain("Image").And.Contain("our-trainer").And.Contain("argument"));
        var lora = Template("lora");
        lora["Image"] = "ghcr.io/acme/train:lora";
        var dpo = Template("dpo");
        dpo["Image"] = "ghcr.io/acme/train:dpo";
        var again = Template("lora-again");
        again["Image"] = "ghcr.io/acme/train:lora";
        Assert.That((await Save(lora)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await Save(dpo)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "two tags of a public image are told apart exactly");
        Assert.That(await Refused(again), Does.Contain("Image").And.Contain("lora"));

        var long_ = Template();
        long_["Args"] = new[] { "--epochs", "3", "--data", "/input/data/train.jsonl" }.Concat(Enumerable.Range(0, 59).Select(i => $"x{i}")).ToArray();
        Assert.That(await Refused(long_), Does.Contain("Resume").And.Contain("64"));
    }

    [Test]
    public async Task An_account_keeps_at_most_what_the_platform_setting_says()
    {
        _factory.Accounting.HoldPlatformSetting(PlatformSettings.JobsMaxTemplates, "2");
        Assert.That((await Save(Template("one"))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That((await Save(Template("two"))).StatusCode, Is.EqualTo(HttpStatusCode.Created));

        Assert.That(await Refused(Template("three")), Does.Contain("Name").And.Contain(PlatformSettings.JobsMaxTemplates).And.Contain("remove-template"));
        Assert.That((await Save(Template("two"))).StatusCode, Is.EqualTo(HttpStatusCode.Created), "saving over a name it holds still goes through");
    }

    [Test]
    public void A_run_is_matched_to_the_accounts_template_by_its_image_or_its_repository()
    {
        var template = new OrderTemplate("our-trainer", "Our trainer", "Trains.", "ghcr.io/acme/train@sha256:" + new string('a', 64), ["--epochs", "3"], 60);
        Assert.Multiple(() =>
        {
            var settings = new Windlet.Contracts.Model.AppSettings();
            settings.Registry.Host = WindletServerFactory.RegistryHost;
            settings.Registry.SigningKeyFile = "a-key-file";
            var mine = template with { Name = "mine", Image = $"{WindletServerFactory.RegistryHost}/{_person}/trainer@sha256:{new string('a', 64)}" };
            OrderTemplate[] own = [template, mine];
            Assert.That(SavedTemplates.Ran(own, template.Image, _person, settings)?.Name, Is.EqualTo("our-trainer"));
            Assert.That(SavedTemplates.Ran(own, "ghcr.io/acme/train:2", _person, settings), Is.Null, "another tag of a public image is anyone's");
            Assert.That(SavedTemplates.Ran(own, $"{WindletServerFactory.RegistryHost}/{_person}/trainer:2", _person, settings)?.Name, Is.EqualTo("mine"), "a later build of the account's own repository");
            Assert.That(SavedTemplates.Ran(own, $"{WindletServerFactory.RegistryHost}/{_person}/other:2", _person, settings), Is.Null);
            Assert.That(SavedTemplates.Ran(own, null, _person, settings), Is.Null);
        });
    }

    [Test]
    public async Task The_recipe_walks_an_agent_through_saving_one()
    {
        var read = await _agent.GetAsync($"/api/best/tenants/{_person}/workflows/io.windlet.workflows.save-your-own-template");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        Assert.That(await read.Content.ReadAsStringAsync(), Does.Contain("get-contract").And.Contain("save-template").And.Contain("remove-template"));
    }
}
