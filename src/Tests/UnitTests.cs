using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Api.Auth;
using Windlet.Api.Services;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

[TestFixture]
public class UnitTests
{
    [Test]
    public void The_platform_names_the_sender_of_a_flow_it_carries_only_as_a_kind_and_an_id_a_component_records()
    {
        Assert.That(CommandSender.Parse("admin:admin-1"), Is.EqualTo(new CommandSender("admin-1", CommandSender.Admin)));
        Assert.That(CommandSender.Parse($"agent:{new string('a', CommandSender.IdMaxLength)}")?.Id, Has.Length.EqualTo(CommandSender.IdMaxLength));
        Assert.That(CommandSender.Parse($"agent:{new string('a', CommandSender.IdMaxLength + 1)}"), Is.Null, "a component refuses an id that long");
        Assert.That(CommandSender.Parse("root:admin-1"), Is.Null);
        Assert.That(CommandSender.Parse("admin: "), Is.Null);
    }

    [Test]
    public void A_user_code_is_eight_unambiguous_symbols_and_normalises_whatever_a_person_typed()
    {
        var code = UserCode.Mint();
        Assert.That(code, Has.Length.EqualTo(9));
        Assert.That(UserCode.IsValid(code), Is.True);
        Assert.That(UserCode.Normalize("cdfg-hjkm"), Is.EqualTo("CDFGHJKM"));
        Assert.That(UserCode.Normalize("CDFG HJKM"), Is.EqualTo("CDFGHJKM"));
        Assert.That(UserCode.IsValid("ABCD-EFGH"), Is.False, "vowels and ambiguous glyphs are not in the alphabet");
        Assert.That(UserCode.Format("CDFGHJKM"), Is.EqualTo("CDFG-HJKM"));
    }

    [Test]
    public void The_nearest_commands_are_named_for_a_guess()
    {
        var commands = new[] { "run-job", "stop-job", "register-node", "revoke-api-key", "report-facts" };
        Assert.That(NearestCommands.Of("start-job", commands), Does.Contain("run-job"));
        Assert.That(NearestCommands.Of("register-machine", commands), Does.Contain("register-node"));
        Assert.That(NearestCommands.Refusal("make-film", commands), Does.StartWith("There is no command 'make-film'."));
    }

    [Test]
    public void The_ledger_blocks_an_address_after_the_limit_of_refusals_in_a_row_and_a_success_resets_the_run()
    {
        var ledger = new AuthFailLedger(3, TimeSpan.FromMinutes(1));
        var now = DateTime.UtcNow;
        Assert.That(ledger.Record("1.1.1.1", true, now), Is.False);
        Assert.That(ledger.Record("1.1.1.1", false, now), Is.False);
        Assert.That(ledger.Record("1.1.1.1", true, now), Is.False);
        Assert.That(ledger.Record("1.1.1.1", true, now), Is.False);
        Assert.That(ledger.Record("1.1.1.1", true, now), Is.True, "the third refusal in a row blocks");
        Assert.That(ledger.BlockedFor("1.1.1.1", now), Is.Not.Null);
        Assert.That(ledger.BlockedFor("1.1.1.1", now.AddMinutes(2)), Is.Null);
        Assert.That(ledger.BlockedFor("2.2.2.2", now), Is.Null);
    }

    [Test]
    public void A_best_access_token_validates_only_signed_unexpired_and_with_its_secret()
    {
        var now = DateTimeOffset.UtcNow;
        var token = BestAccessToken.Issue("acc-1", TimeSpan.FromMinutes(5), "secret", now);
        Assert.That(BestAccessToken.TryValidate(token, "secret", now, out var tenant), Is.True);
        Assert.That(tenant, Is.EqualTo("acc-1"));
        Assert.That(BestAccessToken.TryValidate(token, "other", now, out _), Is.False);
        Assert.That(BestAccessToken.TryValidate(token, "secret", now.AddMinutes(6), out _), Is.False);
        Assert.That(BestAccessToken.TryValidate(token[..^2] + "zz", "secret", now, out _), Is.False);
    }

