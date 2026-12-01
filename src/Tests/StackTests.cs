using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

namespace Windlet.Tests;

/// <summary>
/// The platform's stacks (spec#154): ready images with an open model baked in, listed to a signed-in account alone, run by the
/// exact reference the catalogue pins, pulled only by the node an order of one is placed on, and pushed only by an
/// administrator's agent key. No account, signed in or not, is ever granted the stacks namespace.
/// </summary>
[TestFixture]
public class StackTests
{
    private const string TokenPath = "/api/best/auth/registry-token";
    private const string Digest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private static readonly string Image = $"{WindletServerFactory.RegistryHost}/stacks/qwen2.5-coder-7b@{Digest}";
    private const string RuntimeDigest = "sha256:2222222222222222222222222222222222222222222222222222222222222222";
    private static readonly string RuntimeFrom = $"ghcr.io/ggml-org/llama.cpp:server-cuda@{RuntimeDigest}";
    private static readonly string RuntimeImage = $"{WindletServerFactory.RegistryHost}/stacks/llama.cpp-server-cuda@{RuntimeDigest}";
    private WindletServerFactory _factory = null!;
    private HttpClient _http = null!;
    private const string TemplateImage = "ghcr.io/example/train@sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private string _stacksFile = null!;
    private static readonly string ServerImage = $"{WindletServerFactory.RegistryHost}/playground/gpt-serve@sha256:3333333333333333333333333333333333333333333333333333333333333333";

    [SetUp]
    public void SetUp()
    {
        _stacksFile = Path.Combine(Path.GetTempPath(), $"windlet-stacks-{Guid.NewGuid():N}.json");
        File.WriteAllText(_stacksFile, JsonSerializer.Serialize(new
        {
            stacks = new[]
            {
                new
                {
                    name = "qwen2.5-coder-7b",
                    description = "Writes and fixes code.",
                    image = Image,
                    model = new { name = "Qwen2.5-Coder-7B-Instruct", licence = "Apache-2.0", source = "https://huggingface.co/Qwen", quantisation = "Q4_K_M" },
                    memory_bytes = 8L * 1024 * 1024 * 1024,
                    usage = new { args = "One prompt per argument.", output = "One JSON line per answer.", example_args = new[] { "Write a test." } },
                    measured = "Loads in 9 s; 120 tokens per second on small."
                }
            },
            runtimes = new[]
            {
                new { name = "llama.cpp-server-cuda", description = "llama.cpp built with CUDA, for GGUF models.", from = RuntimeFrom, image = RuntimeImage }
            },
            templates = new[]
            {
                new
                {
                    name = "train",
                    title = "Train from scratch",
                    description = "Trains a small model on a text.",
                    image = TemplateImage,
                    args = new[] { "--data", "/input/examples/text.txt", "--output-dir", "/output", "--max-steps", "5000" },
                    deadline_seconds = 3600,
                    disk_bytes = 2L * 1024 * 1024 * 1024,
                    contract = "1.0",
                    resume = new[] { "--resume-from", "{dir}/checkpoint.pt" },
                    resume_file = "checkpoint.pt",
                    measures = new object[]
                    {
                        new { name = "val_loss", title = "Error on the held-back text", description = "How far it is from text it never trains on.", better = "lower" },
                        new { name = "lr", title = "Learning rate", description = "A setting." }
                    },
                    arguments = new object[]
                    {
                        new { flag = "--max-steps", title = "Training steps", description = "How long it trains.", type = "integer", min = 100, max = 20000 },
                        new { flag = "--data", title = "Training text", description = "The text it learns from.", type = "input", example = new { title = "A text", url = "https://example.org/v1/text.txt", bytes = 1024, sha256 = new string('a', 64) } }
                    }
                }
            },
            servers = new[]
            {
                new
                {
                    name = "couch-gpt",
                    title = "Talk to a small GPT",
                    description = "Loads a couch checkpoint and answers chat completions.",
                    image = ServerImage,
                    loads = "checkpoint.pt",
                    args = new[] { "--checkpoint", "{file}", "--port", "8000" },
                    port = 8000,
                    deadline_seconds = 1800,
                    disk_bytes = 10L * 1024 * 1024 * 1024,
                    contract = "1.0"
                }
            }
        }));
        _factory = new WindletServerFactory();
        _factory.Settings["StacksPath"] = _stacksFile;
        _http = _factory.CreateClient();
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _factory.Dispose();
        File.Delete(_stacksFile);
    }

    private Task<HttpResponseMessage> Login(string user, string password, params string[] scopes)
    {
        var query = string.Join("&", new[] { $"service={WindletServerFactory.RegistryHost}" }.Concat(scopes.Select(s => "scope=" + Uri.EscapeDataString(s))));
        var request = new HttpRequestMessage(HttpMethod.Get, $"{TokenPath}?{query}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        return _http.SendAsync(request);
    }

    private static async Task<JsonWebToken> Verified(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        Assert.That(response.Headers.CacheControl!.NoStore, Is.True);
        var raw = (await Testbed.Json(response)).GetProperty("token").GetString()!;
        var publicKey = new ECDsaSecurityKey(ECDsa.Create(WindletServerFactory.RegistryKey.ExportParameters(false)));
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(raw, new TokenValidationParameters
        {
            ValidIssuer = "windlet.io",
            ValidAudience = WindletServerFactory.RegistryHost,
            IssuerSigningKey = publicKey,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256]
        });
        Assert.That(result.IsValid, Is.True, result.Exception?.Message);
        return (JsonWebToken)result.SecurityToken;
    }

    private static (string Name, string[] Actions)[] Access(JsonWebToken token) =>
        JsonDocument.Parse(Base64UrlEncoder.Decode(token.EncodedPayload)).RootElement.GetProperty("access").EnumerateArray()
            .Select(a => (a.GetProperty("name").GetString()!, a.GetProperty("actions").EnumerateArray().Select(x => x.GetString()!).ToArray()))
            .ToArray();

    private static Task<HttpResponseMessage> RunJob(HttpClient agent, string tenant, string image, string? order = null) =>
        agent.PostAsync($"/api/best/tenants/{tenant}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = order ?? Guid.NewGuid().ToString(), TenantId = tenant, Model = Testbed.OwnModel, Image = image, Args = new[] { "Write a test." } }));

    [Test]
    public async Task A_signed_in_account_reads_a_stack_as_a_template_with_the_device_memory_it_needs()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var template = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-templates"))).GetProperty("templates").EnumerateArray().Single(t => t.GetProperty("image").GetString() == Image);

        Assert.That((template.GetProperty("title").GetString(), template.GetProperty("image").GetString(), template.GetProperty("memory_bytes").GetInt64()),
            Is.EqualTo(("Qwen2.5-Coder-7B-Instruct", Image, 8L * 1024 * 1024 * 1024)), "the stack's device memory, to pick an own card by (spec#373)");
        Assert.That(template.TryGetProperty("size", out _), Is.False);
        Assert.That(template.GetProperty("args").EnumerateArray().Single().GetString(), Is.EqualTo("Write a test."));
        Assert.That((await _http.GetAsync("/api/best/public/queries/get-templates")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK), "not on the public surface");
    }

    [Test]
    public void The_catalogue_beside_the_host_holds_templates_an_order_can_take_as_they_are()
    {
        var templates = StackCatalogue.Load(Testbed.StacksPath()).Templates;

        Assert.That(templates.Select(t => t.Name), Is.EqualTo(new[] { "hello", "device-check", "couch", "planted-bugs", "fine-tune" }));
        Assert.That(templates.All(t => t.Title.Length > 0 && t.Description.Length > 0 && t.Image.Length > 0 && t.Args.Length > 0 && t.DeadlineSeconds is > 0 and <= 604800), Is.True);
        Assert.That(templates.Select(t => t.Fault()).Where(f => f is not null), Is.Empty);
        Assert.That(templates.Where(t => (t.Arguments ?? []).Any(a => a.Type == "input") && t.DiskBytes is null).Select(t => t.Name), Is.Empty,
            "a template that reads a file names the disk its run needs, so it never takes the platform's default for an own card");
    }

    [Test]
    public async Task A_server_is_served_beside_the_templates_with_what_an_order_of_it_takes()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var server = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-templates"))).GetProperty("servers").EnumerateArray().Single();

