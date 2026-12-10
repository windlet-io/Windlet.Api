using System.Net;
using System.Text.Json;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// A model's scores (Windlet.Ui#253): an order of a scorer that get-templates lists scores one file on an evaluation file and prints
/// one training line; get-model-scores lists every such order of the account with the model it scored, the evaluation file and
/// share, and the line's measures, so models trained differently compare on one scale. Another account's scores are not listed.
/// </summary>
[TestFixture]
public class ScoreTests
{
    private WindletServerFactory _factory = null!;
    private string _account = null!;
    private HttpClient _agent = null!;
    private ScorerTemplate _scorer = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _account = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _account));
        _scorer = StackCatalogue.Load(Testbed.StacksPath()).Scorers.Single(s => s.Name == "couch-score");
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private string[] Args(string file, string eval, string? heldOut = "0.1") =>
        _scorer.Args.Select(a => a == ServerTemplate.FilePlaceholder ? file : a == ScorerTemplate.EvalPlaceholder ? eval : a).Select((a, i) => i > 0 && _scorer.Args[i - 1] == "--held-out" && heldOut is not null ? heldOut : a).ToArray();

    private async Task<string> Scored(string account, string image, string[] args, string? line, string outcome = OrderOutcomes.Finished, int minutesAgo = 0)
    {
        var (id, at) = (Guid.NewGuid().ToString(), DateTime.UtcNow.AddMinutes(-minutesAgo));
        _factory.Market.Seed(new Order
        {
            Id = id, AccountId = account, Size = "own", Image = image, Args = args, Currency = "EUR", Phase = OrderPhases.Ended, Outcome = outcome,
            QueuedAt = at.AddMinutes(-2), EndedAt = at
        });
        if (line is not null)
            await _factory.Telemetry.PublishAsync(new JobLogs(account, id, [new LogChunk(0, "out", at, "loading\n" + line + "\n", 0, true)]));
        return id;
    }

    private async Task<JsonElement[]> Scores(string query = "")
    {
        var response = await _agent.GetAsync($"/api/best/tenants/{_account}/queries/get-model-scores{query}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        return (await Testbed.Json(response)).GetProperty("scores").EnumerateArray().ToArray();
    }

    [Test]
    public async Task The_catalogue_lists_its_scorer_with_the_measures_its_line_holds()
    {
        var templates = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_account}/queries/get-templates"));
        var scorer = templates.GetProperty("scorers").EnumerateArray().Single(s => s.GetProperty("name").GetString() == _scorer.Name);

        Assert.That(scorer.GetProperty("name").GetString(), Is.EqualTo(_scorer.Name));
        Assert.That(scorer.GetProperty("args").EnumerateArray().Select(a => a.GetString()), Does.Contain("{file}").And.Contain("{eval}"));
        Assert.That(scorer.GetProperty("measures")[0].GetProperty("name").GetString(), Is.EqualTo("bits_per_byte"));
        Assert.That(scorer.GetProperty("measures")[0].GetProperty("better").GetString(), Is.EqualTo("lower"));
        Assert.That(new StackCatalogue { Scorers = [_scorer] }.PinsPlayground(_scorer.Image), Is.True, "run-job takes the scorer's image");
    }

    [Test]
    public async Task A_fine_tuned_adapter_is_scored_on_the_scale_of_a_couch_checkpoint()
    {
        var adapters = StackCatalogue.Load(Testbed.StacksPath()).Scorers.Single(s => s.Name == "adapter-score");
        Assert.That(adapters.Loads, Is.EqualTo("adapter.json"));
        Assert.That(adapters.Measures[0].Name, Is.EqualTo(_scorer.Measures[0].Name));
        Assert.That(adapters.Measures[0].Better, Is.EqualTo(_scorer.Measures[0].Better));
        Assert.That(StackCatalogue.Load(Testbed.StacksPath()).PinsPlayground(adapters.Image), Is.True, "run-job takes the adapter scorer's image");
        var model = Guid.NewGuid().ToString();
        var args = adapters.Args.Select(a => a == ServerTemplate.FilePlaceholder ? $"/input/orders/{model}/adapter.json" : a == ScorerTemplate.EvalPlaceholder ? "/input/shakespeare.txt" : a).ToArray();
        var order = await Scored(_account, adapters.Image, args, "windlet-training/1 {\"step\": 0, \"bits_per_byte\": 1.47, \"coverage\": 1, \"characters\": 22308}");

        var score = (await Scores()).Single();

        Assert.That(score.GetProperty("order").GetString(), Is.EqualTo(order));
        Assert.That(score.GetProperty("scorer").GetString(), Is.EqualTo("adapter-score"));
        Assert.That(score.GetProperty("model_order").GetString(), Is.EqualTo(model));
        Assert.That(score.GetProperty("model_path").GetString(), Is.EqualTo("adapter.json"));
        Assert.That(score.GetProperty("eval_key").GetString(), Is.EqualTo("shakespeare.txt"));
        Assert.That(score.GetProperty("held_out").GetDouble(), Is.EqualTo(0.1));
        Assert.That(score.GetProperty("measures").GetProperty("bits_per_byte").GetDouble(), Is.EqualTo(1.47));
    }

    [Test]
    public async Task Each_score_names_its_model_its_evaluation_file_and_its_measures_newest_first()
    {
        var model = Guid.NewGuid().ToString();
        var older = await Scored(_account, _scorer.Image, Args($"/input/orders/{model}/20261206-140000/checkpoint.pt", "/input/shakespeare.txt"),
            "windlet-training/1 {\"step\": 0, \"bits_per_byte\": 2.25, \"coverage\": 1, \"characters\": 1000, \"unexplained\": 7}", minutesAgo: 10);
        var newer = await Scored(_account, _scorer.Image, Args("/input/models/mine.pt", "/input/other.txt", heldOut: "1"),
            "windlet-training/1 {\"step\": 0, \"bits_per_byte\": 3.5, \"coverage\": 0.98, \"characters\": 40}");
        await Scored(_account, "busybox:1.37", ["--model", "/input/x", "--eval-data-path", "/input/y"], "windlet-training/1 {\"step\": 0, \"bits_per_byte\": 1}");

        var scores = await Scores();

        Assert.That(scores.Select(s => s.GetProperty("order").GetString()), Is.EqualTo(new[] { newer, older }), "another image's order is no score");
        var first = scores[1];
        Assert.That(first.GetProperty("scorer").GetString(), Is.EqualTo(_scorer.Name));
        Assert.That(first.GetProperty("model_order").GetString(), Is.EqualTo(model));
        Assert.That(first.GetProperty("model_path").GetString(), Is.EqualTo("20261206-140000/checkpoint.pt"));
        Assert.That(first.GetProperty("model_key").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(first.GetProperty("eval_key").GetString(), Is.EqualTo("shakespeare.txt"));
        Assert.That(first.GetProperty("held_out").GetDouble(), Is.EqualTo(0.1));
        Assert.That(first.GetProperty("outcome").GetString(), Is.EqualTo(OrderOutcomes.Finished));
        var measures = first.GetProperty("measures");
        Assert.That(measures.GetProperty("bits_per_byte").GetDouble(), Is.EqualTo(2.25));
        Assert.That(measures.GetProperty("characters").GetDouble(), Is.EqualTo(1000));
        Assert.That(measures.TryGetProperty("unexplained", out _), Is.False, "only what the scorer explains");
        Assert.That(scores[0].GetProperty("model_key").GetString(), Is.EqualTo("models/mine.pt"));
        Assert.That(scores[0].GetProperty("model_order").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(scores[0].GetProperty("held_out").GetDouble(), Is.EqualTo(1));

        var onOne = await Scores("?eval_key=shakespeare.txt");
        Assert.That(onOne.Select(s => s.GetProperty("order").GetString()), Is.EqualTo(new[] { older }));
        Assert.That(await Scores("?limit=1"), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task A_team_s_own_image_that_measured_an_earlier_model_is_a_score_of_that_model_on_its_data()
    {
        var model = Guid.NewGuid().ToString();
        string Own(int minutesAgo, string[] inputs, string? line, string outcome = OrderOutcomes.Finished, string image = "registry.test/team/finetune:1")
        {
            var (id, at) = (Guid.NewGuid().ToString(), DateTime.UtcNow.AddMinutes(-minutesAgo));
            _factory.Market.Seed(new Order
            {
                Id = id, AccountId = _account, Size = "own", Image = image, Args = ["--data", "/input/data/eval/", "--epochs", "0"], Inputs = inputs,
                Currency = "EUR", Phase = OrderPhases.Ended, Outcome = outcome, QueuedAt = at.AddMinutes(-2), EndedAt = at
            });
            if (line is not null)
                _factory.Telemetry.PublishAsync(new JobLogs(_account, id, [new LogChunk(0, "out", at, "loading\n" + line + "\n", 0, true)])).GetAwaiter().GetResult();
            return id;
        }
        var baseline = Own(8, ["data/eval/"], "windlet-training/1 {\"step\": 0, \"val_loss\": 1.196}");
        var couch = StackCatalogue.Load(Testbed.StacksPath()).Templates.First().Image;
        Own(9, ["data/eval/"], "windlet-training/1 {\"step\": 0, \"val_loss\": 3}", image: couch);
        Own(7, ["data/train/"], "windlet-training/1 {\"step\": 24, \"val_loss\": 1.01}");
        var modelOnly = Own(6, [$"orders/{model}/"], "windlet-training/1 {\"step\": 0, \"val_loss\": 1.5}");
        var measured = Own(5, ["data/eval/", $"orders/{model}/"], "windlet-training/1 {\"step\": 0, \"val_loss\": 1.164, \"lr\": 0.0}");
        Own(4, ["data/train/", $"orders/{model}/"], "windlet-training/1 {\"step\": 0, \"val_loss\": 1.16}\nwindlet-training/1 {\"step\": 24, \"loss\": 0.96, \"val_loss\": 1.01}");
        Own(2, ["data/eval/", $"orders/{model}/"], null, OrderOutcomes.Failed);

        var own = (await Scores()).Where(s => s.GetProperty("scorer").ValueKind == JsonValueKind.Null).ToArray();

        Assert.That(own.Select(s => s.GetProperty("order").GetString()), Is.EqualTo(new[] { measured, modelOnly, baseline }), "a run that trained (more lines, or one line past step 0), a catalogue image's and one that failed measure nothing");
        Assert.Multiple(() =>
        {
            Assert.That(own[0].GetProperty("model_order").GetString(), Is.EqualTo(model));
            Assert.That(own[0].GetProperty("model_path").ValueKind, Is.EqualTo(JsonValueKind.Null), "the whole output it read");
            Assert.That(own[0].GetProperty("eval_key").GetString(), Is.EqualTo("data/eval/"));
            Assert.That(own[0].GetProperty("image").GetString(), Is.EqualTo("registry.test/team/finetune:1"));
            Assert.That(own[0].GetProperty("measures").GetProperty("val_loss").GetDouble(), Is.EqualTo(1.164));
            Assert.That(own[1].GetProperty("eval_key").ValueKind, Is.EqualTo(JsonValueKind.Null), "a run that read the model alone");
            Assert.That(own[2].GetProperty("model_order").ValueKind, Is.EqualTo(JsonValueKind.Null), "a run that read no model scored its image's base (Windlet.Ui#274)");
            Assert.That(own[2].GetProperty("eval_key").GetString(), Is.EqualTo("data/eval/"));
            Assert.That(own[2].GetProperty("measures").GetProperty("val_loss").GetDouble(), Is.EqualTo(1.196));
            Assert.That(own[0].GetProperty("measures").TryGetProperty("step", out _) || own[0].GetProperty("measures").TryGetProperty("lr", out _), Is.False, "its step and learning rate are no measures");
        });
        Assert.That((await Scores("?eval_key=data/eval/")).Select(s => s.GetProperty("order").GetString()), Does.Contain(measured));
        Assert.That((await Scores("?limit=1")).Select(s => s.GetProperty("order").GetString()), Is.EqualTo(new[] { measured }), "a newer run that trained from it takes no place of the limit");
    }

    [Test]
    public async Task A_failed_run_an_unreadable_line_and_an_earlier_release_read_as_they_are()
    {
        var failed = await Scored(_account, _scorer.Image, Args("/input/a.pt", "/input/t.txt"), null, OrderOutcomes.Failed, minutesAgo: 3);
        var garbled = await Scored(_account, _scorer.Image, Args("/input/b.pt", "/input/t.txt"), "windlet-training/1 {\"step\": 0, \"bits_per_byte\": \"low\"", minutesAgo: 2);
        var earlier = await Scored(_account, _scorer.Image.Split('@')[0] + "@sha256:" + new string('0', 64), Args("/input/c.pt", "/input/t.txt"),
            "windlet-training/1 {\"step\": 0, \"bits_per_byte\": 2.5}", minutesAgo: 1);

        var scores = (await Scores()).ToDictionary(s => s.GetProperty("order").GetString()!);

        Assert.That(scores[failed].GetProperty("measures").EnumerateObject(), Is.Empty);
        Assert.That(scores[failed].GetProperty("outcome").GetString(), Is.EqualTo(OrderOutcomes.Failed));
        Assert.That(scores[garbled].GetProperty("measures").EnumerateObject(), Is.Empty);
        Assert.That(scores[earlier].GetProperty("scorer").GetString(), Is.EqualTo(_scorer.Name), "a score made before a release still reads");
        Assert.That(scores[earlier].GetProperty("measures").GetProperty("bits_per_byte").GetDouble(), Is.EqualTo(2.5));
    }

    [Test]
    public async Task An_order_that_added_reordered_or_left_out_args_still_reads_its_files_by_their_flags()
    {
        var model = Guid.NewGuid().ToString();
        var reordered = await Scored(_account, _scorer.Image, ["--eval-data-path", "/input/t.txt", "--output-dir", "/output", "--model", $"/input/orders/{model}/run/checkpoint.pt", "--seed", "1"],
            "windlet-training/1 {\"step\": 0, \"bits_per_byte\": 2}");

        var score = (await Scores()).Single(s => s.GetProperty("order").GetString() == reordered);

        Assert.That(score.GetProperty("model_order").GetString(), Is.EqualTo(model));
        Assert.That(score.GetProperty("model_path").GetString(), Is.EqualTo("run/checkpoint.pt"));
        Assert.That(score.GetProperty("eval_key").GetString(), Is.EqualTo("t.txt"));
        Assert.That(score.GetProperty("held_out").ValueKind, Is.EqualTo(JsonValueKind.Null), "no --held-out: the image's own default, which the platform does not guess");
    }

    [Test]
    public async Task Another_accounts_scores_are_not_listed()
    {
        await Scored(Guid.NewGuid().ToString(), _scorer.Image, Args("/input/a.pt", "/input/t.txt"), "windlet-training/1 {\"step\": 0, \"bits_per_byte\": 2}");

        Assert.That(await Scores(), Is.Empty);
    }

    [Test]
    public void A_scorer_names_both_files_once_and_its_score_first()
    {
        Assert.That(_scorer.Fault(), Is.Null);
        Assert.That((_scorer with { Args = ["--model", "{file}", "--eval-data-path", "/input/t.txt"] }).Fault(), Does.Contain("{eval}"));
        Assert.That((_scorer with { Args = ["--model", "{file}", "{eval}", "{eval}"] }).Fault(), Does.Contain("{eval}"));
        Assert.That((_scorer with { Args = ["--eval-data-path", "{eval}"] }).Fault(), Does.Contain("{file}"));
        Assert.That((_scorer with { Image = "registry.windlet.io/playground/score:1" }).Fault(), Does.Contain("pinned"));
        Assert.That((_scorer with { Measures = [] }).Fault(), Does.Contain("measures"));
        Assert.That((_scorer with { Measures = [_scorer.Measures[2], _scorer.Measures[0]] }).Fault(), Does.Contain("first measure"));
        Assert.That((_scorer with { Measures = [_scorer.Measures[0] with { Name = "Bits" }] }).Fault(), Does.Contain("Bits"));
    }
}