    [Test]
    public void Usage_bills_an_ended_order_from_its_metering_and_one_its_node_ended_after_its_start_costs_nothing()
    {
        var t0 = new DateTime(2026, 11, 4, 8, 0, 0, DateTimeKind.Utc);
        var finished = new Order
        {
            Id = "o1", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = t0, StartedAt = t0.AddSeconds(10), EndedAt = t0.AddSeconds(110),
            Phase = OrderPhases.Ended, Outcome = OrderOutcomes.Finished, MeteredSeconds = 100, BilledSeconds = 100, BilledMillionths = 100_000, MeteredCause = "job"
        };
        var lost = new Order
        {
            Id = "o2", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = t0, StartedAt = t0.AddSeconds(10), EndedAt = t0.AddSeconds(60),
            Phase = OrderPhases.Ended, Outcome = OrderOutcomes.Lost, MeteredSeconds = 50, BilledSeconds = 0, BilledMillionths = 0, MeteredCause = "node"
        };
        var own = new Order
        {
            Id = "o3", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = t0, StartedAt = t0.AddSeconds(100), NodeTenantId = "a",
            Phase = OrderPhases.Running, DeadlineSeconds = 600
        };
        var ownUsage = JsonSerializer.SerializeToElement(Views.Usage([own], null, t0.AddSeconds(200), t0.AddSeconds(200), 50, "EUR"), JsonSerializerOptions.Web);
        Assert.Multiple(() =>
        {
            Assert.That((ownUsage.GetProperty("jobs")[0].GetProperty("seconds").GetDouble(), ownUsage.GetProperty("jobs")[0].GetProperty("cost").GetDouble()), Is.EqualTo((100d, 0d)),
                "running on its own account's node: its seconds count and cost nothing (Windlet.Ui#173)");
            Assert.That(ownUsage.GetProperty("cap").GetProperty("spent").GetDouble(), Is.Zero);
            Assert.That(ownUsage.GetProperty("jobs")[0].GetProperty("held").GetDouble(), Is.Zero);
            Assert.That(Views.Billed(own, t0.AddSeconds(200)), Is.EqualTo((100d, 0d)));
        });
        var pulling = new Order
        {
            Id = "o5", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = t0, NodeTenantId = "a", Phase = OrderPhases.Pulling, DeadlineSeconds = 600
        };
        var pullingUsage = JsonSerializer.SerializeToElement(Views.Usage([pulling], null, t0.AddSeconds(200), t0.AddSeconds(200), 50, "EUR"), JsonSerializerOptions.Web);
        Assert.That(pullingUsage.GetProperty("cap").GetProperty("held").GetDouble(), Is.Zero, "placed on its own node and not started: it holds nothing of the cap");
        var byFilter = new Order
        {
            Id = "o4", AccountId = "a", Size = "cuda-24gb", Asked = "cuda-24gb", Offer = "rtx-4090", Image = "x", PricePerSecond = 0.0004, QueuedAt = t0, NodeTenantId = "a",
            Accepted = [new AcceptedOffer("rtx-4090", 0.0004, "RTX 4090", [])]
        };
        var receipt = JsonSerializer.SerializeToElement(Views.Receipt(byFilter), JsonSerializerOptions.Web);
        Assert.That((receipt.GetProperty("price_per_second").GetDouble(), receipt.GetProperty("accepted")[0].GetProperty("price_per_second").GetDouble()), Is.EqualTo((0d, 0d)),
            "placed on its own account's node, its receipt names no price (Windlet.Ui#173)");
        var usage = JsonSerializer.SerializeToElement(Views.Usage([finished, lost], null, t0.AddSeconds(200), t0.AddSeconds(200), 50, "EUR"), JsonSerializerOptions.Web);
        var jobs = usage.GetProperty("jobs").EnumerateArray().ToList();
        Assert.Multiple(() =>
        {
            Assert.That((jobs[0].GetProperty("seconds").GetDouble(), jobs[0].GetProperty("cost").GetDouble(), jobs[0].GetProperty("cause").GetString()), Is.EqualTo((100d, 0.1, "job")));
            Assert.That((jobs[1].GetProperty("seconds").GetDouble(), jobs[1].GetProperty("cost").GetDouble(), jobs[1].GetProperty("cause").GetString()), Is.EqualTo((0d, 0d, "node")),
                "its node ended it after its start: nothing billed");
            Assert.That(usage.GetProperty("cap").GetProperty("spent").GetDouble(), Is.EqualTo(0.1).Within(1e-9));
            Assert.That(usage.GetProperty("totals")[0].GetProperty("cost").GetDouble(), Is.EqualTo(0.1).Within(1e-9));
            Assert.That(Views.Billed(lost, t0.AddSeconds(200)), Is.EqualTo((0d, 0d)), "what get-job-stats bills reads the metering too");
        });

        var half = JsonSerializer.SerializeToElement(Views.Usage([finished], t0.AddSeconds(60), t0.AddSeconds(200), t0.AddSeconds(200), 50, "EUR"), JsonSerializerOptions.Web);
        var clipped = half.GetProperty("jobs").EnumerateArray().Single();
        Assert.That((clipped.GetProperty("seconds").GetDouble(), clipped.GetProperty("cost").GetDouble()), Is.EqualTo((50d, 0.05)), "a window cutting the run takes its share of the metering");

        var running = new Order { Id = "o4", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = t0, StartedAt = t0.AddSeconds(10), Phase = OrderPhases.Running, DeadlineSeconds = 300 };
        var free = new Order { Id = "o5", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = t0, StartedAt = t0.AddSeconds(10), Phase = OrderPhases.Running };
        var waiting = new Order { Id = "o6", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = t0, Phase = OrderPhases.Queued, DeadlineSeconds = 100 };
        var open = JsonSerializer.SerializeToElement(Views.Usage([running, free, waiting, finished], null, t0.AddSeconds(110), t0.AddSeconds(110), 50, "EUR"), JsonSerializerOptions.Web);
        var rows = open.GetProperty("jobs").EnumerateArray().ToDictionary(j => j.GetProperty("order").GetString()!, j => j.GetProperty("held").GetDouble());
        Assert.Multiple(() =>
        {
            Assert.That(rows["o4"], Is.EqualTo(0.2).Within(1e-9), "a running order holds the rest of its deadline: 200 s at its price");
            Assert.That(rows["o5"], Is.Zero, "one with no deadline holds nothing");
            Assert.That(rows["o1"], Is.Zero, "one that ended holds nothing");
            Assert.That(open.GetProperty("cap").GetProperty("held").GetDouble(), Is.EqualTo(0.3).Within(1e-9), "the cap's held is its rows' and what orders not yet started hold");
        });

        var before = new Order { Id = "o3", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = t0, StartedAt = t0.AddSeconds(10), EndedAt = t0.AddSeconds(30), Phase = OrderPhases.Ended, Outcome = OrderOutcomes.Finished };
        var unmetered = JsonSerializer.SerializeToElement(Views.Usage([before], null, t0.AddSeconds(200), t0.AddSeconds(200), 50, "EUR"), JsonSerializerOptions.Web).GetProperty("jobs")[0];
        Assert.That((unmetered.GetProperty("cost").GetDouble(), unmetered.GetProperty("cause").ValueKind), Is.EqualTo((0.02, JsonValueKind.Null)), "an order that ended before metering is billed as before");
    }