        Assert.That(server.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "name", "title", "description", "image", "loads", "args", "port", "deadline_seconds", "disk_bytes", "contract" }));
        Assert.That((server.GetProperty("name").GetString(), server.GetProperty("image").GetString(), server.GetProperty("loads").GetString()), Is.EqualTo(("couch-gpt", ServerImage, "checkpoint.pt")));
        Assert.That(server.GetProperty("args").EnumerateArray().Select(a => a.GetString()), Is.EqualTo(new[] { "--checkpoint", "{file}", "--port", "8000" }));
        Assert.That((server.GetProperty("port").GetInt32(), server.GetProperty("deadline_seconds").GetInt32(), server.GetProperty("disk_bytes").GetInt64()), Is.EqualTo((8000, 1800, 10L * 1024 * 1024 * 1024)));
    }

    [Test]
    public async Task A_server_is_ordered_as_it_is_served_by_the_accounts_own_card_with_the_file_it_loads()
    {
        const string card = "NVIDIA H100 80GB HBM3";
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        var (nodeKey, node, _) = await Testbed.NodeKeyFor(_factory, person, "own-h100");
        using (var peer = _factory.WithKey(nodeKey))
        {
            var read = await peer.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("report-readings", "ReportReadings", new
            {
                TenantId = person, Node = node, Driver = "580.95", Contract = 2, HostMemoryBytes = 200L * 1024 * 1024 * 1024, FreeDiskBytes = 400L * 1024 * 1024 * 1024, JobPort = true,
                Devices = new[] { new { id = "GPU-own-0", vendor = "nvidia", name = card, memory = new { total_bytes = 80L << 30, free_bytes = 80L << 30 }, compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" } } }
            }));
            Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.Created), await read.Content.ReadAsStringAsync());
        }
        _factory.Market.Up(person, node);
        _factory.Accounting.Seed(person, "models/checkpoint.pt", 50L * 1024 * 1024);
        var server = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-templates"))).GetProperty("servers").EnumerateArray().Single();
        var args = server.GetProperty("args").EnumerateArray().Select(a => a.GetString()!.Replace("{file}", "/input/models/checkpoint.pt")).ToArray();

        var order = Guid.NewGuid().ToString();
        var sent = await agent.PostAsync($"/api/best/tenants/{person}/commands", Testbed.Envelope("run-job", "RunJob", new
        {
            CorrelationId = order, Model = card, Image = server.GetProperty("image").GetString(), Args = args, Port = server.GetProperty("port").GetInt32(),
            DiskBytes = server.GetProperty("disk_bytes").GetInt64(), DeadlineSeconds = server.GetProperty("deadline_seconds").GetInt32(), Inputs = new[] { "models/checkpoint.pt" }
        }));

        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        Assert.That(_factory.Market.Order(order)!.Port, Is.EqualTo(8000));
    }

    [Test]
    public async Task The_host_serves_the_servers_of_the_catalogue_beside_it()
    {
        using var factory = new WindletServerFactory();
        var person = Guid.NewGuid().ToString();
        using var agent = factory.WithKey(await Testbed.KeyFor(factory, person));
        var served = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-templates"))).GetProperty("servers");
        Assert.That(served.GetArrayLength(), Is.EqualTo(StackCatalogue.Load(Testbed.StacksPath()).Servers.Count));
    }

    [Test]
    public void The_catalogue_beside_the_host_holds_servers_an_order_can_take_as_they_are()
    {
        var servers = StackCatalogue.Load(Testbed.StacksPath()).Servers;
        Assert.That(servers.Select(s => s.Fault()).Where(f => f is not null), Is.Empty);
        Assert.That(servers.Select(s => s.Name).Distinct().Count(), Is.EqualTo(servers.Count));
    }

    [Test]
    public void The_catalogue_beside_the_host_holds_a_server_for_what_a_fine_tune_leaves_in_its_output()
    {
        var servers = StackCatalogue.Load(Testbed.StacksPath()).Servers;
        var adapters = servers.Where(s => s.Loads == "adapter.json").ToList();
        Assert.That(adapters, Has.Count.EqualTo(1), "spec#340: what Windlet.Training's fine-tune and planted-bugs write beside adapter.pt");
        Assert.That(adapters[0].Args, Is.EqualTo(new[] { "--adapter", "{file}" }));
    }

    private static ServerTemplate Server() =>
        new("couch-gpt", "Talk", "Serves.", ServerImage, "checkpoint.pt", ["--checkpoint", "{file}"], 8000, 1800, 1L << 30, TemplateContract.Latest);

    [Test]
    public void A_server_pinned_by_digest_with_its_file_once_in_args_is_sound()
    {
        Assert.That(Server().Fault(), Is.Null);
        Assert.That((Server() with { Args = ["--checkpoint={file}"] }).Fault(), Is.Null, "the file may sit inside an argument");
    }

    [TestCase("not pinned by its digest", "image")]
    [TestCase("exactly once", "args-none")]
    [TestCase("exactly once", "args-twice")]
    [TestCase("exactly once", "args-twice-in-one")]
    [TestCase("which run-job's Port takes", "port-low")]
    [TestCase("which run-job's Port takes", "port-high")]
    [TestCase("deadline_seconds", "deadline")]
    [TestCase("deadline_seconds", "deadline-long")]
    [TestCase("disk_bytes", "disk")]
    [TestCase("no one file", "loads-path")]
    [TestCase("no one file", "loads-empty")]
    [TestCase("lowercase letters", "name")]
    [TestCase("no title or description", "title")]
    public void A_server_that_an_order_could_not_take_as_it_is_is_named_with_its_fault(string fault, string what)
    {
        var server = what switch
        {
            "image" => Server() with { Image = "ghcr.io/example/serve:latest" },
            "args-none" => Server() with { Args = ["--checkpoint", "/input/checkpoint.pt"] },
            "args-twice" => Server() with { Args = ["{file}", "{file}"] },
            "args-twice-in-one" => Server() with { Args = ["{file},{file}"] },
            "port-low" => Server() with { Port = 80 },
            "port-high" => Server() with { Port = 65536 },
            "deadline" => Server() with { DeadlineSeconds = 0 },
            "deadline-long" => Server() with { DeadlineSeconds = 604801 },
            "disk" => Server() with { DiskBytes = 0 },
            "loads-path" => Server() with { Loads = "models/checkpoint.pt" },
            "loads-empty" => Server() with { Loads = "" },
            "name" => Server() with { Name = "Couch GPT" },
            "title" => Server() with { Title = "" },
            _ => throw new ArgumentOutOfRangeException(nameof(what))
        };
        Assert.That(server.Fault(), Does.Contain(fault));
    }

    [Test]
    public async Task A_templates_arguments_are_read_with_their_default_from_its_args_and_their_range()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var template = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-templates"))).GetProperty("templates").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "train");
        var arguments = template.GetProperty("arguments").EnumerateArray().ToArray();

        Assert.That(arguments.Select(a => (a.GetProperty("flag").GetString(), a.GetProperty("type").GetString(), a.GetProperty("default").GetString())),
            Is.EqualTo(new[] { ("--max-steps", "integer", "5000"), ("--data", "input", "/input/examples/text.txt") }));
        Assert.That((arguments[0].GetProperty("min").GetDouble(), arguments[0].GetProperty("max").GetDouble()), Is.EqualTo((100d, 20000d)));
        Assert.That(arguments[1].GetProperty("min").ValueKind, Is.EqualTo(JsonValueKind.Null));
        var example = arguments[1].GetProperty("example");
        Assert.That((example.GetProperty("title").GetString(), example.GetProperty("url").GetString(), example.GetProperty("bytes").GetInt64(), example.GetProperty("sha256").GetString()),
            Is.EqualTo(("A text", "https://example.org/v1/text.txt", 1024L, new string('a', 64))));
        Assert.That(arguments[0].GetProperty("example").ValueKind, Is.EqualTo(JsonValueKind.Null), "an argument with no example says so");
        var stack = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-templates"))).GetProperty("templates").EnumerateArray().Single(t => t.GetProperty("image").GetString() == Image);
        Assert.That(stack.GetProperty("arguments").GetArrayLength(), Is.Zero, "a stack's template has none to change");
        Assert.That(template.GetProperty("disk_bytes").GetInt64(), Is.EqualTo(2L * 1024 * 1024 * 1024), "the disk its run needs, run-job's DiskBytes");
        Assert.That(stack.GetProperty("disk_bytes").ValueKind, Is.EqualTo(JsonValueKind.Null), "a stack names none");
    }

    [Test]
    public async Task A_templates_measures_are_served_with_their_title_sentence_and_which_way_is_better()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var templates = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-templates"))).GetProperty("templates").EnumerateArray().ToArray();
        var measures = templates.Single(t => t.GetProperty("name").GetString() == "train").GetProperty("measures").EnumerateArray().ToArray();

        Assert.That(measures.Select(m => (m.GetProperty("name").GetString(), m.GetProperty("title").GetString(), m.GetProperty("description").GetString(), m.GetProperty("better").GetString())),
            Is.EqualTo(new[] { ("val_loss", "Error on the held-back text", "How far it is from text it never trains on.", "lower"), ("lr", "Learning rate", "A setting.", (string?)null) }), "a setting says no way is better");
        Assert.That(templates.Single(t => t.GetProperty("image").GetString() == Image).GetProperty("measures").GetArrayLength(), Is.Zero, "a stack's template prints none");
    }

    [TestCase("Val", "Title", "Explained.", null, "not a name a training line may hold")]
    [TestCase("loss", "", "Explained.", null, "no title or description")]
    [TestCase("loss", "Title", "Explained.", "up", "not one of higher, lower")]
    public void A_template_whose_measure_cannot_be_read_names_the_fault(string name, string title, string description, string? better, string fault)
    {
        Assert.That((Train() with { Measures = [new(name, title, description, better)] }).Fault(), Does.Contain(fault));
    }

    [Test]
    public void A_template_explains_a_measure_once_and_the_training_templates_explain_what_they_print()
    {
        Assert.That((Train() with { Measures = [new("loss", "Loss", "Explained.", "lower"), new("loss", "Loss", "Again.")] }).Fault(), Does.Contain("explained more than once"));
        var shipped = StackCatalogue.Load(Testbed.StacksPath()).Templates.ToDictionary(t => t.Name, t => (t.Measures ?? []).Select(m => (m.Name, m.Better)).ToArray());
        Assert.That(shipped["fine-tune"], Is.EqualTo(new[] { ("val_exact", "higher"), ("loss", "lower"), ("val_loss", "lower"), ("lr", (string?)null) }), "what Windlet.Training's fine_tune/train.py prints");
        Assert.That(shipped["couch"].Select(m => m.Name), Is.EqualTo(new[] { "loss", "val_loss", "lr" }), "what train.py prints as numbers; its sample is text");
        Assert.That(shipped["planted-bugs"].Select(m => m.Name), Is.EqualTo(new[] { "val_found", "val_false_alarm", "val_pair_ranked", "val_auc", "loss", "val_loss", "lr" }), "what planted_bugs/train.py prints");
    }

    private static OrderTemplate Train(params TemplateArgument[] arguments) =>
        new("train", "Train", "Trains.", TemplateImage, ["--data", "/input/text.txt", "--max-steps", "5000", "--lr", "0.001", "--name", "run"], 3600, arguments, Contract: TemplateContract.Latest);

    [Test]
    public void A_template_whose_arguments_match_its_args_is_sound()
    {
        Assert.That(Train(
            new("--max-steps", "Steps", "How long.", "integer", 100, 20000),
            new("--lr", "Learning rate", "How fast.", "number", 0.0001, 0.01),
            new("--name", "Name", "What it is called.", "text"),
            new("--data", "Text", "What it learns.", "input")).Fault(), Is.Null);
        Assert.That(Train().Fault(), Is.Null, "a template need explain none");
        Assert.That((Train() with { DiskBytes = 2L * 1024 * 1024 * 1024 }).Fault(), Is.Null, "a template may name the disk its run needs");
        Assert.That(new OrderTemplate("t", "T", "D.", TemplateImage, ["--data", "/input/" + new string('a', 257)], 60, [new("--data", "Text", "What.", "input")]).Fault(), Does.Contain("not a key"), "a key is at most 256 bytes, as run-job's Inputs takes it");
        Assert.That(new OrderTemplate("t", "T", "D.", TemplateImage, ["--data", "/input/data/text-1_a.txt"], 60, [new("--data", "Text", "What.", "input")], Contract: TemplateContract.Latest).Fault(), Is.Null);
        Assert.That(new OrderTemplate("t", "T", "D.", TemplateImage, ["--seed", "-1", "--shift", "-0.5"], 60,
            [new("--seed", "Seed", "Which run.", "integer", -1, 100), new("--shift", "Shift", "How far.", "number", -1, 1)], Contract: TemplateContract.Latest).Fault(), Is.Null, "a negative number is a value, not a flag");
    }

    [TestCase("--steps", "integer", 100d, 20000d, "not in args")]
    [TestCase("max-steps", "integer", 100d, 20000d, "not a flag")]
    [TestCase("--max-steps", "count", 100d, 20000d, "has type count")]
    [TestCase("--max-steps", "integer", 6000d, 20000d, "outside")]
    [TestCase("--max-steps", "integer", null, 20000d, "needs a min")]
    [TestCase("--max-steps", "integer", 20000d, 100d, "needs a min")]
    [TestCase("--max-steps", "integer", 0.5d, 20000d, "not whole")]
    [TestCase("--lr", "integer", 0d, 1d, "not whole")]
    [TestCase("--name", "number", 0d, 1d, "not a number")]
    [TestCase("--name", "text", 0d, 1d, "takes no range")]
    [TestCase("--name", "input", null, null, "not a key under /input/")]
    [TestCase("--lr", "number", 0d, double.PositiveInfinity, "needs a min")]
    public void A_template_whose_argument_does_not_match_its_args_names_the_fault(string flag, string type, double? min, double? max, string fault)
    {
        Assert.That(Train(new TemplateArgument(flag, "Title", "Explained.", type, min, max)).Fault(), Does.Contain(fault));
    }

    [Test]
    public void A_choice_takes_one_of_its_listed_values_and_its_default_is_one_of_them()
    {
        Assert.That(Train(new TemplateArgument("--name", "Name", "Which.", "choice", Choices: ["run", "walk"])).Fault(), Is.Null);
    }

    [TestCase(null, "no list of 2 to 20 choices")]
    [TestCase(new[] { "run" }, "no list of 2 to 20 choices")]
    [TestCase(new[] { "walk", "jog" }, "has the default run, not one of its choices")]
    [TestCase(new[] { "run", "run" }, "more than once")]
    [TestCase(new[] { "run", "-x" }, "not one plain word")]
    [TestCase(new[] { "run", "two words" }, "not one plain word")]
    public void A_choice_without_a_plain_list_holding_its_default_names_the_fault(string[]? choices, string fault)
    {
        Assert.That(Train(new TemplateArgument("--name", "Name", "Which.", "choice", Choices: choices)).Fault(), Does.Contain(fault));
    }

    [Test]
    public void Choices_on_an_argument_that_is_not_a_choice_are_refused()
    {
        Assert.That(Train(new TemplateArgument("--name", "Name", "What.", "text", Choices: ["run", "walk"])).Fault(), Does.Contain("takes no choices"));
    }

    [TestCase(0L)]
    [TestCase(-1L)]
    [TestCase(ServerTemplate.DiskBytesMax + 1)]
    public void A_template_whose_disk_is_out_of_range_names_the_fault(long disk)
    {
        Assert.That((Train() with { DiskBytes = disk }).Fault(), Does.Contain("disk_bytes"));
    }

    [TestCase("NaN", "number", "not a number")]
    [TestCase(" 0.5", "number", "not a number")]
    [TestCase("1e400", "number", "not a number")]
    [TestCase("0x10", "number", "not a number")]
    [TestCase(" 5", "integer", "not a number")]
    [TestCase("0.5\n", "number", "not a number")]
    [TestCase("5\n", "integer", "not a number")]
    [TestCase("/input/../etc/passwd", "input", "not a key")]
    [TestCase("/input/a//b", "input", "not a key")]
    [TestCase("/input/a/", "input", "not a key")]
    [TestCase("/input/a.txt\n", "input", "not a key")]
    [TestCase("/input/my text.txt", "input", "not a key")]
    [TestCase("/input/orders/x.txt", "input", "not a key")]
    [TestCase("/input/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a/a", "input", "not a key")]
    [TestCase("-0.5\n", "number", "not a number")]
    [TestCase("-5 ", "integer", "not a number")]
    public void A_default_that_is_not_plainly_its_type_is_refused(string value, string type, string fault)
    {
        var template = new OrderTemplate("t", "T", "D.", TemplateImage, ["--v", value], 60, [new("--v", "V", "What.", type, type == "input" ? null : 0, type == "input" ? null : 1)]);
        Assert.That(template.Fault(), Does.Contain(fault));
    }

    private static readonly TemplateExample Example = new("A text", "https://example.org/v1/text.txt", 1024, new string('a', 64));

    [Test]
    public void An_input_may_name_an_example_to_try_it_with()
    {
        Assert.That(Train(new TemplateArgument("--data", "Text", "What it learns.", "input", Example: Example)).Fault(), Is.Null);
    }

    [TestCase("--max-steps", "integer")]
    [TestCase("--name", "text")]
    public void An_example_on_an_argument_that_is_not_an_input_is_refused(string flag, string type)
    {
        var numeric = type == "integer";
        Assert.That(Train(new TemplateArgument(flag, "Title", "Explained.", type, numeric ? 100 : null, numeric ? 20000 : null, Example)).Fault(), Does.Contain("only an input takes"));
    }

    [TestCase("", "https://example.org/a.txt", 1L, "has no title")]
    [TestCase("A", "http://example.org/a.txt", 1L, "not an https address")]
    [TestCase("A", "https://user:pass@example.org/a.txt", 1L, "not an https address")]
    [TestCase("A", "/a.txt", 1L, "not an https address")]
    [TestCase("A", "https://example.org/a.txt", 0L, "is not 1 B")]
    [TestCase("A", "https://example.org/a.txt", (1L << 30) + 1, "is not 1 B")]
    public void An_example_with_no_title_address_or_size_is_refused(string title, string url, long bytes, string fault)
    {
        Assert.That(Train(new TemplateArgument("--data", "Text", "What.", "input", Example: new(title, url, bytes, new string('a', 64)))).Fault(), Does.Contain(fault));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789")]
    [TestCase("abc")]
    public void An_example_with_no_lowercase_sha256_is_refused(string? sha256)
    {
        Assert.That(Train(new TemplateArgument("--data", "Text", "What.", "input", Example: new("A", "https://example.org/a.txt", 1, sha256!))).Fault(), Does.Contain("SHA-256"));
    }

    [Test]
    public void Couchs_text_names_its_example_by_a_pinned_address_its_size_and_hash()
    {
        var couch = StackCatalogue.Load(Testbed.StacksPath()).Templates.Single(t => t.Name == "couch");
        var example = couch.Arguments!.Single(a => a.Type == "input").Example!;
        Assert.That(example.Url, Does.StartWith("https://raw.githubusercontent.com/karpathy/char-rnn/6f9487a6fe5b420b7ca9afb0d7c078e37c1d1b4e/"));
        Assert.That((example.Bytes, example.Sha256), Is.EqualTo((1115394L, "86c4e6aa9db7c042ec79f339dcb96d42b0075e16b8fc2e86bf0ca57e2dc565ed")));
    }

    [Test]
    public void Couchs_deadline_holds_its_most_steps_on_a_card_half_as_fast_as_the_one_it_was_proven_on()
    {
        const double ProvenSecondsPerStep = 0.092;
        var couch = StackCatalogue.Load(Testbed.StacksPath()).Templates.Single(t => t.Name == "couch");
        var steps = couch.Arguments!.Single(a => a.Flag == "--max-steps");
        Assert.That(steps.Max!.Value * ProvenSecondsPerStep * 2, Is.LessThan(couch.DeadlineSeconds));
    }

    [Test]
    public void Couch_lets_a_run_set_its_peak_learning_rate_and_warm_up_and_keeps_the_schedule_it_had_by_default()
    {
        var couch = StackCatalogue.Load(Testbed.StacksPath()).Templates.Single(t => t.Name == "couch");
        var rate = couch.Arguments!.Single(a => a.Flag == "--learning-rate");
        var warmUp = couch.Arguments!.Single(a => a.Flag == "--warm-up-steps");
        Assert.That((rate.Type, couch.DefaultOf(rate), rate.Min, rate.Max), Is.EqualTo(("number", "0.001", 0.0001, 0.01)));
        Assert.That((warmUp.Type, couch.DefaultOf(warmUp), warmUp.Min, warmUp.Max), Is.EqualTo(("integer", "100", 0d, 2000d)));
        Assert.That(couch.Image, Is.EqualTo("registry.windlet.io/playground/gpt@sha256:fbe1ebdbae32c98dda8c006f9b625d3dbd5e553250a8ccc07b73f10093520cba"));
        Assert.That(couch.Fault(), Is.Null);
    }

    [Test]
    public void Couch_lets_a_run_set_how_hard_it_resists_overfitting_and_end_itself_when_it_stops_improving()
    {
        var couch = StackCatalogue.Load(Testbed.StacksPath()).Templates.Single(t => t.Name == "couch");
        var dropout = couch.Arguments!.Single(a => a.Flag == "--dropout");
        var decay = couch.Arguments!.Single(a => a.Flag == "--weight-decay");
        var patience = couch.Arguments!.Single(a => a.Flag == "--patience");
        Assert.That((dropout.Type, couch.DefaultOf(dropout), dropout.Min, dropout.Max), Is.EqualTo(("number", "0.2", 0d, 0.5)), "Windlet.Training 0.3.0's train.py refuses more than 0.5");
        Assert.That((decay.Type, couch.DefaultOf(decay), decay.Min, decay.Max), Is.EqualTo(("number", "0.1", 0d, 0.5)));
        Assert.That((patience.Type, couch.DefaultOf(patience), patience.Min, patience.Max), Is.EqualTo(("integer", "5", 0d, 50d)), "five evaluations, 500 steps, are wider than the noise between two (spec#362)");
        Assert.That(patience.Description, Does.Contain("0 trains to the last step"));
        Assert.That(patience.Description, Does.Contain("a run that ended itself goes on only with a higher Patience, or 0"), "train.py 0.3.0 takes the three as given on a resume, and the template always gives them");
        Assert.That(couch.Description, Does.Contain("Dropout, Weight decay and Patience are what this order sets, not the run's"));
        Assert.That(couch.Description, Does.Contain("with Patience it ends itself once its validation loss has stopped falling"));
        Assert.That(couch.Description, Does.Contain("A run stopped part way and continued with the same Training steps ends as one run would"), "spec#339's proof: a finished run continued to more climbs back up the cosine");
    }

    [Test]
    public void Couch_continues_an_earlier_run_from_its_order_s_output_with_resume_and_its_steps_are_the_total()
    {
        var couch = StackCatalogue.Load(Testbed.StacksPath()).Templates.Single(t => t.Name == "couch");
        Assert.That(couch.Resume, Is.EqualTo(new[] { "--resume", TemplateContract.DirPlaceholder }), "Windlet.Training's train.py, from 0.2.0, takes the folder an earlier order's output unpacks to");
        Assert.That(couch.ResumeFile, Is.EqualTo("last.pt"), "train.py continues from the newest last.pt under the folder it is given");
        Assert.That(couch.Description, Does.Contain("Training steps is the total"));
        Assert.That(couch.Description, Does.Contain("to add 5,000 steps to a run of 5,000, set Training steps to 10,000"), "a resume that keeps the default 5,000 after a run of 5,000 is refused by train.py, so it says the value to enter");
        Assert.That(couch.Arguments!.Single(a => a.Flag == "--max-steps").Description, Does.Contain("counted from the start of a run it continues, so more than the steps that run reached"));
    }

    [Test]
    public void Planted_bugs_continues_an_earlier_run_from_its_adapter_last_state_and_offers_its_patience_rank_and_evaluation_interval()
    {
        var planted = StackCatalogue.Load(Testbed.StacksPath()).Templates.Single(t => t.Name == "planted-bugs");
        Assert.That(planted.Resume, Is.EqualTo(new[] { "--resume", TemplateContract.DirPlaceholder }), "Windlet.Training's planted_bugs/train.py, from 0.4.0, takes the folder an earlier order's output unpacks to");
        Assert.That(planted.ResumeFile, Is.EqualTo("adapter-last.pt"), "its own name, so Start from never offers a couch run, whose last.pt it cannot continue");
        Assert.That(planted.Description, Does.Contain("Training steps is the total"));
        Assert.That(planted.Description, Does.Contain("another functions file"), "spec#370: a person fine-tunes their best adapter further on new data");
        var patience = planted.Arguments!.Single(a => a.Flag == "--patience");
        Assert.That((patience.Type, patience.Min, patience.Max), Is.EqualTo(("integer", (double?)0, (double?)50)));
        Assert.That(patience.Description, Does.Contain("0 trains to the last step"));
        var rank = planted.Arguments!.Single(a => a.Flag == "--rank");
        Assert.That((rank.Type, rank.Min, rank.Max), Is.EqualTo(("integer", (double?)4, (double?)64)));
        Assert.That(rank.Description, Does.Contain("A run it continues keeps its own"), "planted_bugs/train.py refuses another rank on a resume");
        var interval = planted.Arguments!.Single(a => a.Flag == "--eval-interval");
        Assert.That((interval.Type, interval.Min, interval.Max), Is.EqualTo(("integer", (double?)0, (double?)500)));
        Assert.That(interval.Description, Does.Contain("0 is a tenth of the run"));
    }

    [Test]
    public async Task No_template_speaks_of_a_cost_a_bill_or_a_price_while_nothing_is_charged()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        Assert.That((await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-menu"))).GetProperty("charged").GetBoolean(), Is.False);
        var paying = new System.Text.RegularExpressions.Regex(@"\b(cost|costs|bill|billed|billing|price|priced|charge|charged|pay|paid)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        foreach (var template in StackCatalogue.Load(Testbed.StacksPath()).Templates)
        {
            var said = new[] { template.Title, template.Description }.Concat((template.Arguments ?? []).SelectMany(a => new[] { a.Title, a.Description })).Concat((template.Measures ?? []).SelectMany(m => new[] { m.Title, m.Description }));
            Assert.That(said.Where(text => paying.IsMatch(text)), Is.Empty, $"{template.Name}: a newcomer reads that a run is paid for (spec#376)");
        }
        var described = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-templates/1.0"))).GetProperty("response").GetProperty("properties").GetProperty("templates").ToString();
        Assert.That(paying.IsMatch(described), Is.False, "nor what get-templates says of a template's members");
    }

    [Test]
    public void The_fine_tune_offers_its_base_models_as_a_choice_and_its_example_from_this_site()
    {
        var tune = StackCatalogue.Load(Testbed.StacksPath()).Templates.Single(t => t.Name == "fine-tune");
        var model = tune.Arguments!.Single(a => a.Flag == "--model");
        Assert.That(model.Type, Is.EqualTo("choice"));
        Assert.That(model.Choices, Is.EqualTo(new[] { "qwen2.5-0.5b-instruct", "qwen2.5-1.5b-instruct", "qwen2.5-coder-1.5b-instruct" }), "Windlet.Training's fine_tune/models.json, 0.5.0");
        Assert.That(tune.DefaultOf(model), Is.EqualTo("qwen2.5-1.5b-instruct"));
        Assert.That(tune.Resume, Is.Null, "fine_tune/train.py does not continue a run yet");
        var examples = tune.Arguments!.Single(a => a.Type == "input");
        Assert.That(examples.Example!.Url, Does.Match("^https://windlet\\.io/examples/[a-z0-9-]+-v[0-9]+\\.jsonl$"), "Windlet.Ui's static/examples, never changed once pinned");
    }

    [Test]
    public void Every_template_that_resumes_names_a_resume_file_of_its_own()
    {
        var files = StackCatalogue.Load(Testbed.StacksPath()).Templates.Where(t => t.Resume is not null).Select(t => t.ResumeFile).ToList();
        Assert.That(files, Is.Unique, "Start from lists the runs whose output holds the file, so two trainers sharing one would offer each other's runs");
    }

    [Test]
    public void Planted_bugs_names_its_functions_by_a_pinned_address_its_size_and_hash()
    {
        var planted = StackCatalogue.Load(Testbed.StacksPath()).Templates.Single(t => t.Name == "planted-bugs");
        var example = planted.Arguments!.Single(a => a.Type == "input").Example!;
        Assert.That(example.Url, Does.Match("^https://raw\\.githubusercontent\\.com/cameronpyne-smith/couch/[0-9a-f]{40}/projects/planted_bugs/data/planted-bugs\\.jsonl$"));
        Assert.That((example.Bytes, example.Sha256), Is.EqualTo((11619038L, "3c2c52380f26b9b0af2d5e3998f6603a8324dc580a0c2c6b038274feb49dd3d4")));
    }

    [Test]
    public void Planted_bugs_deadline_holds_its_most_steps_on_a_card_half_as_fast_as_the_one_it_was_proven_on()
    {
        const double ProvenSecondsPerStep = 2.7;
        var planted = StackCatalogue.Load(Testbed.StacksPath()).Templates.Single(t => t.Name == "planted-bugs");
        var steps = planted.Arguments!.Single(a => a.Flag == "--steps");
        Assert.That(steps.Max!.Value * ProvenSecondsPerStep * 2, Is.LessThan(planted.DeadlineSeconds));
    }

    [Test]
    public void Every_entry_of_the_catalogue_beside_the_host_names_a_contract_the_platform_serves()
    {
        var catalogue = StackCatalogue.Load(Testbed.StacksPath());
        Assert.That(catalogue.Templates.Select(t => t.Contract).Concat(catalogue.Servers.Select(s => s.Contract)), Is.All.EqualTo(TemplateContract.Latest));
        Assert.That(catalogue.Templates.Where(t => t.Resume is not null).Select(t => t.Fault()), Is.All.Null, "a template that resumes says how, {dir} once");
    }

    [TestCase(null, "names no contract")]
    [TestCase("2.0", "contract 2.0 is not one of 1.0")]
    [TestCase("1", "contract 1 is not one of 1.0")]
    public void An_entry_that_names_no_contract_the_platform_serves_is_refused(string? contract, string fault)
    {
        Assert.That((Train() with { Contract = contract }).Fault(), Does.Contain(fault));
        Assert.That((Server() with { Contract = contract }).Fault(), Does.Contain(fault));
    }

    [Test]
    public void A_template_that_resumes_says_how_with_the_folder_once()
    {
        Assert.That((Train() with { ResumeFile = "checkpoint.pt", Resume = ["--resume-from", "{dir}"] }).Fault(), Is.Null);
        Assert.That((Train() with { ResumeFile = "checkpoint.pt", Resume = ["--resume-from={dir}/checkpoint.pt"] }).Fault(), Is.Null, "the folder may sit inside an argument");
        Assert.That((Train() with { ResumeFile = "checkpoint.pt", Resume = [] }).Fault(), Does.Contain("{dir} exactly once"));
        Assert.That((Train() with { ResumeFile = "checkpoint.pt", Resume = ["--resume-from", "/input/orders/x/"] }).Fault(), Does.Contain("{dir} exactly once"));
        Assert.That((Train() with { ResumeFile = "checkpoint.pt", Resume = ["--resume-from", "{dir}", "--also", "{dir}"] }).Fault(), Does.Contain("{dir} exactly once"));
        Assert.That((Train() with { ResumeFile = "checkpoint.pt", Resume = ["{dir}{dir}"] }).Fault(), Does.Contain("{dir} exactly once"));
        Assert.That((Train() with { ResumeFile = "checkpoint.pt", Resume = ["--max-steps", "{dir}"] }).Fault(), Does.Contain("--max-steps is in args already"), "resume adds to args, never sets a flag twice");
        Assert.That((Train() with { Args = ["--resume-from", "{dir}"] }).Fault(), Does.Contain("only resume holds it"));
        Assert.That((Train() with { Resume = ["--resume-from", "{dir}"] }).Fault(), Does.Contain("resume and resume_file go together"), "a page finds the runs it continues by that file");
        Assert.That((Train() with { ResumeFile = "last.pt" }).Fault(), Does.Contain("resume and resume_file go together"));
        Assert.That((Train() with { ResumeFile = "runs/last.pt", Resume = ["--resume-from", "{dir}"] }).Fault(), Does.Contain("resume_file names no one file"), "files_named finds a file by its name alone");
        Assert.That((Train() with { ResumeFile = "", Resume = ["--resume-from", "{dir}"] }).Fault(), Does.Contain("resume_file names no one file"));
        Assert.That((Train() with { Args = null! }).Fault(), Does.Contain("has no args"), "a refusal naming the entry, never a throw");
    }

    [Test]
    public void A_host_given_a_catalogue_with_a_faulty_entry_does_not_start()
    {
        var file = Path.Combine(Path.GetTempPath(), $"windlet-stacks-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { templates = new[] { new { name = "unversioned", title = "No contract", description = "Runs.", image = "busybox", args = new[] { "echo" }, deadline_seconds = 60 } } }));
        try
        {
            using var factory = new WindletServerFactory();
            factory.Settings["StacksPath"] = file;
            Assert.That(() => factory.CreateClient(), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("unversioned: names no contract"), "refused as the host starts, never a 500 on every later request");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public void A_catalogue_with_an_entry_an_order_could_not_take_is_refused_as_it_loads_naming_every_fault()
    {
        var file = Path.Combine(Path.GetTempPath(), $"windlet-stacks-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            templates = new object[]
            {
                new { name = "fine", title = "Fine", description = "Runs.", image = "busybox", args = new[] { "echo" }, deadline_seconds = 60, contract = "1.0" },
                new { name = "unversioned", title = "No contract", description = "Runs.", image = "busybox", args = new[] { "echo" }, deadline_seconds = 60 },
                new { name = "no-dir", title = "Resumes badly", description = "Runs.", image = "busybox", args = new[] { "echo" }, deadline_seconds = 60, contract = "1.0", resume = new[] { "--from" } }
            },
            stacks = new[] { new { name = "sized", description = "Named a size.", image = "registry.windlet.io/stacks/sized@sha256:" + new string('a', 64), model = new { name = "M", licence = "MIT", source = "https://x" }, size = "small", usage = new { args = "a", output = "b", example_args = new[] { "c" } } } },
            servers = new[] { new { name = "later", title = "Later", description = "Serves.", image = ServerImage, loads = "a.pt", args = new[] { "{file}" }, port = 8000, deadline_seconds = 60, disk_bytes = 1L << 30, contract = "9" } }
        }));
        try
        {
            var refused = Assert.Throws<InvalidDataException>(() => StackCatalogue.Load(file))!;
            Assert.That(refused.Message, Does.Contain("unversioned: names no contract").And.Contain("no-dir: resume does not hold {dir}").And.Contain("later: contract 9").And.Contain("sized: names no memory_bytes").And.Not.Contain("fine:"), "a stack that still names a menu size and no device memory is refused (spec#373)");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public async Task A_templates_contract_and_how_it_resumes_are_served_with_it()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var body = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-templates"));
        var templates = body.GetProperty("templates").EnumerateArray().ToArray();
        var train = templates.Single(t => t.GetProperty("name").GetString() == "train");
        Assert.That(train.GetProperty("contract").GetString(), Is.EqualTo("1.0"));
        Assert.That(train.GetProperty("resume").EnumerateArray().Select(a => a.GetString()), Is.EqualTo(new[] { "--resume-from", "{dir}/checkpoint.pt" }));
        Assert.That(train.GetProperty("resume_file").GetString(), Is.EqualTo("checkpoint.pt"));
        var stack = templates.Single(t => t.GetProperty("image").GetString() == Image);
        Assert.That(stack.GetProperty("contract").ValueKind, Is.EqualTo(JsonValueKind.Null), "a stack answers a batch: it meets no template contract");
        Assert.That(stack.GetProperty("resume").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(stack.GetProperty("resume_file").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(body.GetProperty("servers").EnumerateArray().Single().GetProperty("contract").GetString(), Is.EqualTo("1.0"));
        var schema = await (await agent.GetAsync($"/api/best/tenants/{person}/queries/get-templates/1.0")).Content.ReadAsStringAsync();
        Assert.That(schema, Does.Contain("get-contract").And.Contain("{dir}"), "the description says where the contract is read and how a resume is filled");
    }

    [Test]
    public void A_flag_explained_twice_or_an_argument_with_no_title_is_refused_by_name()
    {
        Assert.That(Train(new("--max-steps", "Steps", "How long.", "integer", 100, 20000), new("--max-steps", "Again", "Twice.", "integer", 100, 20000)).Fault(), Does.Contain("explained more than once"));
        Assert.That(Train(new TemplateArgument("--max-steps", null!, "How long.", "integer", 100, 20000)).Fault(), Does.Contain("no title or description"));
        Assert.That(Train(new TemplateArgument(null!, "Steps", "How long.", "integer", 100, 20000)).Fault(), Does.Contain("not a flag"));
    }

    [Test]
    public void A_flag_at_the_end_of_args_or_before_another_flag_has_no_value()
    {
        var template = new OrderTemplate("t", "T", "D.", TemplateImage, ["--verbose", "--steps"], 60, [new("--steps", "Steps", "How long.", "integer", 1, 10)]);
        Assert.That(template.Fault(), Does.Contain("no value"));
        Assert.That((template with { Args = ["--steps", "--verbose"] }).Fault(), Does.Contain("no value"));
    }

    [Test]
    public async Task A_signed_in_account_reads_the_stacks_with_their_image_licence_and_device_memory_and_no_price()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var read = await agent.GetAsync($"/api/best/tenants/{person}/queries/get-stacks");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        var body = await Testbed.Json(read);
        var stack = body.GetProperty("stacks").EnumerateArray().Single();
        Assert.That(stack.GetProperty("image").GetString(), Is.EqualTo(Image));
        Assert.That(stack.GetProperty("model").GetProperty("licence").GetString(), Is.EqualTo("Apache-2.0"));
        Assert.That(stack.GetProperty("memory_bytes").GetInt64(), Is.EqualTo(8L * 1024 * 1024 * 1024));
        Assert.That(stack.TryGetProperty("size", out _) || stack.TryGetProperty("price_per_second", out _) || body.TryGetProperty("currency", out _), Is.False, "a team's own card carries no price (spec#373)");
        Assert.That(stack.GetProperty("usage").GetProperty("example_args").GetArrayLength(), Is.GreaterThan(0));

        using var person_ = _factory.WithSession(person);
        Assert.That((await person_.GetAsync($"/api/best/tenants/{person}/queries/get-stacks")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the person on the site reads them too");
    }

    [Test]
    public async Task Nobody_unauthenticated_reads_the_stacks()
    {
        var person = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, person);

        Assert.That((await _http.GetAsync("/api/best/public/queries/get-stacks")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK), "not on the public lane");
        Assert.That((await _http.GetAsync($"/api/best/tenants/{person}/queries/get-stacks")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "no credential, no stacks");
        using var wrong = _factory.WithKey("not-a-key");
        Assert.That((await wrong.GetAsync($"/api/best/tenants/{person}/queries/get-stacks")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Testbed.Json(await _http.GetAsync("/api/best/public/queries"))).ToString(), Does.Not.Contain("get-stacks"), "the public catalogue does not list it");
    }

    [Test]
    public async Task An_order_runs_a_stack_only_by_the_exact_image_the_catalogue_pins()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        await Testbed.OwnCardFor(_factory, person);
        var host = WindletServerFactory.RegistryHost;

        var taken = await RunJob(agent, person, Image);
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());
        Assert.That((await RunJob(agent, person, Image.Replace(host, host.ToUpperInvariant()))).StatusCode, Is.EqualTo(HttpStatusCode.Created), "the registry's host compared as Docker does");

        foreach (var image in new[]
                 {
                     $"{host}/stacks/qwen2.5-coder-7b:latest",
                     $"{host}/stacks/qwen2.5-coder-7b@sha256:{new string('2', 64)}",
                     $"{host}/stacks/qwen2.5-coder-7b:1@{Digest}",
                     $"{host}/stacks/something-else@{Digest}",
                     $"{host}/stacks/qwen2.5-coder-7b/inner@{Digest}"
                 })
        {
            var refused = await RunJob(agent, person, image);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), image);
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Image").And.Contain("get-stacks"), "the refusal names the field and where the stacks are listed");
        }
    }

    [Test]
    public async Task The_node_a_stacks_order_is_placed_on_pulls_that_stack_alone_and_nobody_else_pulls_it()
    {
        var renter = Guid.NewGuid().ToString();
        var renterKey = await Testbed.KeyFor(_factory, renter);
        using var agent = _factory.WithKey(renterKey);
        var (nodeKey, node, _) = await Testbed.OwnCardFor(_factory, renter, "lab-a");
        var order = Guid.NewGuid().ToString();
        Assert.That((await RunJob(agent, renter, Image, order)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Place(order, renter, node);

        using var nodeClient = _factory.WithKey(nodeKey);
        var answer = await nodeClient.GetAsync($"/api/best/tenants/{renter}/queries/get-pull-credential?order={order}");
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK), await answer.Content.ReadAsStringAsync());
        var token = await Verified(answer);
        Assert.That(Access(token), Is.EquivalentTo(new[] { ("stacks/qwen2.5-coder-7b", new[] { "pull" }) }), "pull, never push, and that one stack");
        Assert.That(token.Subject, Is.EqualTo($"node:{renter}/{node}"));

        var renters = await Verified(await Login(renter, renterKey, "repository:stacks/qwen2.5-coder-7b:pull", "repository:stacks/qwen2.5-coder-7b:push"));
        Assert.That(Access(renters), Is.Empty, "an account's own login is granted nothing of the stacks: the weights are never downloadable");

        _factory.Market.End(order, "finished", "exit 0");
        Assert.That((await nodeClient.GetAsync($"/api/best/tenants/{renter}/queries/get-pull-credential?order={order}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "an ended order pulls nothing");
    }

    [Test]
    public async Task An_administrators_agent_key_pushes_to_the_stacks_namespace_alone()
    {
        var admin = Guid.NewGuid().ToString();
        var adminKey = await Testbed.AdminKeyFor(_factory, admin);
        var person = Guid.NewGuid().ToString();
        await Testbed.KeyFor(_factory, person);

        var token = await Verified(await Login("platform-001", adminKey,
            "repository:stacks/qwen2.5-coder-7b:pull,push", $"repository:{person}/x:pull", "repository:stacks:pull", "registry:catalog:*", "repository:stacks/a:delete"));
        Assert.That(Access(token), Is.EquivalentTo(new[] { ("stacks/qwen2.5-coder-7b", new[] { "pull", "push" }) }), "the stacks namespace alone, never an account's");
        Assert.That(token.Subject, Is.EqualTo($"admin:{admin}"));
    }

    [Test]
    public async Task Only_an_administrators_agent_key_logs_in_as_the_platform()
    {
        var person = Guid.NewGuid().ToString();
        var accountKey = await Testbed.KeyFor(_factory, person);
        var adminKey = await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString());

        foreach (var (user, password) in new[] { ("platform-001", accountKey), ("platform-001", "not-a-key"), (person, adminKey), ("platform-001", WindletServerFactory.PlatformKey) })
        {
            var refused = await Login(user, password, "repository:stacks/qwen2.5-coder-7b:push");
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), $"{user} with {(password == adminKey ? "the admin key" : "another key")}");
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Not.Contain(password));
        }

        var accounts = await Verified(await Login(person, accountKey, "repository:stacks/qwen2.5-coder-7b:push"));
        Assert.That(Access(accounts), Is.Empty, "an account is never granted the stacks, whatever it asks");
    }

    [Test]
    public async Task A_revoked_admin_key_pushes_nothing()
    {
        var adminKey = await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString());
        using var admin = _factory.WithKey(adminKey);
        var revoked = await admin.PostAsync("/api/best/tenants/platform-001/commands", Testbed.Envelope("revoke-admin-key", "RevokeAdminKey", new { }));
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Created), await revoked.Content.ReadAsStringAsync());

        Assert.That((await Login("platform-001", adminKey, "repository:stacks/qwen2.5-coder-7b:push")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [TestCase("repository:stacks:pull")]
    [TestCase("repository:stacks/:pull")]
    [TestCase("repository:stacksx/a:pull")]
    [TestCase("repository:other/stacks/a:pull")]
    [TestCase("repository:stacks/a:delete")]
    [TestCase("repository:stacks/a:*")]
    [TestCase("repository:playground:pull")]
    [TestCase("repository:playground/:pull")]
    [TestCase("repository:playgroundx/a:pull")]
    [TestCase("repository:other/playground/a:pull")]
    [TestCase("repository:playground/a:delete")]
    [TestCase("registry:catalog:*")]
    [TestCase("")]
    public void An_administrator_is_granted_nothing_outside_the_platforms_namespaces_nor_beyond_pull_and_push(string scope) =>
        Assert.That(RegistryTokens.GrantPlatform([scope]), Is.Empty);

    [Test]
    public async Task An_administrators_agent_key_pushes_the_playgrounds_images_and_no_account_is_granted_them()
    {
        var adminKey = await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString());
        var person = Guid.NewGuid().ToString();
        var accountKey = await Testbed.KeyFor(_factory, person);

        var admins = await Verified(await Login("platform-001", adminKey, "repository:playground/gpt-serve:pull,push", "repository:stacks/qwen2.5-coder-7b:push"));
        Assert.That(Access(admins), Is.EquivalentTo(new[] { ("playground/gpt-serve", new[] { "pull", "push" }), ("stacks/qwen2.5-coder-7b", new[] { "push" }) }));

        var accounts = await Verified(await Login(person, accountKey, "repository:playground/gpt-serve:pull", "repository:playground/gpt-serve:push"));
        Assert.That(Access(accounts), Is.Empty, "an account's own login is granted nothing of the Playground's images: a node pulls one for an order");
    }

    [Test]
    public async Task An_order_runs_a_playground_image_only_by_the_exact_image_a_template_or_server_pins()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        await Testbed.OwnCardFor(_factory, person);
        var host = WindletServerFactory.RegistryHost;

        var taken = await RunJob(agent, person, ServerImage);
        Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.Created), await taken.Content.ReadAsStringAsync());

        foreach (var image in new[]
                 {
                     $"{host}/playground/gpt-serve:latest",
                     $"{host}/playground/gpt-serve@sha256:{new string('4', 64)}",
                     $"{host}/playground/gpt@sha256:{new string('3', 64)}",
                     $"{host}/playground/gpt-serve/inner@sha256:{new string('3', 64)}"
                 })
        {
            var refused = await RunJob(agent, person, image);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), image);
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Image").And.Contain("get-templates"), "the refusal names the field and where the Playground's images are named");
        }
    }

    [Test]
    public void A_playground_image_named_by_a_tag_alone_is_never_one_the_catalogue_pins()
    {
        var host = WindletServerFactory.RegistryHost;
        var tagged = $"{host}/playground/gpt:1";
        var catalogue = new StackCatalogue
        {
            Templates = [new OrderTemplate("gpt", "Train", "Trains.", tagged, ["--max-steps", "10"], 60)],
            Servers = [Server() with { Image = $"{host}/playground/gpt-serve:latest" }]
        };

        Assert.That(catalogue.PinsPlayground(tagged), Is.False, "a push under the tag would change what runs with no change to the catalogue");
        Assert.That(catalogue.PinsPlayground($"{host}/playground/gpt-serve:latest"), Is.False);
        Assert.That(new StackCatalogue { Servers = [Server()] }.PinsPlayground(ServerImage), Is.True);
    }

    [Test]
    public async Task The_node_a_playground_order_is_placed_on_pulls_that_image_alone()
    {
        var renter = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, renter));
        var (nodeKey, node, _) = await Testbed.OwnCardFor(_factory, renter, "lab-a");
        var order = Guid.NewGuid().ToString();
        Assert.That((await RunJob(agent, renter, ServerImage, order)).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        _factory.Market.Place(order, renter, node);

        using var nodeClient = _factory.WithKey(nodeKey);
        var answer = await nodeClient.GetAsync($"/api/best/tenants/{renter}/queries/get-pull-credential?order={order}");
        Assert.That(Access(await Verified(answer)), Is.EquivalentTo(new[] { ("playground/gpt-serve", new[] { "pull" }) }), "pull, never push, and that one repository");
    }

    [Test]
    public async Task Anyone_reads_the_runtimes_the_nodes_keep_with_what_to_build_from_and_how_to_layer_an_image()
    {
        var answer = await _http.GetAsync("/api/best/public/queries/get-runtimes");
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK), await answer.Content.ReadAsStringAsync());
        var body = await Testbed.Json(answer);
        var runtime = body.GetProperty("runtimes").EnumerateArray().Single();
        Assert.That((runtime.GetProperty("name").GetString(), runtime.GetProperty("from").GetString(), runtime.GetProperty("image").GetString()),
            Is.EqualTo(("llama.cpp-server-cuda", RuntimeFrom, RuntimeImage)));
        Assert.That(body.GetProperty("layers_at_once").GetInt32(), Is.EqualTo(StackQueries.LayersAtOnce));
        Assert.That(body.GetProperty("layering").GetString(), Does.Contain("about 1 GB").And.Contain("llama-gguf-split").And.Contain("its own COPY").And.Contain("COPY --from").And.Contain("reads as one file"));
        Assert.That(body.GetProperty("layering").GetString(), Does.Contain("more than an hour").And.Contain("pushed in parts"), "a layer kept as one file that one upload cannot carry is pushed in parts (spec#286)");

        var schema = await (await _http.GetAsync("/api/best/public/queries/get-runtimes/1.0")).Content.ReadAsStringAsync();
        Assert.That(schema, Does.Contain("FROM").And.Contain("downloads only the layers built on it"), "the description says why to build on one");
        Assert.That((await Testbed.Json(await _http.GetAsync("/api/best/public/queries"))).ToString(), Does.Contain("get-runtimes"), "the public catalogue lists it");

        var @operator = Guid.NewGuid().ToString();
        var (nodeKey, _, _) = await Testbed.NodeKeyFor(_factory, @operator, "lab-a");
        using var nodeClient = _factory.WithKey(nodeKey);
        Assert.That((await nodeClient.GetAsync($"/api/best/tenants/{@operator}/queries/get-runtimes")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "a node reads what it keeps");
    }

    [Test]
    public async Task A_node_pulls_a_listed_runtime_and_that_runtime_alone_and_an_account_is_given_none()
    {
        var @operator = Guid.NewGuid().ToString();
        var (nodeKey, node, _) = await Testbed.NodeKeyFor(_factory, @operator, "lab-a");
        using var nodeClient = _factory.WithKey(nodeKey);

        var answer = await nodeClient.GetAsync($"/api/best/tenants/{@operator}/queries/get-pull-credential?runtime=llama.cpp-server-cuda");
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK), await answer.Content.ReadAsStringAsync());
        var token = await Verified(answer);
        Assert.That(Access(token), Is.EquivalentTo(new[] { ("stacks/llama.cpp-server-cuda", new[] { "pull" }) }), "pull, never push, and that one runtime");
        Assert.That(token.Subject, Is.EqualTo($"node:{@operator}/{node}"));

        var unlisted = await nodeClient.GetAsync($"/api/best/tenants/{@operator}/queries/get-pull-credential?runtime=qwen2.5-coder-7b");
        Assert.That(unlisted.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await unlisted.Content.ReadAsStringAsync(), Does.Contain("RUNTIME_NOT_LISTED"), "a stack's name is no runtime: its weights are pulled for an order alone");

        var both = await nodeClient.GetAsync($"/api/best/tenants/{@operator}/queries/get-pull-credential?runtime=llama.cpp-server-cuda&order={Guid.NewGuid()}");
        Assert.That(both.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "one of the two, never both");
        Assert.That(await both.Content.ReadAsStringAsync(), Does.Contain("INVALID_PARAMETER"));

        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        Assert.That((await agent.GetAsync($"/api/best/tenants/{person}/queries/get-pull-credential?runtime=llama.cpp-server-cuda")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "an account's key is given none");
    }

    [Test]
    public async Task A_runtime_listed_on_a_stacks_repository_or_outside_its_own_is_given_no_pull()
    {
        var file = Path.Combine(Path.GetTempPath(), $"windlet-stacks-{Guid.NewGuid():N}.json");
        var account = Guid.NewGuid().ToString();
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            stacks = new[]
            {
                new
                {
                    name = "qwen2.5-coder-7b", description = "Writes code.", image = Image,
                    model = new { name = "Qwen", licence = "Apache-2.0", source = "https://huggingface.co/Qwen", quantisation = "Q4_K_M" },
                    memory_bytes = 8L * 1024 * 1024 * 1024, usage = new { args = "Prompts.", output = "JSON lines.", example_args = new[] { "Hi." } }
                }
            },
            runtimes = new[]
            {
                new { name = "weights", description = "A stack's weights by another name.", from = RuntimeFrom, image = $"{WindletServerFactory.RegistryHost}/stacks/qwen2.5-coder-7b@{RuntimeDigest}" },
                new { name = "accounts", description = "An account's repository.", from = RuntimeFrom, image = $"{WindletServerFactory.RegistryHost}/{account}/private@{RuntimeDigest}" },
                new { name = "renamed", description = "Another runtime's repository.", from = RuntimeFrom, image = RuntimeImage },
                new { name = "qwen2.5-coder-7b", description = "A stack's own repository, by its own name.", from = RuntimeFrom, image = $"{WindletServerFactory.RegistryHost}/stacks/qwen2.5-coder-7b@{RuntimeDigest}" },
                new { name = "elsewhere", description = "On another registry.", from = RuntimeFrom, image = $"registry.example.com/stacks/elsewhere@{RuntimeDigest}" }
            }
        }));
        try
        {
            using var factory = new WindletServerFactory();
            factory.Settings["StacksPath"] = file;
            var @operator = Guid.NewGuid().ToString();
            var (nodeKey, _, _) = await Testbed.NodeKeyFor(factory, @operator, "lab-r");
            using var nodeClient = factory.WithKey(nodeKey);
            using var anyone = factory.CreateClient();
            var listed = await Testbed.Json(await anyone.GetAsync("/api/best/public/queries/get-runtimes"));
            Assert.That(listed.GetProperty("runtimes").GetArrayLength(), Is.Zero, "get-runtimes lists only a runtime a node is given a pull of");
            foreach (var name in new[] { "weights", "accounts", "renamed", "qwen2.5-coder-7b", "elsewhere" })
            {
                var answer = await nodeClient.GetAsync($"/api/best/tenants/{@operator}/queries/get-pull-credential?runtime={name}");
                Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), name);
                Assert.That(await answer.Content.ReadAsStringAsync(), Does.Contain("RUNTIME_NOT_LISTED"), $"{name}: a runtime pulls stacks/<its name> alone");
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    private const string RunAModel = "io.windlet.workflows.run-a-model";

    [Test]
    public async Task The_run_a_model_recipe_leads_from_the_stacks_to_the_answers_through_live_operations()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var recipe = await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/workflows/{RunAModel}"));
        var steps = recipe.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("dataschema").GetString()!).ToList();
        Assert.That(steps.Select(s => s.Split('/')[^2]), Is.EqualTo(new[] { "get-stacks", "get-menu", "run-job", "get-order", "get-job-logs", "get-job-stats" }));
        foreach (var url in steps)
            Assert.That((await agent.GetAsync(url)).StatusCode, Is.EqualTo(HttpStatusCode.OK), url);
        Assert.That(recipe.GetProperty("description").GetString(), Does.Contain("no network").And.Contain("no inbound port"));
        var text = recipe.ToString();
        Assert.That(text, Does.Contain("an hour or more").And.Contain("progress_pct").And.Contain("while it rises, wait").And.Contain("stops moving").And.Contain("six hours"), "a first pull of a stack");
        Assert.That(recipe.GetProperty("steps").EnumerateArray().Any(s => s.GetProperty("guidance").GetString()!.Contains("the stack's memory_bytes")), Is.True, "a stack fits an own card by the device memory it needs");
    }

    [Test]
    public async Task With_no_stack_published_run_a_model_is_hidden_and_serve_a_model_names_the_catalogues_servers()
    {
        using var bare = new WindletServerFactory();
        var empty = Path.Combine(Path.GetTempPath(), $"stacks-empty-{Guid.NewGuid():N}.json");
        File.WriteAllText(empty, File.ReadAllText(Testbed.StacksPath()));
        try
        {
            Assert.That(StackCatalogue.Load(empty).Stacks, Is.Empty, "the catalogue the host ships holds no stack yet");
            bare.Settings["StacksPath"] = empty;
            var person = Guid.NewGuid().ToString();
            using var agent = bare.WithKey(await Testbed.KeyFor(bare, person));
            var index = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/workflows"))).GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ToList();
            Assert.That(index, Does.Not.Contain(RunAModel), "an agent is not led to an empty list (spec#345)");
            Assert.That(index, Does.Contain("io.windlet.workflows.serve-a-model"));
            Assert.That((await agent.GetAsync($"/api/best/tenants/{person}/workflows/{RunAModel}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-stacks"))).GetProperty("stacks").GetArrayLength(), Is.Zero, "get-stacks still answers, with no stack");
            var page = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/queries/get-page-context?view=overview"))).GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString());
            Assert.That(page, Does.Not.Contain(RunAModel), "a page leads to no recipe the workflows hide");

            var serve = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/workflows/io.windlet.workflows.serve-a-model"))).ToString();
            Assert.That(serve, Does.Contain("get-templates").And.Contain("couch-gpt").And.Contain("by Model"), "the catalogue's servers and how to order one");
        }
        finally
        {
            File.Delete(empty);
        }
    }

    /// <summary>The catalogue the host ships, src/Api/stacks.json: every stack pinned by digest in the stacks namespace, naming the device memory it needs, under a licence that lets the person use the answers.</summary>
    [Test]
    public void Every_shipped_stack_is_pinned_by_digest_in_the_stacks_namespace_and_names_the_device_memory_it_needs()
    {
        var catalogue = StackCatalogue.Load(Testbed.StacksPath());
        Assert.That(catalogue.Stacks.Select(s => s.Name), Is.Unique);
        foreach (var stack in catalogue.Stacks)
        {
            Assert.That(Menu.NameShape.IsMatch(stack.Name), Is.True, stack.Name);
            Assert.That(ImageRegistry.Readable(stack.Image), Is.True, stack.Image);
            Assert.That(ImageRegistry.Of(stack.Image), Is.EqualTo("registry.windlet.io"), stack.Image);
            Assert.That(ImageRegistry.Repository(stack.Image), Is.EqualTo($"stacks/{stack.Name}"), stack.Image);
            var digest = Regex.Match(stack.Image, "@sha256:([0-9a-f]{64})$");
            Assert.That(digest.Success, Is.True, $"{stack.Image} is pinned by its digest, and only by it");
            Assert.That(digest.Groups[1].Value.Distinct().Count(), Is.GreaterThan(1), $"{stack.Image} names the digest of a pushed image, not a placeholder");
            Assert.That(stack.MemoryBytes, Is.GreaterThan(0), stack.Name);
            Assert.That(stack.Model.Licence, Is.AnyOf("Apache-2.0", "MIT"), stack.Name);
            Assert.That(stack.Model.Source, Does.StartWith("https://"));
            Assert.That(stack.Usage.Args, Is.Not.Empty);
            Assert.That(stack.Usage.Output, Is.Not.Empty);
            Assert.That(stack.Usage.ExampleArgs, Is.Not.Empty);
        }
    }

    /// <summary>The templates and servers the host ships: any on Windlet's own registry is in the Playground's namespace, pinned by its digest, so a node is given a pull of it.</summary>
    [Test]
    public void Every_shipped_template_or_server_on_the_platforms_registry_is_pinned_in_the_playgrounds_namespace()
    {
        var catalogue = StackCatalogue.Load(Testbed.StacksPath());
        foreach (var image in catalogue.Templates.Select(t => t.Image).Concat(catalogue.Servers.Select(s => s.Image)).Where(i => ImageRegistry.IsOn(i, "registry.windlet.io")))
        {
            Assert.That(StackCatalogue.IsPlaygroundRepository(image), Is.True, image);
            Assert.That(Regex.IsMatch(image, "@sha256:[0-9a-f]{64}$"), Is.True, $"{image} is pinned by its digest");
        }
    }

    /// <summary>The runtimes the host ships: each the platform's copy, in the stacks namespace, of the public image it is built from, the same digest on both, so a node that keeps it holds the layers of every image built FROM it.</summary>
    [Test]
    public void Every_shipped_runtime_is_the_platforms_copy_of_its_public_image_by_the_same_digest()
    {
        var catalogue = StackCatalogue.Load(Testbed.StacksPath());
        Assert.That(catalogue.Runtimes, Is.Not.Empty, "the nodes keep the runtime the stacks are built on");
        Assert.That(catalogue.Runtimes.Select(r => r.Name), Is.Unique);
        foreach (var runtime in catalogue.Runtimes)
        {
            Assert.That(ImageRegistry.Of(runtime.Image), Is.EqualTo("registry.windlet.io"), runtime.Image);
            Assert.That(ImageRegistry.Repository(runtime.Image), Is.EqualTo($"stacks/{runtime.Name}"), runtime.Image);
            Assert.That(ImageRegistry.Of(runtime.From), Is.Not.EqualTo("registry.windlet.io"), "built from a public image an account can pull");
            var digest = Regex.Match(runtime.Image, "@(sha256:[0-9a-f]{64})$");
            Assert.That(digest.Success, Is.True, $"{runtime.Image} is pinned by its digest");
            Assert.That(runtime.From, Does.EndWith("@" + digest.Groups[1].Value), "the copy is the public image itself, by the same digest");
            Assert.That(catalogue.Stacks.Any(s => s.Name == runtime.Name), Is.False, "no stack is named as a runtime");
        }
        foreach (var dockerfile in Directory.GetFiles(Path.Combine(Path.GetDirectoryName(Testbed.StacksPath())!, "..", "..", "stacks"), "Dockerfile", SearchOption.AllDirectories))
        {
            var runtimeStage = File.ReadAllLines(dockerfile).Last(l => l.StartsWith("FROM ", StringComparison.Ordinal));
            Assert.That(catalogue.Runtimes.Any(r => runtimeStage == $"FROM {r.From}"), Is.True, $"{dockerfile}'s last stage is built FROM a runtime the nodes keep");
        }
    }
}
