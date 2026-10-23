using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Api.Auth;
using Windlet.Api.Services;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

[TestFixture]
public class UnitTests
{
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
        Assert.That(BestWorkflowCatalogue.BuildRecipe("io.windlet.workflows.run-a-job", "https://h", s => s != "run-job"), Is.Null, "hidden with its command");
        Assert.That(BestWorkflowCatalogue.BuildIndex().Length, Is.EqualTo(3));
    }

    [Test]
    public void The_event_log_numbers_each_accounts_events_from_one_and_replays_after_an_id()
    {
        var log = new AccountEventLog();
        var a1 = log.Tell("a", "JobQueued", new JsonObject { ["order"] = "o1" }, "o1");
        var b1 = log.Tell("b", "JobQueued", new JsonObject { ["order"] = "o2" }, "o2");
        var a2 = log.Tell("a", "JobPlaced", new JsonObject { ["order"] = "o1" }, "o1");
        Assert.That((a1.Id, b1.Id, a2.Id), Is.EqualTo((1L, 1L, 2L)));
        Assert.That(a2.Envelope["id"]!.GetValue<string>(), Is.EqualTo("2"));
        Assert.That(log.Newest("a", 10).Select(e => e.Id), Is.EqualTo(new[] { 2L, 1L }));
        var subscription = log.OpenAsync("a", 1, CancellationToken.None).Result;
        Assert.That(subscription.Events.TryRead(out var replayed), Is.True);
        Assert.That(replayed!.Id, Is.EqualTo(2));
        log.Tell("a", "JobStarted", new JsonObject(), "o1");
        Assert.That(subscription.Events.TryRead(out var live) && live!.Id == 3, Is.True);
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
}