    [Test]
    public void Usage_bills_each_job_from_its_start_to_its_end_at_the_receipts_price_and_the_cap_counts_the_open_orders()
    {
        var t0 = new DateTime(2026, 10, 23, 8, 0, 0, DateTimeKind.Utc);
        var ended = new Order { Id = "o1", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = t0, StartedAt = t0.AddSeconds(10), EndedAt = t0.AddSeconds(110), Phase = OrderPhases.Ended, Outcome = OrderOutcomes.Finished, Job = "j1" };
        var running = new Order { Id = "o2", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.001, QueuedAt = t0, StartedAt = t0.AddSeconds(100), Phase = OrderPhases.Running, DeadlineSeconds = 300 };
        var queued = new Order { Id = "o3", AccountId = "a", Size = "small", Image = "x", PricePerSecond = 0.002, QueuedAt = t0, DeadlineSeconds = 100 };
        var usage = JsonSerializer.SerializeToElement(Views.Usage([ended, running, queued], null, t0.AddSeconds(200), t0.AddSeconds(200), 50, "EUR"), JsonSerializerOptions.Web);
        var jobs = usage.GetProperty("jobs").EnumerateArray().ToList();
        Assert.That(jobs, Has.Count.EqualTo(2));
        Assert.That(jobs[0].GetProperty("seconds").GetDouble(), Is.EqualTo(100));
        Assert.That(jobs[0].GetProperty("cost").GetDouble(), Is.EqualTo(0.1).Within(1e-9));
        Assert.That(jobs[1].GetProperty("running").GetBoolean(), Is.True);
        Assert.That(jobs[1].GetProperty("seconds").GetDouble(), Is.EqualTo(100));
        var cap = usage.GetProperty("cap");
        Assert.That(cap.GetProperty("spent").GetDouble(), Is.EqualTo(0.2).Within(1e-9));
        // o2 may still run 200 of its 300 seconds (0.2), o3 holds its whole deadline (0.2).
        Assert.That(cap.GetProperty("held").GetDouble(), Is.EqualTo(0.4).Within(1e-9));

        var clipped = JsonSerializer.SerializeToElement(Views.Usage([ended], t0.AddSeconds(60), t0.AddSeconds(200), t0.AddSeconds(200), 50, "EUR"), JsonSerializerOptions.Web);
        Assert.That(clipped.GetProperty("jobs").EnumerateArray().Single().GetProperty("seconds").GetDouble(), Is.EqualTo(50), "clipped to the window");

        // A window reaching into the future bills a running job up to now, never past it.
        var future = JsonSerializer.SerializeToElement(Views.Usage([running], null, t0.AddHours(5), t0.AddSeconds(200), 50, "EUR"), JsonSerializerOptions.Web);
        Assert.That(future.GetProperty("jobs").EnumerateArray().Single().GetProperty("seconds").GetDouble(), Is.EqualTo(100));
        Assert.That(future.GetProperty("cap").GetProperty("spent").GetDouble(), Is.EqualTo(0.1).Within(1e-9));
    }

