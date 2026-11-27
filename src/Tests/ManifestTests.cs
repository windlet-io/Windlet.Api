using System.Net;
using System.Text.Json;
using Windlet.Services;

namespace Windlet.Tests;

/// <summary>Discovery: the root manifest, the tenant manifest, the public surface, all without a credential.</summary>
[TestFixture]
public class ManifestTests
{
    private WindletServerFactory _factory = null!;
    private HttpClient _http = null!;

    [SetUp]
    public void SetUp()
    {
        _factory = new WindletServerFactory();
        _http = _factory.CreateClient();
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _factory.Dispose();
    }

    [Test]
    public async Task The_root_manifest_names_the_platform_the_public_surface_and_how_a_credential_is_obtained()
    {
        var response = await _http.GetAsync("/.well-known/best");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/json"));
        var best = (await Testbed.Json(response)).GetProperty("best");
        Assert.That(best.GetProperty("version").GetString(), Is.EqualTo(Api.Controllers.BestController.BestVersion));
        var auth = best.GetProperty("authentication");
        Assert.That(auth.GetProperty("deviceAuthorizationUrl").GetString(), Does.EndWith("/api/best/auth/device"));
        Assert.That(auth.GetProperty("tokenUrl").GetString(), Does.EndWith("/api/best/auth/token"));
        Assert.That(auth.GetProperty("note").GetString(), Is.EqualTo(SignInGuidance.Manifest), "the sign-in guidance, verbatim");
        var services = best.GetProperty("services");
        Assert.That(services.GetProperty("io.windlet.platform").GetProperty("http").GetProperty("endpoint").GetString(), Does.EndWith("/api/best/tenants"));
        Assert.That(services.GetProperty("io.windlet.public").GetProperty("authentication").GetProperty("type").GetString(), Is.EqualTo("none"));
        Assert.That(best.GetProperty("tenants").GetProperty("manifest").GetString(), Does.EndWith("/.well-known/best/{tenantId}"));
        var capabilities = best.GetProperty("capabilities").EnumerateArray().ToList();
        Assert.That(capabilities.Select(c => c.GetProperty("name").GetString()), Is.EqualTo(new[] { "io.best.agents.queries", "io.best.agents.events" }));
        Assert.That(capabilities.Select(c => c.GetProperty("service").GetString()), Is.All.EqualTo("io.windlet.public"), "the root's own capabilities sit on the public service");
        var events = capabilities[1];
        Assert.That(events.GetProperty("endpoints").EnumerateArray().Select(e => (e.GetProperty("method").GetString(), e.GetProperty("path").GetString())), Is.EqualTo(new[] { ("GET", "/events"), ("GET", "/events/stream") }),
            "the menu as it changes, with no credential, and a log that is always empty: the public surface tells no fact (spec#278)");
        Assert.That(events.GetProperty("push").GetProperty("sse").GetBoolean(), Is.True);
        Assert.That(events.GetProperty("description").GetString(), Does.Contain("no credential").And.Contain("never with its counts").And.Contain("no id"));
        foreach (var c in capabilities)
            Assert.That(c.GetProperty("description").GetString()!.Length, Is.LessThanOrEqualTo(500));
        foreach (var service in services.EnumerateObject())
            Assert.That(service.Value.GetProperty("description").GetString()!.Length, Is.LessThanOrEqualTo(500));
        Assert.That(services.GetProperty("io.windlet.platform").GetProperty("description").GetString(), Does.Contain("your group's own GPUs").And.Contain("by its card"),
            "it says what Windlet is now (spec#295)");
        Assert.That(services.GetProperty("io.windlet.public").GetProperty("description").GetString(), Does.Contain("before they approve an agent").And.Not.Contain("menu of sizes"));
    }

