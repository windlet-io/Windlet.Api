using System.Net;
using System.Text.Json;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

namespace Windlet.Tests;

/// <summary>
/// Training runs side by side (Windlet.Ui#212): get-training-runs answers, for the orders named or the account's last finished runs of
/// templates with measures, each run's template arguments as it ran, its name, its training series and its lowest val_loss, so two runs
/// at different learning rates compare on one chart. Another account's order is not read.
/// </summary>
[TestFixture]
public class TrainingRunTests
{
    private WindletServerFactory _factory = null!;
    private string _account = null!;
    private HttpClient _agent = null!;
    private StackCatalogue _catalogue = null!;
    private OrderTemplate _couch = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _account = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _account));
        _catalogue = StackCatalogue.Load(Testbed.StacksPath());
        _couch = _catalogue.Templates.Single(t => t.Name == "couch");
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private string[] Couch(string flag, string value) => _couch.Args.Select((a, i) => i > 0 && _couch.Args[i - 1] == flag ? value : a).ToArray();

    private async Task<string> Run(string account, string image, string[] args, string? lines, int minutesAgo = 0, bool ended = true, string outcome = OrderOutcomes.Finished)
    {
        var (id, at) = (Guid.NewGuid().ToString(), DateTime.UtcNow.AddMinutes(-minutesAgo));
        _factory.Market.Seed(new Order
        {
            Id = id, AccountId = account, Size = "own", Image = image, Args = args, Currency = "EUR",
            Phase = ended ? OrderPhases.Ended : OrderPhases.Running, Outcome = ended ? outcome : null,
            QueuedAt = at.AddMinutes(-5), EndedAt = ended ? at : null
        });
        if (lines is not null)
            await _factory.Telemetry.PublishAsync(new JobLogs(account, id, [new LogChunk(0, "out", at, lines, 0, true)]));
        return id;
    }

    private static string Line(int step, double loss, double? valLoss = null) =>
        "windlet-training/1 " + JsonSerializer.Serialize(valLoss is { } v ? new Dictionary<string, object> { ["step"] = step, ["loss"] = loss, ["val_loss"] = v } : new Dictionary<string, object> { ["step"] = step, ["loss"] = loss }) + "\n";

    private async Task<HttpResponseMessage> Ask(string query = "") => await _agent.GetAsync($"/api/best/tenants/{_account}/queries/get-training-runs{query}");

    private async Task<JsonElement[]> Runs(string query = "")
    {
        var response = await Ask(query);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        return (await Testbed.Json(response)).GetProperty("runs").EnumerateArray().ToArray();
    }

    [Test]
    public async Task Two_runs_at_different_learning_rates_read_with_their_arguments_series_and_best()
    {
        var slow = await Run(_account, _couch.Image, Couch("--learning-rate", "0.001"), Line(0, 4.2, 4.3) + Line(100, 2.0, 2.1) + Line(200, 1.5, 1.9) + Line(300, 1.2, 2.0), minutesAgo: 10);
        var fast = await Run(_account, _couch.Image, Couch("--learning-rate", "0.003"),
            "loading\n" + Line(100, 1.8) + "windlet-training/1 {\"step\": 100, \"val_loss\": 1.95, \"Bad\": 1, \"note\": \"x\"}\n" + Line(0, 4.1, 4.2) + "windlet-training/1 {\"step\": -1, \"loss\": 9}\nwindlet-training/1 {\"loss\": 9}\nwindlet-training/1 {\"step\": 300, \"loss\": \n");

        var runs = await Runs($"?orders={fast},{slow}");

        Assert.That(runs.Select(r => r.GetProperty("order").GetString()), Is.EqualTo(new[] { fast, slow }), "in the order named");
        var rate = (JsonElement run) => run.GetProperty("arguments").EnumerateArray().Single(a => a.GetProperty("flag").GetString() == "--learning-rate");
        Assert.That(rate(runs[0]).GetProperty("title").GetString(), Is.EqualTo("Learning rate"));
        Assert.That(rate(runs[0]).GetProperty("value").GetString(), Is.EqualTo("0.003"));
        Assert.That(rate(runs[1]).GetProperty("value").GetString(), Is.EqualTo("0.001"));
        Assert.That(runs[0].GetProperty("arguments").GetArrayLength(), Is.EqualTo(_couch.Arguments!.Length), "every argument of its template, set or not");
        Assert.That(runs[0].GetProperty("template").GetString(), Is.EqualTo("couch"));
        Assert.That(runs[0].GetProperty("name").GetString(), Is.EqualTo("shakespeare.txt · Learning rate 0.003"));
        Assert.That(runs[1].GetProperty("name").GetString(), Is.EqualTo("shakespeare.txt"), "as the template ran it");

        var points = runs[0].GetProperty("points").EnumerateArray().ToArray();
        Assert.That(points.Select(p => p.GetProperty("step").GetInt64()), Is.EqualTo(new long[] { 0, 100 }), "in step order, a bad line skipped");
        var merged = points[1].GetProperty("values");
        Assert.That((merged.GetProperty("loss").GetDouble(), merged.GetProperty("val_loss").GetDouble()), Is.EqualTo((1.8, 1.95)), "one step's two lines read as one point");
        Assert.That(merged.EnumerateObject().Select(m => m.Name), Is.EquivalentTo(new[] { "loss", "val_loss" }), "only finite numbers of a measure's name");
        Assert.That(runs[0].GetProperty("cut").GetBoolean(), Is.False);
        Assert.That((runs[0].GetProperty("best").GetProperty("step").GetInt64(), runs[0].GetProperty("best").GetProperty("value").GetDouble()), Is.EqualTo((100L, 1.95)));
        Assert.That((runs[1].GetProperty("best").GetProperty("step").GetInt64(), runs[1].GetProperty("best").GetProperty("value").GetDouble()), Is.EqualTo((200L, 1.9)), "its lowest, not its last");
        Assert.That(runs[1].GetProperty("points").GetArrayLength(), Is.EqualTo(4));
    }

    [Test]
    public async Task Without_orders_it_lists_the_last_finished_runs_of_templates_with_measures()
    {
        var older = await Run(_account, _couch.Image, _couch.Args, Line(0, 4), minutesAgo: 30);
        var earlierBuild = await Run(_account, _couch.Image.Split('@')[0] + "@sha256:" + new string('0', 64), _couch.Args, null, minutesAgo: 20);
        var bugs = _catalogue.Templates.Single(t => t.Name == "planted-bugs");
        var other = await Run(_account, bugs.Image, bugs.Args, null, minutesAgo: 10);
        await Run(_account, _catalogue.Templates.Single(t => t.Name == "hello").Image, ["echo", "hello"], null, minutesAgo: 5);
        await Run(_account, _couch.Image, _couch.Args, Line(0, 4), ended: false);
        await Run(Guid.NewGuid().ToString(), _couch.Image, _couch.Args, Line(0, 4));

        Assert.That((await Runs()).Select(r => r.GetProperty("order").GetString()), Is.EqualTo(new[] { other, earlierBuild, older }), "newest first; no running run, no template without measures, none of another account");
        Assert.That((await Runs("?template=couch")).Select(r => r.GetProperty("order").GetString()), Is.EqualTo(new[] { earlierBuild, older }), "an earlier build is read by its template");
        Assert.That(await Runs("?limit=1"), Has.Length.EqualTo(1));
        var none = (await Runs("?template=couch")).Single(r => r.GetProperty("order").GetString() == earlierBuild);
        Assert.That((none.GetProperty("points").GetArrayLength(), none.GetProperty("best").ValueKind), Is.EqualTo((0, JsonValueKind.Null)), "a run whose lines are gone reads no points");
    }

    [Test]
    public async Task Another_accounts_run_is_not_read_and_a_bad_list_is_refused()
    {
        var theirs = await Run(Guid.NewGuid().ToString(), _couch.Image, _couch.Args, Line(0, 4));
        var mine = await Run(_account, _couch.Image, _couch.Args, Line(0, 4));

        var refused = await Ask($"?orders={mine},{theirs}");
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("ORDER_NOT_FOUND").And.Contain(theirs));

        foreach (var list in new[] { $"{mine},{mine}", $"{mine},,", string.Join(',', Enumerable.Range(0, TrainingRunQueries.OrdersMax + 1).Select(_ => Guid.NewGuid())) })
            Assert.That((await Ask($"?orders={list}")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), list);
    }

    [Test]
    public async Task The_listing_holds_runs_that_finished_or_were_stopped_and_refuses_what_it_cannot_answer()
    {
        var stopped = await Run(_account, _couch.Image, _couch.Args, Line(0, 4), minutesAgo: 3, outcome: OrderOutcomes.Stopped);
        foreach (var outcome in new[] { OrderOutcomes.Failed, OrderOutcomes.Lost })
            await Run(_account, _couch.Image, _couch.Args, null, minutesAgo: 1, outcome: outcome);

        Assert.That((await Runs()).Select(r => r.GetProperty("order").GetString()), Is.EqualTo(new[] { stopped }), "no failed or lost run");

        foreach (var query in new[] { "?orders=", "?orders=%20", $"?orders={stopped}&template=couch", $"?orders={stopped}&limit=2", "?template=couhc", "?template=hello" })
        {
            var refused = await Ask(query);
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), query);
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("INVALID_PARAMETER"), query);
        }
    }

    [Test]
    public async Task An_unreadable_store_is_said_so()
    {
        var mine = await Run(_account, _couch.Image, _couch.Args, Line(0, 4));
        _factory.Telemetry.Readable = false;

        foreach (var query in new[] { "", $"?orders={mine}" })
            Assert.That((await Ask(query)).StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), query);
    }

    [Test, NonParallelizable]
    public async Task A_long_series_is_read_page_by_page_cut_at_its_pages_and_thinned_with_its_best_from_every_point()
    {
        var pieces = TrainingRunQueries.PieceLimit;
        try
        {
            TrainingRunQueries.PieceLimit = 2;
            var steps = TrainingRunQueries.PagesRead * TrainingRunQueries.PieceLimit;
            var (id, at) = (Guid.NewGuid().ToString(), DateTime.UtcNow);
            _factory.Market.Seed(new Order { Id = id, AccountId = _account, Size = "own", Image = _couch.Image, Args = _couch.Args, Currency = "EUR", Phase = OrderPhases.Ended, Outcome = OrderOutcomes.Finished, QueuedAt = at.AddMinutes(-5), EndedAt = at });
            await _factory.Telemetry.PublishAsync(new JobLogs(_account, id, Enumerable.Range(0, steps + 1).Select(i => new LogChunk(i, "out", at, Line(i, 2, i == steps - 1 ? 0.5 : i == steps ? 0.1 : 3), 0, i == steps)).ToList()));

            var run = (await Runs($"?orders={id}")).Single();

            Assert.That(run.GetProperty("cut").GetBoolean(), Is.True, "a piece past its pages is left unread");
            Assert.That(run.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("step").GetInt64()), Is.EqualTo(Enumerable.Range(0, steps).Select(i => (long)i)), "every page read in turn");
            Assert.That(run.GetProperty("best").GetProperty("value").GetDouble(), Is.EqualTo(0.5), "the lowest of the steps read");

            TrainingRunQueries.PieceLimit = 2000;
            var whole = (await Runs($"?orders={id}")).Single();
            Assert.That((whole.GetProperty("cut").GetBoolean(), whole.GetProperty("points").GetArrayLength()), Is.EqualTo((false, steps + 1)));

            TrainingRunQueries.PieceLimit = 2;
            var exact = Guid.NewGuid().ToString();
            _factory.Market.Seed(new Order { Id = exact, AccountId = _account, Size = "own", Image = _couch.Image, Args = _couch.Args, Currency = "EUR", Phase = OrderPhases.Ended, Outcome = OrderOutcomes.Finished, QueuedAt = at.AddMinutes(-5), EndedAt = at });
            await _factory.Telemetry.PublishAsync(new JobLogs(_account, exact, Enumerable.Range(0, steps).Select(i => new LogChunk(i, "out", at, Line(i, 2, 3), 0, i == steps - 1)).ToList()));
            var full = (await Runs($"?orders={exact}")).Single();
            Assert.That((full.GetProperty("cut").GetBoolean(), full.GetProperty("points").GetArrayLength()), Is.EqualTo((false, steps)), "a run of exactly its pages is read whole");
        }
        finally
        {
            TrainingRunQueries.PieceLimit = pieces;
        }
    }

    [Test]
    public void A_long_series_is_thinned_evenly_keeping_its_first_and_last()
    {
        var points = Enumerable.Range(0, 10_000).Select(i => new TrainingRunQueries.Point(i, new() { ["val_loss"] = i == 4321 ? 0 : 1 })).ToList();

        var thinned = TrainingRunQueries.Thinned(points);

        Assert.That(thinned, Has.Count.LessThanOrEqualTo(TrainingRunQueries.PointsMax));
        Assert.That((thinned[0].Step, thinned[^1].Step), Is.EqualTo((0L, 9_999L)));
        Assert.That(thinned.Zip(thinned.Skip(1)).Take(thinned.Count - 2).Select(p => p.Second.Step - p.First.Step).Distinct().Count(), Is.EqualTo(1), "an even stride");
        Assert.That(TrainingRunQueries.BestOf(points), Is.EqualTo((4321L, 0.0)), "best is the lowest of every point, kept or not");
        Assert.That(TrainingRunQueries.Thinned(points[..TrainingRunQueries.PointsMax]), Has.Count.EqualTo(TrainingRunQueries.PointsMax), "a short series stays whole");
    }

    [Test]
    public void A_run_reads_at_most_its_measure_names_cap()
    {
        var wide = "windlet-training/1 {\"step\": 1, " + string.Join(", ", Enumerable.Range(0, TrainingRunQueries.NamesMax + 3).Select(i => $"\"m{i}\": {i}")) + "}\n";

        var points = TrainingRunQueries.PointsOf([wide, "windlet-training/1 {\"step\": 2, \"m0\": 1, \"m14\": 2}\n"]);

        Assert.That(points[0].Values, Has.Count.EqualTo(TrainingRunQueries.NamesMax));
        Assert.That(points[1].Values.Keys, Is.EquivalentTo(new[] { "m0" }), "a name past the cap stays out on every step");
    }
}