    [Test]
    public void The_recipes_cross_link_their_commands_and_queries_and_every_step_is_a_live_operation()
    {
        Assert.That(BestWorkflowCatalogue.WorkflowsByCommand["run-job"], Does.Contain("io.windlet.workflows.run-a-job"));
        Assert.That(BestWorkflowCatalogue.WorkflowsByQuery["get-menu"], Does.Contain("io.windlet.workflows.run-a-job"));
        var recipe = JsonSerializer.SerializeToElement(BestWorkflowCatalogue.BuildRecipe("io.windlet.workflows.run-a-job", "https://h/api/best/tenants/t")!, JsonSerializerOptions.Web);
        var steps = recipe.GetProperty("steps").EnumerateArray().ToList();
        Assert.That(steps.All(s => s.GetProperty("dataschema").GetString()!.StartsWith("https://h/api/best/tenants/t/")), Is.True);
        Assert.That(BestWorkflowCatalogue.BuildRecipe("io.windlet.workflows.run-a-job", "https://h", (_, s) => s != "run-job"), Is.Null, "hidden with its command");
        Assert.That(BestWorkflowCatalogue.BuildRecipe("io.windlet.workflows.run-a-job", "https://h", (k, s) => k != "query" || s != "get-order"), Is.Null, "and with a query this host does not answer");
        Assert.That(BestWorkflowCatalogue.WorkflowsByQuery["get-order"], Is.SupersetOf(new[] { "io.windlet.workflows.run-a-job", "io.windlet.workflows.train-on-your-data", "io.windlet.workflows.push-and-run-an-image", "io.windlet.workflows.run-a-model", "io.windlet.workflows.serve-a-model" }), "every recipe that follows one order reads it by its id");
        Assert.That(BestWorkflowCatalogue.WorkflowsByQuery.ContainsKey("get-orders"), Is.False);
        foreach (var id in BestWorkflowCatalogue.WorkflowsByQuery["get-order"])
        {
            var followed = JsonSerializer.SerializeToElement(BestWorkflowCatalogue.BuildRecipe(id, "https://h")!, JsonSerializerOptions.Web);
            Assert.That(followed.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("guidance").GetString()), Has.None.Contains("get-orders"), $"{id} follows its one order by its id, never through the list");
        }
        Assert.That(BestWorkflowCatalogue.BuildIndex().Length, Is.EqualTo(31), "twenty-three on an account's lane, eight on the admin lane");
        Assert.That(BestWorkflowCatalogue.WorkflowsByCommand["set-platform-setting"], Is.EquivalentTo(new[] { "io.windlet.workflows.change-a-platform-setting" }));
        Assert.That(BestWorkflowCatalogue.WorkflowsByQuery["get-fleet-node"], Is.EquivalentTo(new[] { "io.windlet.workflows.onboard-a-node", "io.windlet.workflows.take-a-node-off-the-market" }));
        Assert.That(BestWorkflowCatalogue.WorkflowsByCommand["revoke-admin-key"], Is.EqualTo(new[] { "io.windlet.workflows.revoke-this-admin-agent" }));
    }

    [Test]
    public void Renting_on_the_teams_own_cloud_keeps_the_credential_with_the_agent_and_ends_with_the_machine_given_back()
    {
        const string id = "io.windlet.workflows.rent-a-machine-on-your-cloud";
        var recipe = JsonSerializer.SerializeToElement(BestWorkflowCatalogue.BuildRecipe(id, "https://h")!, JsonSerializerOptions.Web);
        var steps = recipe.GetProperty("steps").EnumerateArray().ToList();
        var description = recipe.GetProperty("description").GetString()!;
        Assert.Multiple(() =>
        {
            Assert.That(steps.Select(s => s.GetProperty("dataschema").GetString()!.Split('/')[^2]),
                Is.EqualTo(new[] { "list-workspaces", "get-nodes", "onboard-node", "get-node", "get-menu", "close-node", "get-node", "retire-node" }),
                "what an earlier conversation left first, and the machine given back last");
            Assert.That(steps.Any(s => s.TryGetProperty("optional", out _)), Is.False, "giving the machine back is no optional step: it is charged until deleted");
            Assert.That(description, Does.Contain("never holds that credential").And.Contain("never send the credential or the startup script to Windlet"), "the credential stays with the team's agent (Windlet.Ui#203)");
            Assert.That(description, Does.Contain("price per hour").And.Contain("charged until deleted").And.Contain("go-ahead"), "the person hears the provider's price before a machine is made");
            Assert.That(description, Does.Contain("hostname"), "a later conversation finds the machine by the node's name");
            Assert.That(steps[^1].GetProperty("guidance").GetString(), Does.Contain("delete the machine, not shut it down").And.Contain("volumes"));
            string Said(int step) => steps[step].GetProperty("guidance").GetString()!;
            Assert.That(Said(1), Does.Contain("onboarding, open or closed").And.Contain("one still onboarding takes no close-node").And.Contain("once its workloads have ended"), "a closed node's machine is charged too, close-node refuses a node that is not open, and retire-node one with a live order");
            Assert.That(Said(2), Does.Contain("at most 63 characters and not ending in a hyphen"), "onboard-node takes names no provider takes as a hostname");
            Assert.That(Said(2), Does.Contain("checks neither the driver nor the NVIDIA runtime"), "as the installer does");
            Assert.That(Said(3), Does.Contain("status is open and state is up").And.Contain("retire-node when the person gives up").And.Contain("no working NVIDIA driver"), "run-job refuses a card until its node's readings are heard");
            Assert.That(Said(4), Does.Contain("devices_free").And.Contain("split by MIG with no instance made").And.Not.Contain("no working NVIDIA driver"), "a node with no driver never starts, so one up with no card has a driver that shows none, or a card in MIG mode with no instance");
            Assert.That(Said(6), Does.Contain("phase ended").And.Not.Contain("no workload"), "get-node lists a node's ended orders too, so none listed never comes");
            Assert.That(Windlet.Services.Console.WindletConsole.NotForThePage, Does.Contain(id), "the page's Console holds no provider credential");
            Assert.That(BestWorkflowCatalogue.BuildRecipe(id, "https://h", (_, s) => s != "onboard-node"), Is.Null, "hidden where onboard-node is");
            Assert.That(Said(0), Does.Contain("anyone in it brings a machine of their own on").And.Contain("closes and retires only the machines they brought on").And.Contain("say so before renting anything").And.Contain("/api/best/tenants/{workspace_id}"), "where the machine goes comes first, and who may manage it after (Windlet.Ui#208, Windlet.Ui#223)");
            Assert.That(Said(2), Does.Contain("the cheapest of them first").And.Contain("never a default"), "the provider is paid for the whole machine: the cheapest that meets needs is offered first (Windlet.Ui#207)");
            Assert.That(Said(2), Does.Contain("microsoft-dsvm:ubuntu-hpc:2404").And.Contain("Azure's is 30 GB"), "an image with the driver, Docker and the NVIDIA runtime, and a system volume that holds disk_gib (Windlet.Ui#287)");
            Assert.That(Said(2), Does.Contain("GPU quota").And.Contain("az quota create").And.Contain("support ticket"), "quota is checked before anything is made (Windlet.Ui#287)");
            Assert.That(Said(2), Does.Contain("AllocationFailed").And.Contain("every ten minutes").And.Contain("send onboard-node again with the same name"), "a capacity refusal is retried, with a new script past expires_at (Windlet.Ui#287)");
            Assert.That(Said(2), Does.Contain("no inbound port open").And.Contain("resource group of its own"), "the node only dials out, and all it brings is deleted at once (Windlet.Ui#287)");
            Assert.That(Said(2), Does.Contain("best-cli 0.4.0 or later").And.Contain("--yes").And.Contain("--field answer.startup_script --out").And.Contain("a new file name each time").And.Contain("on Windows the file takes its folder's permissions"), "best-cli keeps the script out of any output, from the release that has it, with the confirmation a script gives and a new file for each try (Windlet.Ui#286)");
            Assert.That(steps[^1].GetProperty("guidance").GetString(), Does.Contain("network card, address and network").And.Contain("resource group"), "everything the machine brought is deleted (Windlet.Ui#287)");
        });
    }

    [Test]
    public void The_recipes_that_follow_a_job_state_the_training_line_the_page_charts()
    {
        Assert.That(BestWorkflowCatalogue.TrainingPrefix, Is.EqualTo("windlet-training/1 "), "the page reads this prefix: a change is a new version of the line, never an edit of this one");
        foreach (var id in new[] { "io.windlet.workflows.run-a-job", "io.windlet.workflows.push-and-run-an-image", "io.windlet.workflows.train-on-your-data" })
        {
            var recipe = JsonSerializer.SerializeToElement(BestWorkflowCatalogue.BuildRecipe(id, "https://h")!, JsonSerializerOptions.Web);
            var logs = recipe.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("dataschema").GetString()!.Contains("/get-job-logs/")).GetProperty("guidance").GetString()!;
            Assert.That(logs, Does.Contain("exactly windlet-training/1 and one JSON object").And.Contain("windlet-training/1 {\"step\": 100").And.Contain("val_loss").And.Contain("starts with a letter, at most 32 characters").And.Contain("first 12"), id);
        }
    }

    [Test]
    public void A_change_stream_message_is_read_as_the_accounts_event_with_its_offset_as_its_id_and_anyone_elses_is_dropped()
    {
        static RabbitMQ.Client.Events.BasicDeliverEventArgs Delivery(string body, long? offset)
        {
            var properties = new RabbitMQ.Client.BasicProperties { Headers = new Dictionary<string, object?>() };
            if (offset is { } o) properties.Headers["x-stream-offset"] = o;
            return new RabbitMQ.Client.Events.BasicDeliverEventArgs("c", 1, false, "", "windlet-changes", properties, System.Text.Encoding.UTF8.GetBytes(body));
        }
        const string message = "{\"tenantId\":\"Acc-1\",\"event\":{\"specversion\":\"1.0\",\"id\":\"evento-7\",\"type\":\"JobQueued\",\"source\":\"io.windlet.platform\",\"correlationid\":\"o1\",\"data\":{\"order\":\"o1\"}}}";

        var told = Bus.RabbitMq.StreamEventFeed.Read(Delivery(message, 42), "acc-1");
        Assert.That(told, Is.Not.Null);
        Assert.That(told!.Id, Is.EqualTo(42));
        Assert.That(told.Envelope["id"]!.GetValue<string>(), Is.EqualTo("42"), "the id a reader resumes from is the stream's offset");
        Assert.That(told.Envelope["type"]!.GetValue<string>(), Is.EqualTo("JobQueued"));
        Assert.That(Bus.RabbitMq.StreamEventFeed.Read(Delivery(message, 42), "acc-2"), Is.Null, "the broker's filter is approximate: another account's is dropped here");
        Assert.That(Bus.RabbitMq.StreamEventFeed.Read(Delivery(message, null), "acc-1"), Is.Null, "no offset, no place to resume from");
        Assert.That(Bus.RabbitMq.StreamEventFeed.Read(Delivery("not json", 1), "acc-1"), Is.Null);
        Assert.That(Bus.RabbitMq.StreamEventFeed.Read(Delivery("{\"tenantId\":\"acc-1\"}", 1), "acc-1"), Is.Null, "no event, nothing to tell");
    }

    private static Windlet.Contracts.ToldEvent OnStream(long at) => new(at, new System.Text.Json.Nodes.JsonObject { ["id"] = at.ToString() });

    private static Task<IReadOnlyList<Windlet.Contracts.ToldEvent>> ToTheEnd(System.Threading.Channels.Channel<Windlet.Contracts.ToldEvent> sent, long end, int limit = 50, Func<System.Text.Json.Nodes.JsonObject, bool>? where = null, double longestSeconds = 20) =>
        Bus.RabbitMq.StreamEventFeed.ToTheEndAsync(sent.Reader, end, limit, where, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(longestSeconds), CancellationToken.None);

    [Test]
    public async Task A_read_of_the_newest_events_waits_through_silence_until_it_reaches_the_end_of_the_stream()
    {
        var sent = System.Threading.Channels.Channel.CreateUnbounded<Windlet.Contracts.ToldEvent>();
        var read = ToTheEnd(sent, end: 9);
        await sent.Writer.WriteAsync(OnStream(1));
        await Task.Delay(1000);
        Assert.That(read.IsCompleted, Is.False, "a second of silence, far longer than the wait after the end, is the broker still scanning");
        await sent.Writer.WriteAsync(OnStream(5));
        await sent.Writer.WriteAsync(OnStream(9));
        await sent.Writer.WriteAsync(OnStream(10));
        Assert.That((await read).Select(t => t.Id), Is.EqualTo(new long[] { 10, 9, 5, 1 }), "newest first, with the rest of the last chunk");
    }

    [Test]
    public async Task A_read_of_the_newest_events_that_cannot_reach_the_end_says_so_rather_than_answer_as_if_the_account_were_quiet()
    {
        var late = System.Threading.Channels.Channel.CreateUnbounded<Windlet.Contracts.ToldEvent>();
        await late.Writer.WriteAsync(OnStream(1));
        await Assert.ThatAsync(() => ToTheEnd(late, end: 9, longestSeconds: 0.5), Throws.TypeOf<Windlet.Contracts.EventsNotReadException>());

        var closed = System.Threading.Channels.Channel.CreateUnbounded<Windlet.Contracts.ToldEvent>();
        await closed.Writer.WriteAsync(OnStream(1));
        closed.Writer.Complete();
        await Assert.ThatAsync(() => ToTheEnd(closed, end: 9), Throws.TypeOf<Windlet.Contracts.EventsNotReadException>());
    }

    [Test]
    public async Task A_read_of_the_newest_events_stops_soon_after_the_end_however_busy_the_stream_stays()
    {
        var sent = System.Threading.Channels.Channel.CreateUnbounded<Windlet.Contracts.ToldEvent>();
        using var stop = new CancellationTokenSource();
        var writing = Task.Run(async () =>
        {
            for (long at = 1; !stop.IsCancellationRequested; at++)
            {
                await sent.Writer.WriteAsync(OnStream(at));
                await Task.Delay(20);
            }
        });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await ToTheEnd(sent, end: 3);
        stop.Cancel();
        await writing;
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "messages arriving more often than the wait do not hold the read open for its longest");
    }

    [Test]
    public async Task A_read_of_the_newest_events_ends_when_another_accounts_message_marks_the_end_and_answers_only_what_it_accepts()
    {
        var sent = System.Threading.Channels.Channel.CreateUnbounded<Windlet.Contracts.ToldEvent>();
        foreach (var at in new long[] { 1, 2, 3, 9 }) await sent.Writer.WriteAsync(OnStream(at));
        var read = await ToTheEnd(sent, end: 9, limit: 2, where: e => e["id"]!.GetValue<string>() != "9");
        Assert.That(read.Select(t => t.Id), Is.EqualTo(new long[] { 3, 2 }), "the end is reached by a message it does not keep, and the page is cut after the filter");
    }

    [Test]
    public void A_served_schema_hides_the_internal_dialect_and_stamps_the_command_type()
    {
        var served = JsonNode.Parse(ServedSchema.Command("{\"title\":\"RunJob\",\"x-scope\":\"tenant\",\"x-source\":\"platform\",\"type\":\"object\"}", "run-job", BestWorkflowCatalogue.WorkflowsByCommand)) as JsonObject;
        Assert.That(served!["x-scope"], Is.Null);
        Assert.That(served["commandType"]!.GetValue<string>(), Is.EqualTo("RunJob"));
        Assert.That(served["workflows"], Is.Not.Null);
        Assert.That(ServedSchema.CommandType(null, "report-facts"), Is.EqualTo("ReportFacts"));
    }

    [Test]
    public void A_command_schema_is_read_and_built_once_and_still_refuses_what_breaks_its_pattern()
    {
        var schemas = new CountingSchemaProvider("{\"type\":\"object\",\"properties\":{\"node\":{\"type\":\"string\",\"pattern\":\"^[a-z0-9-]+$\"}}}");
        var validator = new AltPayloadValidator(new ResourceElements(), schemas);

        for (var i = 0; i < 3; i++)
            Assert.That(validator.Validate("report-readings/1.0", "{\"node\":\"verda-a6000-1\"}").IsValid, Is.True);
        var refused = validator.Validate("report-readings/1.0", "{\"node\":\"Not A Name\"}");

        Assert.That(refused.IsValid, Is.False);
        Assert.That(refused.ErrorMessages, Does.Contain("/node"));
        Assert.That(schemas.Reads, Is.EqualTo(1), "every command built its schema anew, and each build compiled its patterns again");
    }

    private sealed class CountingSchemaProvider(string schema) : ISchemaProvider
    {
        public int Reads { get; private set; }

        public string GetSchema(string name, string version)
        {
            Reads++;
            return schema;
        }

        public IEnumerable<SchemaInfo> GetAvailableSchemas() => [];
    }
}
