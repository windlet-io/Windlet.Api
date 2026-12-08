using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Api.Controllers;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Console;

namespace Windlet.Tests;

/// <summary>The Console on the page: the loop that reads the conversation, calls BEST as the person and writes. A scripted model and a recording BEST surface stand in for the provider and the surface.</summary>
[TestFixture]
public class WindletConsoleTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Session = "eyJ.session";

    private const string Catalogue = """
        {"commands":[
          {"schema":"set-setting","version":"1.0","commandType":"SetSetting"},
          {"schema":"run-job","version":"1.0","commandType":"RunJob","impact":{"confirmation":"recommended","warning":"The job is billed by the second."}},
          {"schema":"generate-api-key","version":"1.0","commandType":"GenerateApiKey"},
          {"schema":"register-node","version":"1.0","commandType":"RegisterNode"}
        ]}
        """;

    [Test]
    public async Task A_new_conversation_opens_on_the_models_cue_and_the_page_hears_every_step()
    {
        var best = new FakeBest
        {
            ["queries/get-menu"] = new(200, """{"sizes":[]}"""),
            ["workflows"] = new(200, """{"workflows":[{"id":"io.windlet.workflows.run-a-job"},{"id":"io.windlet.workflows.connect-a-node"}]}""")
        };
        var model = new ScriptedModel(
            _ => [Call("c1", ConsoleTools.ExecuteQuery, new { schema = "get-menu" })],
            _ => [Call("c2", ConsoleTools.GetWorkflows, new { })],
            _ => [Words("Welcome, "), Words("here is where you are.")]);

        var events = await Run(Console(model, best), new ConsoleTurn());

        Assert.That(model.Seen[0].Where(m => m.Role == ChatRole.User).Select(m => m.Text), Is.EqualTo(new[] { "(The person has just opened the Console on their Windlet page.)" }), "the cue is never something the person said");
        Assert.That(best.Gets, Is.EqualTo(new[] { "queries/get-menu", "workflows" }));
        Assert.That(events.Select(e => e.Name), Is.EqualTo(new[] { "step", "answer", "step", "answer", "reply", "reply", "items", "done" }));
        Assert.That(Data(events[0])["label"]!.GetValue<string>(), Is.EqualTo("Asking get-menu"));

        var items = Items(events);
        Assert.That(items[1]["answer"]!.GetValue<string>(), Does.Contain("run-a-job").And.Not.Contain("connect-a-node"), "a recipe that hands a key out is the page's own");
        Assert.That(items[2]["text"]!.GetValue<string>(), Is.EqualTo("Welcome, here is where you are."));
    }

    [Test]
    public async Task The_sites_paths_are_read_as_this_accounts_own_so_the_Console_links_a_page_as_the_person_opens_it()
    {
        var best = new FakeBest
        {
            ["queries/get-page-context?view=overview"] = new(200, """{"view":"overview","site":[{"page":"Playground","path":"/accounts/{account}/playground","holds":"Models (#models)"},{"page":"An order","path":"/accounts/{account}/orders/{order}","holds":"One order"}]}""")
        };

        var context = await PageContext.ReadAsync(best, Tenant, Session, new ConsolePage { Path = $"/accounts/{Tenant}" }, CancellationToken.None);
        var paths = JsonNode.Parse(context)!["site"]!.AsArray().Select(s => s!["path"]!.GetValue<string>());

        Assert.That(paths, Is.EqualTo(new[] { $"/accounts/{Tenant}/playground", $"/accounts/{Tenant}/orders/{{order}}" }), "never a {account} the person cannot open; {order} stays, named and never linked");
    }

    [Test]
    public async Task Off_an_accounts_page_the_Console_still_reads_the_site_as_this_accounts_own()
    {
        var best = new FakeBest();

        var context = JsonNode.Parse(await PageContext.ReadAsync(best, Tenant, Session, new ConsolePage { Path = "/" }, CancellationToken.None))!;
        var site = context["site"]!.AsArray().Select(s => (Page: s!["page"]!.GetValue<string>(), Path: s["path"]!.GetValue<string>())).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(best.Gets, Is.Empty, "there is no page to ask about");
            Assert.That(context["says"]!.GetValue<string>(), Is.EqualTo(PageContext.NoPage));
            Assert.That(site.Select(s => s.Page), Is.EqualTo(Windlet.Services.Queries.PageContextQueries.Site.Select(s => s.Page)), "every page, so a question about where something is has its answer on any page");
            Assert.That(site.Select(s => s.Path), Has.Some.EqualTo($"/accounts/{Tenant}/playground").And.None.Contain("{account}"));
        });
    }

    [Test]
    public async Task The_site_asked_through_execute_query_is_read_as_this_accounts_own_too()
    {
        var best = new FakeBest
        {
            ["queries/get-page-context?view=overview"] = new(200, """{"view":"overview","site":[{"page":"Playground","path":"/accounts/{account}/playground","holds":"Models (#models)"}]}""")
        };
        var model = new ScriptedModel(_ => [Call("c1", ConsoleTools.ExecuteQuery, new { schema = "get-page-context", parameters = new { view = "overview" } })], _ => [Words("Done.")]);

        await Run(Console(model, best), new ConsoleTurn { Say = "where do I compare models?" });

        var answer = model.Seen.SelectMany(s => s).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Single(r => r.CallId == "c1").Result?.ToString();
        Assert.That(answer, Does.Contain($"/accounts/{Tenant}/playground").And.Not.Contain("{account}"));
    }

    [Test]
    public async Task Each_turn_reads_the_page_the_person_is_on_as_a_tools_answer_and_keeps_none_of_it()
    {
        var best = new FakeBest { ["queries/get-page-context?view=order&order=abc&tab=stats"] = new(200, """{"view":"order","says":"One order's page: è"}""") };
        var model = new ScriptedModel(_ => [Words("It is running.")], _ => [Words("Still running.")]);
        var console = Console(model, best);
        var page = new ConsolePage { Path = $"/accounts/{Tenant}/orders/abc#stats" };

        var first = await Run(console, new ConsoleTurn { Say = "how is this order?", Page = page });
        await Run(console, new ConsoleTurn { Say = "and now?", Page = page, Items = Items(first).Select(i => i.Deserialize<ConsoleItem>(JsonSerializerOptions.Web)!).ToList() });

        var seen = model.Seen[0];
        Assert.Multiple(() =>
        {
            Assert.That(seen[0].Text, Is.EqualTo("how is this order?"));
            var call = seen[1].Contents.OfType<FunctionCallContent>().Single();
            Assert.That(call.Name, Is.EqualTo(ConsoleTools.GetContext));
            var result = seen[2].Contents.OfType<FunctionResultContent>().Single();
            Assert.That(result.CallId, Is.EqualTo(call.CallId));
            Assert.That(result.Result?.ToString(), Does.Contain("One order's page: è"), "written back without escaping");
            Assert.That(best.Gets, Has.Count.EqualTo(2), "read again on the next turn");
            Assert.That(model.Seen[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Count(), Is.EqualTo(1), "last turn's reading is not kept in the conversation");
            Assert.That(first.Select(e => e.Name), Does.Not.Contain("step"), "the person did not ask for it: it is no step of theirs");
            Assert.That(string.Concat(Items(first).Select(i => i.ToJsonString())), Does.Not.Contain("One order's page"));
        });
    }

    [TestCase("/privacy")]
    [TestCase("/accounts/someone-else/bill")]
    [TestCase(null)]
    public async Task A_path_that_is_no_page_of_this_account_reads_no_page_but_the_turn_still_has_the_site(string? path)
    {
        var best = new FakeBest();
        var model = new ScriptedModel(_ => [Words("Hello.")]);

        await Run(Console(model, best), new ConsoleTurn { Say = "hi", Page = new ConsolePage { Path = path } });

        var context = model.Seen[0].SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Single().Result?.ToString();
        Assert.Multiple(() =>
        {
            Assert.That(best.Gets, Is.Empty, "there is no page to ask about");
            Assert.That(context, Does.Contain(PageContext.NoPage).And.Contain($"/accounts/{Tenant}/playground").And.Not.Contain("{account}"));
        });
    }

    [Test]
    public async Task A_page_that_could_not_be_read_is_said_and_the_turn_goes_on()
    {
        var model = new ScriptedModel(_ => [Words("Hello.")]);

        await Run(Console(model, new FakeBest()), new ConsoleTurn { Say = "hi", Page = new ConsolePage { Path = $"/accounts/{Tenant}/bill" } });

        var result = model.Seen[0].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.That(result.Result?.ToString(), Does.Contain("could not be read just now").And.Contain("get-page-context?view=bill"));
    }

    [Test]
    public async Task The_model_reads_the_page_again_after_it_changed_something()
    {
        var best = new FakeBest { ["queries/get-page-context?view=bill"] = new(200, """{"view":"bill"}""") };
        var model = new ScriptedModel(_ => [Call("c1", ConsoleTools.GetContext, new { })], _ => [Words("Done.")]);

        var events = await Run(Console(model, best), new ConsoleTurn { Say = "hi", Page = new ConsolePage { Path = $"/accounts/{Tenant}/bill" } });

        Assert.That(best.Gets, Has.Count.EqualTo(2));
        Assert.That(Data(events[0])["label"]!.GetValue<string>(), Is.EqualTo("Reading this page"));
    }

    [Test]
    public async Task A_command_with_an_impact_waits_for_the_person_and_is_sent_only_when_they_allow_it()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var order = new { schema = "run-job", data = new { Size = "small", Image = "busybox", DeadlineSeconds = 300 } };
        var model = new ScriptedModel(_ => [Words("I'll run it, at most a cent."), Call("c1", ConsoleTools.SendCommand, order)]);
        var console = Console(model, best);

        var asked = await Run(console, new ConsoleTurn { Say = "run a test" });
        Assert.That(asked.Select(e => e.Name), Is.EqualTo(new[] { "reply", "step", "approve", "items", "done" }));
        Assert.That(Data(asked[2])["warning"]!.GetValue<string>(), Is.EqualTo("The job is billed by the second."), "the schema's own warning is what the person reads");
        Assert.That(best.Posts, Is.Empty, "nothing is sent before the person answers");
        var conversation = Items(asked).Select(i => i.Deserialize<ConsoleItem>(JsonSerializerOptions.Web)!).ToList();
        Assert.That(conversation[^1].Answer, Is.Null, "the step waits, unanswered");

        model.Then(_ => [Words("Fine, I left it.")]);
        var denied = await Run(console, new ConsoleTurn { Items = conversation, Decision = new ConsoleDecision { Id = "c1", Allow = false } });
        Assert.That(best.Posts, Is.Empty);
        Assert.That(ToolAnswer(model.Seen[^1], "c1"), Does.Contain("did not allow"));
        Assert.That(Items(denied)[0]["ok"]!.GetValue<bool>(), Is.False);

        model.Then(_ => [Words("Sent.")]);
        await Run(console, new ConsoleTurn { Items = conversation, Decision = new ConsoleDecision { Id = "c1", Allow = true } });
        var sent = best.Posts.Single();
        Assert.That((sent["type"]!.GetValue<string>(), sent["dataschema"]!.GetValue<string>(), sent["source"]!.GetValue<string>(), sent["data"]!["TenantId"]!.GetValue<string>()),
            Is.EqualTo(("RunJob", "run-job/1.0", "windlet-console", Tenant)));
        Assert.That(sent["data"]!["CorrelationId"]?.GetValue<string>(), Is.Not.Null.And.Not.Empty, "the schema asks for one and the model gave none");
        Assert.That(ToolAnswer(model.Seen[^1], "c1"), Does.StartWith("The person allowed it").And.Contain("cmd-1"), "so the model does not ask again");

        model.Then(_ => [Words("Sent.")]);
        await Run(console, new ConsoleTurn { Items = conversation, Decision = new ConsoleDecision { Id = "c1", Allow = true } });
        Assert.That(best.Posts[1]["data"]!["CorrelationId"]!.GetValue<string>(), Is.EqualTo(sent["data"]!["CorrelationId"]!.GetValue<string>()),
            "an Allow pressed again after a turn that broke names the same order, so the surface refuses a second one");
    }

    [Test]
    public async Task A_turn_that_breaks_after_the_person_allowed_a_command_still_says_it_was_sent()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var order = new { schema = "run-job", data = new { Size = "small", Image = "busybox", DeadlineSeconds = 300 } };
        var model = new ScriptedModel(_ => [Call("c1", ConsoleTools.SendCommand, order)]);
        var console = Console(model, best);
        var asked = await Run(console, new ConsoleTurn { Say = "run it" });
        var conversation = Items(asked).Select(i => i.Deserialize<ConsoleItem>(JsonSerializerOptions.Web)!).ToList();

        model.Then(_ => throw new HttpRequestException("model down"));
        var broke = await Run(console, new ConsoleTurn { Items = conversation, Decision = new ConsoleDecision { Id = "c1", Allow = true } });

        var told = broke.Where(e => e.Name == "items").Select(e => Data(e)["items"]!.AsArray().Single()!.AsObject()).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(best.Posts, Has.Count.EqualTo(1));
            Assert.That(broke.TakeWhile(e => e.Name != "answer").Count(e => e.Name == "items"), Is.EqualTo(1), "told before the model is asked, so a Stop during its reply cannot lose it");
            Assert.That(told.All(i => i["id"]!.GetValue<string>() == "c1" && i["answer"]!.GetValue<string>().StartsWith("The person allowed it")), Is.True);
            Assert.That(broke[^1].Name, Is.EqualTo("error"));
        });
    }

    [Test]
    public async Task A_turn_that_breaks_keeps_what_it_did_before_it_broke()
    {
        var best = new FakeBest { ["queries/get-menu"] = new(200, """{"sizes":[]}""") };
        var model = new ScriptedModel(_ => [Call("c1", ConsoleTools.ExecuteQuery, new { schema = "get-menu" })], _ => throw new HttpRequestException("model down"));

        var broke = await Run(Console(model, best), new ConsoleTurn { Say = "what is on offer?" });

        Assert.That(Items(broke).Select(i => i["kind"]!.GetValue<string>()), Is.EqualTo(new[] { ConsoleItem.Said, ConsoleItem.Step }));
        Assert.That(broke[^1].Name, Is.EqualTo("error"));
    }

    [Test]
    public async Task A_reply_cut_off_stays_as_far_as_the_person_read_it()
    {
        static IEnumerable<ChatResponseUpdate> Cut()
        {
            yield return Words("The cheapest is sm");
            throw new HttpRequestException("connection lost");
        }

        var broke = await Run(Console(new ScriptedModel(_ => Cut()), new FakeBest()), new ConsoleTurn { Say = "which is cheapest?" });

        Assert.That(Items(broke).Select(i => i["text"]!.GetValue<string>()), Is.EqualTo(new[] { "which is cheapest?", "The cheapest is sm" }));
        Assert.That(broke[^1].Name, Is.EqualTo("error"));
    }

    [Test]
    public async Task What_a_person_may_send_is_read_each_time_and_never_kept_from_someone_elses_catalogue()
    {
        var model = new ScriptedModel();
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[]}""") };
        var console = Console(model, best);

        model.Then(_ => [Call("c1", ConsoleTools.SendCommand, new { schema = "stop-job", data = new { } })]);
        model.Then(_ => [Words("I can't.")]);
        await Run(console, new ConsoleTurn { Say = "stop it" });
        Assert.That(ToolAnswer(model.Seen[^1], "c1"), Does.Contain("not a command you can send"));

        best["commands"] = new(200, """{"commands":[{"schema":"stop-job","commandType":"StopJob"}]}""");
        model.Then(_ => [Call("c2", ConsoleTools.SendCommand, new { schema = "stop-job", data = new { } })]);
        model.Then(_ => [Words("Stopped.")]);
        await Run(console, new ConsoleTurn { Say = "stop it" });
        Assert.That(best.Posts.Single()["type"]!.GetValue<string>(), Is.EqualTo("StopJob"));
    }

    [Test]
    public void Every_recipe_with_a_step_the_Console_never_sends_is_kept_off_its_list()
    {
        var steps = Windlet.Api.Services.BestWorkflowCatalogue.WorkflowsByCommand.Where(c => WindletConsole.NeverSent.Contains(c.Key)).SelectMany(c => c.Value).Distinct().ToList();
        Assert.That(steps, Does.Contain("io.windlet.workflows.use-your-own-model-key"));
        Assert.That(steps.Where(r => !WindletConsole.NotForThePage.Contains(r)), Is.Empty);
    }

    [Test]
    public async Task The_commands_and_queries_that_carry_a_secret_are_never_sent_read_nor_listed()
    {
        var best = new FakeBest
        {
            ["commands"] = new(200, Catalogue),
            ["queries"] = new(200, """{"queries":[{"schema":"get-menu"},{"schema":"get-pull-credential"},{"schema":"get-registration"}]}""")
        };
        var model = new ScriptedModel(
            _ => [Call("c1", ConsoleTools.GetCommandCatalogue, new { })],
            _ => [Call("c2", ConsoleTools.GetQueryCatalogue, new { })],
            _ => [Call("c3", ConsoleTools.SendCommand, new { schema = "register-node", data = new { Name = "lab-a" } })],
            _ => [Call("c4", ConsoleTools.GetCommandSchema, new { schema = "generate-api-key" })],
            _ => [Call("c5", ConsoleTools.ExecuteQuery, new { schema = "get-pull-credential" })],
            _ => [Call("c6", ConsoleTools.GetWorkflows, new { id = "io.windlet.workflows.connect-a-node" })],
            _ => [Words("Done.")]);

        var events = await Run(Console(model, best), new ConsoleTurn { Say = "add a node" });

        Assert.That(ToolAnswer(model.Seen[1], "c1"), Does.Contain("set-setting").And.Not.Contain("generate-api-key").And.Not.Contain("register-node"));
        Assert.That(ToolAnswer(model.Seen[2], "c2"), Does.Contain("get-menu").And.Not.Contain("get-pull-credential").And.Not.Contain("get-registration"));
        Assert.That(best.Posts, Is.Empty, "the key's command never reached the surface");
        Assert.That(best.Gets, Has.None.Contain("get-pull-credential").And.None.Contain("connect-a-node"));
        Assert.That(events.Select(e => e.Name), Has.None.EqualTo("approve"));
    }

    [Test]
    public async Task A_workspace_the_model_names_stays_named_for_the_surface_to_judge()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var model = new ScriptedModel(_ => [Call("c1", ConsoleTools.SendCommand, new { schema = "set-setting", data = new { TenantId = "workspace-1", Name = "a", Value = "b" } })], _ => [Words("Done.")]);

        await Run(Console(model, best), new ConsoleTurn { Say = "set it" });

        Assert.That(best.Posts.Single()["data"]!["TenantId"]!.GetValue<string>(), Is.EqualTo("workspace-1"));
    }

    [Test]
    public async Task A_model_that_fails_ends_the_turn_with_words_for_the_person_not_a_broken_stream()
    {
        var events = await Run(Console(new ScriptedModel(_ => throw new HttpRequestException("model down")), new FakeBest()), new ConsoleTurn { Say = "hi" });

        Assert.That(events[^1].Name, Is.EqualTo("error"));
    }

    [Test]
    public async Task Without_a_model_the_Console_is_off_and_says_so()
    {
        var console = new WindletConsole(new FakeModels(null), new FakeBest(), new ConsoleSchemas(), new AppSettings(), NullLogger<WindletConsole>.Instance);

        Assert.That(await console.ModelForAsync(Tenant), Is.Null);
        var events = await Run(console, new ConsoleTurn { Say = "hi" });
        Assert.That(Data(events.Single())["message"]!.GetValue<string>(), Does.Contain("off").And.Contain($"[your account page](/accounts/{Tenant}/account#console)"));
    }

    [Test]
    public async Task The_days_turns_run_out_and_a_conversation_with_nothing_new_is_not_a_turn()
    {
        var model = new ScriptedModel(_ => [Words("One.")], _ => [Words("Two.")]);
        var console = Console(model, new FakeBest(), turnsPerDay: 1);

        var first = await Run(console, new ConsoleTurn { Say = "a" });
        var second = await Run(console, new ConsoleTurn { Say = "b" });
        Assert.That(first.Select(e => e.Name), Is.EqualTo(new[] { "reply", "items", "done" }));
        Assert.That((second.Single().Name, Data(second[0])["message"]!.GetValue<string>()), Is.EqualTo(("error", "That is today's 1 turns with the Console; it is back tomorrow.")));

        var nothing = await Run(Console(new ScriptedModel(), new FakeBest()), new ConsoleTurn { Items = [new ConsoleItem { Kind = ConsoleItem.Reply, Text = "Hello" }] });
        Assert.That(Data(nothing.Single())["message"]!.GetValue<string>(), Does.StartWith("Nothing to answer"));
    }

    [Test]
    public void The_turn_path_is_matched_the_way_routing_matches_it()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ConsoleController.IsTurn(new PathString($"/api/console/tenants/{Tenant}/turns")), Is.True);
            Assert.That(ConsoleController.IsTurn(new PathString($"/API/Console/tenants/{Tenant}/Turns/")), Is.True);
            Assert.That(ConsoleController.IsTurn(new PathString($"/api/console/tenants/{Tenant}/other")), Is.False);
            Assert.That(ConsoleController.IsTurn(new PathString("/api/console")), Is.False);
        });
    }

    private static WindletConsole Console(IChatClient model, IBestSurface best, Action<ConsoleSettings>? tune = null, int turnsPerDay = 100, bool ownKey = false, string? notice = null, Func<Exception, bool>? refusal = null)
    {
        var settings = new AppSettings();
        tune?.Invoke(settings.Console);
        return new WindletConsole(new FakeModels(new ConsoleModel(model, turnsPerDay, ownKey, notice), refusal), best, new ConsoleSchemas(), settings, NullLogger<WindletConsole>.Instance);
    }

    private sealed class FakeModels(ConsoleModel? model, Func<Exception, bool>? refusal = null) : IConsoleModels
    {
        public Task<ConsoleModel?> ForAsync(string person) => Task.FromResult(model);
        public bool IsKeyRefusal(Exception error) => refusal?.Invoke(error) ?? false;
    }

    [Test]
    public async Task The_provider_refusing_a_persons_own_key_says_so_and_a_platform_key_failing_does_not_blame_them()
    {
        Func<Exception, bool> refusal = e => e is HttpRequestException;
        var own = await Run(Console(new ScriptedModel(_ => throw new HttpRequestException("sk-secret was refused")), new FakeBest(), ownKey: true, refusal: refusal), new ConsoleTurn { Say = "hi" });
        var platform = await Run(Console(new ScriptedModel(_ => throw new HttpRequestException("sk-secret was refused")), new FakeBest(), refusal: refusal), new ConsoleTurn { Say = "hi" });

        Assert.Multiple(() =>
        {
            Assert.That(Data(own.Single(e => e.Name == "error"))["message"]!.GetValue<string>(), Does.Contain("your own key").And.Contain($"/accounts/{Tenant}/account#console"));
            Assert.That(Data(own.Single(e => e.Name == "error")).ToJsonString(), Does.Not.Contain("sk-secret"));
            Assert.That(Data(platform.Single(e => e.Name == "error"))["message"]!.GetValue<string>(), Does.Not.Contain("your own key"));
        });
    }

    [Test]
    public async Task A_notice_is_said_before_the_answer_and_stays_in_the_conversation()
    {
        var events = await Run(Console(new ScriptedModel(_ => [Words("Hello.")]), new FakeBest(), notice: "Your own key could not be read."), new ConsoleTurn { Say = "hi" });

        Assert.That(Data(events[0])["delta"]!.GetValue<string>(), Does.StartWith("Your own key could not be read."));
        Assert.That(Items(events).First()["text"]!.GetValue<string>(), Is.EqualTo("Your own key could not be read."));
    }

#pragma warning disable OPENAI001
    [Test]
    public async Task The_provider_knows_a_person_by_a_pseudonym_and_stores_nothing_of_the_turn()
    {
        var model = new ScriptedModel(_ => [Words("Hello.")]);
        await Run(Console(model, new FakeBest()), new ConsoleTurn { Say = "hi" });

        var pseudonym = model.Asked.Single()!.AdditionalProperties![ConsoleModels.SafetyIdentifier] as string;
        Assert.Multiple(() =>
        {
            Assert.That(pseudonym, Is.EqualTo(ConsoleModels.Pseudonym(Tenant)).And.Not.Contain(Tenant));
            Assert.That(pseudonym, Has.Length.LessThanOrEqualTo(128), "the longest the provider takes");
            Assert.That(ConsoleModels.Pseudonym("another"), Is.Not.EqualTo(pseudonym));
        });

        var turn = Windlet.Api.Program.PrivateTurn(model.Asked.Single());
        var request = turn.RawRepresentationFactory!(null!) as OpenAI.Responses.CreateResponseOptions;
        Assert.Multiple(() =>
        {
            Assert.That(request!.StoredOutputEnabled, Is.False);
            Assert.That(request.SafetyIdentifier, Is.EqualTo(pseudonym));
            Assert.That(request.IncludedProperties, Does.Contain(OpenAI.Responses.IncludedResponseProperty.ReasoningEncryptedContent));
            Assert.That(turn.AdditionalProperties!.ContainsKey(ConsoleModels.SafetyIdentifier), Is.False, "it goes in the request's own field");
            Assert.That(((OpenAI.Responses.CreateResponseOptions)Windlet.Api.Program.PrivateTurn(null).RawRepresentationFactory!(null!)).StoredOutputEnabled, Is.False, "whatever the turn passes");
        });
    }
#pragma warning restore OPENAI001

    [Test]
    public void The_key_commands_never_go_through_the_model()
    {
        Assert.That(WindletConsole.NeverSent, Does.Contain("set-model-provider-key").And.Contain("clear-model-provider-key").And.Contain("issue-order-token"));
    }

    private static async Task<List<ConsoleEvent>> Run(WindletConsole console, ConsoleTurn turn)
    {
        var channel = Channel.CreateUnbounded<ConsoleEvent>();
        await console.RunAsync(Tenant, Tenant, Session, turn, await console.ModelForAsync(Tenant), channel.Writer, CancellationToken.None);
        var events = new List<ConsoleEvent>();
        await foreach (var e in channel.Reader.ReadAllAsync()) events.Add(e);
        return events;
    }

    private static JsonObject Data(ConsoleEvent e) => JsonSerializer.SerializeToNode(e.Data, JsonSerializerOptions.Web)!.AsObject();

    private static List<JsonObject> Items(IEnumerable<ConsoleEvent> events) =>
        Data(events.Single(e => e.Name == "items"))["items"]!.AsArray().Select(n => n!.AsObject()).ToList();

    private static string ToolAnswer(IEnumerable<ChatMessage> messages, string callId) =>
        messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last(r => r.CallId == callId).Result?.ToString() ?? string.Empty;

    private static ChatResponseUpdate Words(string text) => new(ChatRole.Assistant, text);

    private static ChatResponseUpdate Call(string id, string tool, object args) =>
        new(ChatRole.Assistant, [new FunctionCallContent(id, tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)))]);

    /// <summary>The schema files as the Console reads them for the payload members a command declares.</summary>
    private sealed class ConsoleSchemas : ISchemaProvider
    {
        public string GetSchema(string schema, string version) => schema switch
        {
            "run-job" => """{"type":"object","properties":{"CorrelationId":{},"TenantId":{},"Size":{},"Image":{},"DeadlineSeconds":{}}}""",
            "set-setting" => """{"type":"object","properties":{"TenantId":{},"Name":{},"Value":{}}}""",
            _ => throw new FileNotFoundException(schema)
        };
        public IEnumerable<SchemaInfo> GetAvailableSchemas() => [];
    }

    /// <summary>A model that answers each call from the next script entry, and remembers what it was shown.</summary>
    private sealed class ScriptedModel(params Func<IReadOnlyList<ChatMessage>, IEnumerable<ChatResponseUpdate>>[] script) : IChatClient
    {
        private readonly Queue<Func<IReadOnlyList<ChatMessage>, IEnumerable<ChatResponseUpdate>>> _script = new(script);
        public List<List<ChatMessage>> Seen { get; } = [];
        public List<ChatOptions?> Asked { get; } = [];

        public void Then(Func<IReadOnlyList<ChatMessage>, IEnumerable<ChatResponseUpdate>> next) => _script.Enqueue(next);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var seen = messages.ToList();
            Seen.Add(seen);
            Asked.Add(options);
            foreach (var update in _script.Dequeue()(seen))
            {
                await Task.Yield();
                yield return update;
            }
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("the Console streams");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>A BEST surface that answers GETs by path and records every command it is sent.</summary>
    private sealed class FakeBest : Dictionary<string, BestAnswer>, IBestSurface
    {
        public List<string> Gets { get; } = [];
        public List<JsonObject> Posts { get; } = [];

        public Task<BestAnswer> GetAsync(string tenantId, string path, string session, CancellationToken ct)
        {
            Assert.That((tenantId, session), Is.EqualTo((Tenant, Session)));
            if (path != "commands" && path != "queries") Gets.Add(path);
            return Task.FromResult(TryGetValue(path, out var answer) ? answer : new BestAnswer(404, """{"error":{"code":"NOT_FOUND"}}"""));
        }

        public Task<BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, string session, CancellationToken ct)
        {
            Assert.That((tenantId, session), Is.EqualTo((Tenant, Session)));
            Posts.Add(cloudEvent);
            return Task.FromResult(new BestAnswer(201, """{"id":"cmd-1"}"""));
        }
    }
}