    // BEST, Discovery: an ETag and a Cache-Control other than no-store on the root manifest, and a 304 to a conditional
    // request. A tenant manifest can be read with a credential, and a URL can carry one: both stay no-store.
    [Test]
    public async Task The_root_manifest_is_cacheable_by_its_etag_and_a_tenant_manifest_is_not()
    {
        var first = await _http.GetAsync("/.well-known/best");
        var tag = first.Headers.ETag;
        Assert.That(tag, Is.Not.Null, "an ETag on the root manifest");
        Assert.That(first.Headers.CacheControl!.NoStore, Is.False);
        Assert.That(first.Headers.CacheControl.Private, Is.True, "one URL, two representations: only the client that asked keeps this one");
        Assert.That(first.Headers.CacheControl.MaxAge, Is.EqualTo(TimeSpan.FromMinutes(5)));
        Assert.That(first.Headers.Vary, Does.Contain("Accept"));

        var again = await _http.GetAsync("/.well-known/best");
        Assert.That(again.Headers.ETag, Is.EqualTo(tag), "the same document, the same tag");

        var conditional = new HttpRequestMessage(HttpMethod.Get, "/.well-known/best");
        conditional.Headers.IfNoneMatch.Add(tag!);
        var notModified = await _http.SendAsync(conditional);
        Assert.That(notModified.StatusCode, Is.EqualTo(HttpStatusCode.NotModified));
        Assert.That(notModified.Headers.ETag, Is.EqualTo(tag));
        Assert.That(await notModified.Content.ReadAsStringAsync(), Is.Empty);

        var stale = new HttpRequestMessage(HttpMethod.Get, "/.well-known/best");
        stale.Headers.TryAddWithoutValidation("If-None-Match", "\"not-this-one\", W/\"nor-this\"");
        Assert.That((await _http.SendAsync(stale)).StatusCode, Is.EqualTo(HttpStatusCode.OK), "a tag that is not the document's gets the document");

        var withQuery = await _http.GetAsync("/.well-known/best?access_token=x");
        Assert.That(withQuery.Headers.CacheControl!.NoStore, Is.True, "a credential may ride in a URL");
        Assert.That(withQuery.Headers.ETag, Is.Null);

        var browser = new HttpRequestMessage(HttpMethod.Get, "/.well-known/best");
        browser.Headers.TryAddWithoutValidation("Accept", "text/html");
        Assert.That((await _http.SendAsync(browser)).Headers.CacheControl!.NoStore, Is.True, "the page for people is not the manifest");

        var tenant = await _http.GetAsync("/.well-known/best/acme");
        Assert.That(tenant.Headers.CacheControl!.NoStore, Is.True, "a tenant manifest can be read with a credential");
        Assert.That(tenant.Headers.ETag, Is.Null);
    }

    // BEST 0.9.22 (spec#327): a service's and a capability's version are optional and nothing reads them; best.version is
    // the one version a manifest carries.
    [TestCase("/.well-known/best")]
    [TestCase("/.well-known/best/acme")]
    [TestCase("/.well-known/best/admin")]
    public async Task A_manifest_carries_the_protocol_version_once(string path)
    {
        var response = await _http.GetAsync(path);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), path);
        var best = (await Testbed.Json(response)).GetProperty("best");
        Assert.That(best.GetProperty("version").GetString(), Is.EqualTo(global::Windlet.Api.Controllers.BestController.BestVersion));
        foreach (var service in best.GetProperty("services").EnumerateObject())
            Assert.That(service.Value.TryGetProperty("version", out _), Is.False, $"{path}: service {service.Name}");
        foreach (var capability in best.GetProperty("capabilities").EnumerateArray())
            Assert.That(capability.TryGetProperty("version", out _), Is.False, $"{path}: capability {capability.GetProperty("name")}");
    }

    [Test]
    public async Task The_tenant_manifest_is_fully_resolved_and_declares_the_four_capabilities()
    {
        var best = (await Testbed.Json(await _http.GetAsync("/.well-known/best/acc-1"))).GetProperty("best");
        var raw = best.GetRawText();
        Assert.That(raw, Does.Not.Contain("{tenantId}"));
        Assert.That(best.TryGetProperty("tenants", out _), Is.False, "no tenants block of its own");
        var names = best.GetProperty("capabilities").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.That(names, Is.EquivalentTo(new[] { "io.best.agents.commands", "io.best.agents.queries", "io.best.agents.workflows", "io.best.agents.events" }));
        Assert.That(best.GetProperty("services").GetProperty("io.windlet.platform").GetProperty("http").GetProperty("endpoint").GetString(), Does.EndWith("/api/best/tenants/acc-1"));
        foreach (var c in best.GetProperty("capabilities").EnumerateArray())
        {
            var description = c.GetProperty("description").GetString()!;
            Assert.That(description.Length, Is.LessThanOrEqualTo(500));
            Assert.That(description, Does.Not.Contain("http").And.Not.Contain("X-Api-Key"), "manifest discipline: no mechanics in a description");
        }
        var events = best.GetProperty("capabilities").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "io.best.agents.events").GetProperty("description").GetString();
        Assert.That(events, Does.Contain("AccountChanged").And.Contain("NodeChanged (get-node)").And.Contain("OrderChanged (get-order)").And.Contain("StorageChanged (get-storage)").And.Contain("RegistrationChanged and AccountChanged (get-account;").And.Contain("WorkspaceChanged (list-workspace-members on a workspace, list-workspaces or list-invitations on yours)").And.Contain("TenantSettingSet: get-settings, get-registry").And.Contain("ModelProviderKey*: get-model-keys").And.Contain("on opening and each change").And.Contain("The log answers newest first"), "an agent learns the account's own change from the manifest (spec#246)");
    }

    [Test]
    public async Task A_browser_asking_for_html_gets_a_page_for_people_and_a_program_gets_the_manifest()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/.well-known/best");
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
        var page = await _http.SendAsync(request);
        Assert.That(page.Content.Headers.ContentType!.MediaType, Is.EqualTo("text/html"));
        Assert.That(await page.Content.ReadAsStringAsync(), Does.Contain("for AI assistants").And.Contain("https://windlet.test/activate"));

        using var curl = new HttpRequestMessage(HttpMethod.Get, "/.well-known/best");
        curl.Headers.Accept.ParseAdd("*/*");
        Assert.That((await _http.SendAsync(curl)).Content.Headers.ContentType!.MediaType, Is.EqualTo("application/json"));
    }

    [Test]
    public async Task The_public_surface_answers_the_menu_the_onboarding_facts_and_the_runtimes_without_a_credential()
    {
        var index = await Testbed.Json(await _http.GetAsync("/api/best/public"));
        Assert.That(index.GetProperty("service").GetString(), Is.EqualTo("io.windlet.public"));
        Assert.That(index.GetProperty("paths").GetProperty("events").GetString(), Does.EndWith("/api/best/public/events/stream"),
            "events is the stream, as on an account's surface, so a client that follows it hears the menu (spec#278)");

        var catalogue = await Testbed.Json(await _http.GetAsync("/api/best/public/queries"));
        var names = catalogue.GetProperty("queries").EnumerateArray().Select(q => q.GetProperty("schema").GetString()).ToList();
        Assert.That(names, Is.EquivalentTo(new[] { "get-menu", "get-onboarding-info", "get-runtimes" }), "nothing of an account is served here");

        var schema = await _http.GetAsync("/api/best/public/queries/get-menu/1.0");
        Assert.That(schema.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/schema+json"));
        Assert.That((await Testbed.Json(schema)).TryGetProperty("response", out _), Is.True);
        Assert.That((await Testbed.Json(schema)).TryGetProperty("workflows", out _), Is.False, "no recipe the anonymous caller could open");

        var bare = (await Testbed.Json(await _http.GetAsync("/api/best/public/queries/get-menu"))).GetProperty("sizes").EnumerateArray().First();
        Assert.That(bare.GetProperty("offered").GetBoolean(), Is.False, "no node holds a key: nothing is offered");

        // One node with a 32 GiB device, up and free: the sizes it meets are offered and available now.
        var operatorAccount = Guid.NewGuid().ToString();
        var (key, node, _) = await Testbed.NodeKeyFor(_factory, operatorAccount, "lab-m");
        using (var peer = _factory.WithKey(key))
        {
            var device = new
            {
                id = "gpu-0", name = "a test device", memory = new { total_bytes = 32L * 1024 * 1024 * 1024, free_bytes = 32L * 1024 * 1024 * 1024 },
                compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
            };
            var readings = await peer.PostAsync($"/api/best/tenants/{operatorAccount}/commands",
                Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = operatorAccount, Node = node, Contract = 2, Devices = new[] { device } }));
            Assert.That(readings.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Created), await readings.Content.ReadAsStringAsync());
            _factory.Market.Up(operatorAccount, node);
        }

        var menu = await Testbed.Json(await _http.GetAsync("/api/best/public/queries/get-menu"));
        Assert.That(menu.GetProperty("currency").GetString(), Is.EqualTo("EUR"));
        var sizes = menu.GetProperty("sizes").EnumerateArray().ToList();
        Assert.That(sizes.Select(s => s.GetProperty("name").GetString()), Is.EqualTo(new[] { "small", "medium", "large", "xlarge" }));
        var small = sizes[0];
        Assert.That(small.GetProperty("price_per_second").GetDouble(), Is.EqualTo(0.00004).Within(1e-9));
        Assert.That(small.GetProperty("memory_bytes").GetInt64(), Is.EqualTo(8L * 1024 * 1024 * 1024));
        Assert.That(small.GetProperty("compute").GetProperty("api").GetString(), Is.EqualTo("cuda"));
        Assert.That(small.GetProperty("host_memory_bytes").GetInt64(), Is.EqualTo(16L * 1024 * 1024 * 1024));
        Assert.That((small.GetProperty("offered").GetBoolean(), small.GetProperty("available_now").GetBoolean()), Is.EqualTo((false, false)), "a node that did not say how much host memory its jobs share gives no size with a floor");
        Assert.That(sizes[3].GetProperty("offered").GetBoolean(), Is.False, "no node holds 80 GiB");
        Assert.That(sizes[1].GetProperty("offered").GetBoolean(), Is.False, "medium's card is met, but the node did not say its jobs share medium's 24 GiB of host memory");

        async Task<List<JsonElement>> Sharing(long hostMemoryBytes)
        {
            using (var peer = _factory.WithKey(key))
            {
                var device = new
                {
                    id = "gpu-0", name = "a test device", memory = new { total_bytes = 34190917632L, free_bytes = 34190917632L },
                    compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
                };
                await peer.PostAsync($"/api/best/tenants/{operatorAccount}/commands",
                    Testbed.Envelope("report-readings", "ReportReadings", new { TenantId = operatorAccount, Node = node, Contract = 2, Devices = new[] { device }, HostMemoryBytes = hostMemoryBytes }));
            }
            return (await Testbed.Json(await _http.GetAsync("/api/best/public/queries/get-menu"))).GetProperty("sizes").EnumerateArray().ToList();
        }
        var giving = await Sharing(26L * 1024 * 1024 * 1024);
        Assert.That((giving[1].GetProperty("offered").GetBoolean(), giving[1].GetProperty("available_now").GetBoolean()), Is.EqualTo((true, true)), "its jobs share 26 GiB: medium's 24 fit");
        Assert.That((giving[0].GetProperty("offered").GetBoolean(), giving[0].GetProperty("available_now").GetBoolean()), Is.EqualTo((true, true)), "and small's 16");
        Assert.That(giving[2].GetProperty("offered").GetBoolean(), Is.False, "large's 28 GiB are not, though its 32 GB card is met");
        var thirty = await Sharing(30L * 1024 * 1024 * 1024);
        Assert.That(thirty[2].GetProperty("host_memory_bytes").GetInt64(), Is.EqualTo(28L * 1024 * 1024 * 1024));
        Assert.That((thirty[2].GetProperty("offered").GetBoolean(), thirty[2].GetProperty("available_now").GetBoolean()), Is.EqualTo((true, true)),
            "a 32 GB host gives its jobs 30 GiB at most, and a 32 GB card with them is large");
        Assert.That(thirty.Take(3).Select(s => s.GetProperty("free_share").GetDouble()), Is.EqualTo(new[] { 1.0, 1.0, 1.0 }), "its one card serves small, medium and large, and is free");
        Assert.That(thirty[3].GetProperty("free_share").ValueKind, Is.EqualTo(JsonValueKind.Null), "xlarge is not offered");
        Assert.That(thirty.Any(s => s.TryGetProperty("devices", out _) || s.TryGetProperty("devices_free", out _) || s.TryGetProperty("disk_most_bytes", out _)), Is.False, "the public menu never counts the platform's devices, nor says what a node's disk holds");
        Assert.That(thirty.Select(s => s.GetProperty("short_of").GetArrayLength()), Is.All.EqualTo(0), "a size with a free device, or none offered, is short of nothing");
        using (var person = _factory.WithSession(operatorAccount))
        {
            var signed = (await Testbed.Json(await person.GetAsync($"/api/best/tenants/{operatorAccount}/queries/get-menu"))).GetProperty("sizes").EnumerateArray().ToList();
            Assert.That((signed[2].GetProperty("devices").GetInt32(), signed[2].GetProperty("devices_free").GetInt32(), signed[2].GetProperty("free_share").GetDouble()), Is.EqualTo((1, 1, 1.0)), "signed in, the counts too");
            Assert.That(signed[2].GetProperty("disk_most_bytes").ValueKind, Is.EqualTo(JsonValueKind.Null), "a node that says no free disk leaves it unknown");
            Assert.That((signed[3].GetProperty("devices").GetInt32(), signed[3].GetProperty("devices_free").GetInt32()), Is.EqualTo((0, 0)));
        }
        _factory.Market.Readable = false;
        var blind = (await Testbed.Json(await _http.GetAsync("/api/best/public/queries/get-menu"))).GetProperty("sizes").EnumerateArray().First();
        Assert.That(blind.GetProperty("offered").GetBoolean(), Is.False, "an index that cannot answer offers nothing it did not see, and the menu still reads");
        _factory.Market.Readable = true;
        Assert.That(small.GetRawText(), Does.Not.Contain("gpu").And.Not.Contain("RTX"), "a size never names the hardware");

        var facts = await Testbed.Json(await _http.GetAsync("/api/best/public/queries/get-onboarding-info"));
        Assert.That(facts.GetProperty("keyModel").GetString(), Does.StartWith("several-keys"));
        Assert.That(facts.GetProperty("service").GetString(), Does.Contain("a group's own GPUs").And.Contain("by its card"), "what Windlet is now (spec#295)");
    }

    [Test]
    public async Task The_tenants_root_answers_the_account_a_key_opens_and_challenges_without_one()
    {
        var challenge = await _http.GetAsync("/api/best/tenants");
        Assert.That(challenge.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var error = await Testbed.Json(challenge);
        Assert.That(error.GetProperty("error").GetProperty("code").GetString(), Is.EqualTo("NO_API_KEY"));
        Assert.That(error.GetProperty("error").GetProperty("details").GetProperty("deviceAuthorizationUrl").GetString(), Does.EndWith("/api/best/auth/device"));

        var key = await Testbed.KeyFor(_factory, "acc-root");
        var root = await Testbed.Json(await _factory.WithKey(key).GetAsync("/api/best/tenants"));
        var tenant = root.GetProperty("tenants").EnumerateArray().Single();
        Assert.That(tenant.GetProperty("tenant_id").GetString(), Is.EqualTo("acc-root"));
        Assert.That(tenant.GetProperty("manifest").GetString(), Does.EndWith("/.well-known/best/acc-root"));
    }

    [Test]
    public async Task Nothing_an_agent_reads_says_a_job_is_ordered_by_a_size_alone()
    {
        var key = await Testbed.KeyFor(_factory, "acc-ordering");
        using var client = _factory.WithKey(key);
        var read = new List<string>
        {
            await client.GetStringAsync("/.well-known/best"),
            await client.GetStringAsync("/.well-known/best/acc-ordering"),
            await client.GetStringAsync("/api/best/tenants/acc-ordering/queries"),
            await client.GetStringAsync("/api/best/tenants/acc-ordering/queries/get-menu/1.0"),
            await client.GetStringAsync("/api/best/tenants/acc-ordering/queries/get-templates/1.0"),
            await client.GetStringAsync("/api/best/tenants/acc-ordering/queries/get-page-context?view=overview")
        };
        var index = await Testbed.Json(await client.GetAsync("/api/best/tenants/acc-ordering/workflows"));
        foreach (var w in index.GetProperty("workflows").EnumerateArray())
            read.Add(await client.GetStringAsync($"/api/best/tenants/acc-ordering/workflows/{w.GetProperty("id").GetString()}"));
        Assert.That(read, Has.None.Match(@"(?i)((ordered|order it|order a job) by (a )?size\b|on a size of the menu|for a size of the menu|choose a size from the menu|a job is ordered by a size|until (run-job|it) takes an offer|choose a size whose|pick a size that)"),
            "run-job takes a Model alone (spec#373)");

        var described = (await Testbed.Json(await client.GetAsync("/api/best/tenants/acc-ordering/commands/run-job/1.0"))).GetProperty("description").GetString()!;
        Assert.That(described, Does.Contain("Model").And.Contain("own cards"), "run-job orders one of the account's own cards by its model");
        Assert.That(described, Does.Not.Contain("Offer").And.Not.Contain("Filter").And.Not.Contain("MaxPricePerSecond").And.Not.Match(@"\bSize\b|\ba size\b"), "run-job names no retired field");

        var runAJob = await Testbed.Json(await client.GetAsync("/api/best/tenants/acc-ordering/workflows/io.windlet.workflows.run-a-job"));
        var pushAndRun = await Testbed.Json(await client.GetAsync("/api/best/tenants/acc-ordering/workflows/io.windlet.workflows.push-and-run-an-image"));
        foreach (var w in index.GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()!))
        {
            var steps = (await Testbed.Json(await client.GetAsync($"/api/best/tenants/acc-ordering/workflows/{w}"))).GetProperty("steps").EnumerateArray().ToList();
            var run = steps.Where(s => s.GetProperty("dataschema").GetString()!.Contains("/run-job/")).Select(s => s.GetProperty("guidance").GetString()!).ToList();
            Assert.That(run, Has.All.Match(@"\bModel\b|^As in io\.windlet\.workflows\.run-a-job"), $"{w}: a run-job step orders by Model or as run-a-job does");
            Assert.That(run, Has.None.Match(@"\b(Offer|Filter|MaxPricePerSecond|Size)\b"), $"{w}: a run-job step names no retired field (spec#373)");
        }
        foreach (var recipe in new[] { runAJob, pushAndRun })
        {
            var guidance = recipe.GetProperty("steps").EnumerateArray().Select(s => (Schema: s.GetProperty("dataschema").GetString()!.Split('/')[^2], Text: s.GetProperty("guidance").GetString()!)).ToList();
            Assert.That(guidance.Single(g => g.Schema == "run-job").Text, Does.Contain("Model").And.Contain("own"));
            Assert.That(guidance.Single(g => g.Schema == "get-menu").Text, Does.Contain("own_models").And.Not.Contain("filters"), "the menu step picks an own card, never an offer or a filter");
        }
    }

    [Test]
    public async Task The_upgrade_recipe_ends_on_the_nodes_so_an_agent_tells_which_are_held_draining_or_put_back()
    {
        var key = await Testbed.KeyFor(_factory, "acc-upgrades");
        using var client = _factory.WithKey(key);
        var recipe = await Testbed.Json(await client.GetAsync("/api/best/tenants/acc-upgrades/workflows/io.windlet.workflows.choose-how-your-nodes-upgrade"));
        var steps = recipe.GetProperty("steps").EnumerateArray().ToList();
        Assert.That(steps.Select(s => s.GetProperty("dataschema").GetString()!.Split('/')[^2]), Is.EqualTo(new[] { "get-settings", "set-setting", "get-settings", "get-nodes" }));
        Assert.That(steps[^1].GetProperty("guidance").GetString(), Does.Contain("held").And.Contain("draining").And.Contain("failed_build").And.Contain("install command"));
        Assert.That(steps[^1].GetProperty("guidance").GetString(), Does.Contain("not that the node is stuck now"), "a build put back once stays on the node's record after it upgrades past it");
        Assert.That(steps.Select(s => s.GetProperty("guidance").GetString()).Concat(Windlet.Services.Platform.TenantSettings.All.Select(d => d.Description)),
            Has.None.Match(@"\b[0-9a-f]{7,40}\b"), "an agent cannot order builds by their commits: what it tells comes from the fields it reads");
        foreach (var step in steps)
            Assert.That((await client.GetAsync(step.GetProperty("dataschema").GetString()!)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task The_account_surface_answers_for_itself_with_its_paths_and_recipes()
    {
        var key = await Testbed.KeyFor(_factory, "acc-index");
        using var client = _factory.WithKey(key);
        var index = await Testbed.Json(await client.GetAsync("/api/best/tenants/acc-index"));
        Assert.That(index.GetProperty("paths").GetProperty("events").GetString(), Does.EndWith("/api/best/tenants/acc-index/events/stream"));

        var workflows = await Testbed.Json(await client.GetAsync("/api/best/tenants/acc-index/workflows"));
        var ids = workflows.GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ToList();
        Assert.That(ids, Does.Contain("io.windlet.workflows.run-a-job").And.Contain("io.windlet.workflows.revoke-this-agent"));
        Assert.That(ids, Does.Not.Contain("io.windlet.workflows.connect-a-node"), "a recipe is published to the caller that can drive it: registering a node is the person's");
        using var person = _factory.WithSession("acc-index");
        var personSees = (await Testbed.Json(await person.GetAsync("/api/best/tenants/acc-index/workflows"))).GetProperty("workflows").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ToList();
        Assert.That(personSees, Does.Contain("io.windlet.workflows.connect-a-node"));

        var recipe = await Testbed.Json(await client.GetAsync("/api/best/tenants/acc-index/workflows/io.windlet.workflows.run-a-job"));
        var steps = recipe.GetProperty("steps").EnumerateArray().ToList();
        Assert.That(steps[0].GetProperty("kind").GetString(), Is.EqualTo("query"));
        Assert.That(steps[0].GetProperty("dataschema").GetString(), Does.EndWith("/queries/list-workspaces/1.0"), "where the person works comes first (spec#317)");
        Assert.That(steps[1].GetProperty("dataschema").GetString(), Does.EndWith("/queries/get-menu/1.0"));
        // The blind pass: every step resolves through its dataschema alone.
        foreach (var step in steps)
        {
            var url = step.GetProperty("dataschema").GetString()!;
            var doc = await client.GetAsync(url);
            Assert.That(doc.StatusCode, Is.EqualTo(HttpStatusCode.OK), url);
            Assert.That(doc.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/schema+json"));
            var json = await Testbed.Json(doc);
            Assert.That(json.TryGetProperty("x-scope", out _), Is.False, "the internal dialect stays behind the edge");
            if (step.GetProperty("kind").GetString() == "command") Assert.That(json.GetProperty("commandType").GetString(), Is.Not.Empty);
        }

        var missing = await client.GetAsync("/api/best/tenants/acc-index/workflows/io.windlet.workflows.get-menu");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await missing.Content.ReadAsStringAsync(), Does.Contain("is a QUERY"));
    }
}
