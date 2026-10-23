using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Api.Middleware;
using Contracts.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Services.Assistant;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The studio assistant on the page (2026-09-25): the loop that reads the conversation, calls BEST as the person and writes. A
/// scripted model and a recording BEST surface stand in for OpenAI and the BaaS; the schemas are the real files.
/// </summary>
public class AssistantTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private static readonly AssistantCredential Session = new("eyJ.session", null);

    private const string Catalogue = """
        {"commands":[
          {"schema":"start-project","version":"1.0","commandType":"StartProject"},
          {"schema":"set-default-voice","version":"1.0","commandType":"SetDefaultVoice"},
          {"schema":"archive-project","version":"1.0","commandType":"ArchiveProject","impact":{"confirmation":"required","categories":["compliance","irreversible"],"warning":"Archives the project and every production in it."}},
          {"schema":"revoke-api-key","version":"1.0","commandType":"RevokeApiKey","impact":{"confirmation":"required","warning":"Cuts the agent off."}}
        ]}
        """;

    [Test]
    public async Task The_page_opens_a_turn_with_what_it_saw_and_its_lines_reach_the_model_as_the_page_s_never_the_person_s()
    {
        // Sudio.Docs#140 slice C: between two turns the page writes what happened to what the conversation started; the director reads
        // each line on its next turn, and the page opens a turn of its own when there is something to go on from.
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var model = new ScriptedModel(_ => [Words("Recording now.")]);
        List<AssistantItem> before = [new() { Kind = "said", Text = "record the holiday request" }, new() { Kind = "reply", Text = "Open the room and sign in." },
            new() { Kind = "note", Text = "The recording is ready." }];
        var items = Items(await Run(Assistant(model, best), new AssistantTurn { Items = before, Note = "You signed in on remundo.com and handed the session over: it is ready." }));
        var users = model.Seen[0].Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToList();
        Assert.That(users, Does.Contain("(From the page, not the person: The recording is ready.)"), "a line between two turns");
        Assert.That(users, Does.Contain("(From the page, not the person: You signed in on remundo.com and handed the session over: it is ready.)"), "the reason the page opened the turn");
        Assert.That(items.Select(i => (i["kind"]!.GetValue<string>(), i["text"]?.GetValue<string>())),
            Is.EqualTo(new[] { ("note", (string?)"You signed in on remundo.com and handed the session over: it is ready."), ("reply", "Recording now.") }), "kept as the page's line, not as said");
        Assert.That(Data((await Run(Assistant(new ScriptedModel(_ => [Words("x")]), best), new AssistantTurn { Items = before, Note = "  " })).Single(e => e.Name == "error"))["message"]!.GetValue<string>(),
            Does.StartWith("Nothing to answer"), "a blank line opens nothing");

        // The director waits on the person (an Allow card): the page's turn never answers it for them, and calls no model.
        var waiting = new AssistantItem { Kind = "step", Id = "call_1", Tool = "send_command", Args = new JsonObject { ["schema"] = "record-walkthrough" }, Label = "Sending record-walkthrough" };
        var quiet = new ScriptedModel(_ => [Words("never")]);
        var held = await Run(Assistant(quiet, best), new AssistantTurn { Items = [.. before, waiting], Note = "The video waits for a voice." });
        Assert.That((quiet.Seen.Count, held.Any(e => e.Name == "answer"), held.Any(e => e.Name == "items")), Is.EqualTo((0, false, false)), "the Allow card stays the person's");

        // Redacted, then cut: a key across the 500th character leaves nothing of itself behind.
        var keyed = new string('x', 480) + " AIza" + new string('A', 35);
        var cut = Items(await Run(Assistant(new ScriptedModel(_ => [Words("ok")]), best), new AssistantTurn { Items = before, Note = keyed }));
        Assert.That(cut[0]["text"]!.GetValue<string>(), Does.Not.Contain("AIza"));
    }

    [Test]
    public async Task A_new_conversation_opens_with_the_welcome_workflow_and_the_page_hears_every_step()
    {
        var best = new FakeBest { ["workflows/io.synion.workflows.welcome"] = new(200, """{"id":"io.synion.workflows.welcome","steps":[]}""") };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.GetWorkflows, new { id = "io.synion.workflows.welcome" })],
            _ => [Words("Welcome back, "), Words("here is where you are.")]);

        var events = await Run(Assistant(model, best), new AssistantTurn());

        Assert.That(model.Seen[0].Where(m => m.Role == ChatRole.User).Select(m => m.Text), Is.EqualTo(new[] { "(The person has just opened the assistant on their Sudio page.)" }),
            "the opening is the model's cue, never something the person said");
        Assert.That(model.Options[0].Instructions, Does.Contain("io.synion.workflows.welcome"));
        // A director told "the page shows what you change" once sent a person to a banner, a card and a link that did not exist
        // while the room it opened closed unentered (2026-09-27): the page draws the door, the model names it and nothing else.
        Assert.That(model.Options[0].Instructions, Does.Contain("the panel shows its door beside your words"));
        Assert.That(model.Options[0].Instructions, Does.Contain("you have not seen their page"));
        // The sign-in recipe and the request-session schema still say "show the human pageUrl": the prompt says the card is how.
        Assert.That(model.Options[0].Instructions, Does.Contain("never write the room's link or pageUrl yourself"));
        // Sudio.Docs#134: the door exists only once request-session is accepted, never on the director's word.
        Assert.That(model.Options[0].Instructions, Does.Contain("once request-session is accepted, the panel shows its door"));
        Assert.That(best.Gets, Is.EqualTo(new[] { ("queries/get-tenant-profile", Session), ("workflows/io.synion.workflows.welcome", Session) }), "the account it opens in, then the welcome; the person's own credential goes on unchanged");
        Assert.That(events.Select(e => e.Name), Is.EqualTo(new[] { "step", "answer", "reply", "reply", "items", "done" }));
        Assert.That(Data(events[0])["label"]!.GetValue<string>(), Is.EqualTo("Reading the welcome workflow"));

        var items = Items(events);
        Assert.That(items.Select(i => i["kind"]!.GetValue<string>()), Is.EqualTo(new[] { "step", "reply" }));
        Assert.That(items[0]["answer"]!.GetValue<string>(), Does.Contain("io.synion.workflows.welcome"));
        Assert.That(items[1]["text"]!.GetValue<string>(), Is.EqualTo("Welcome back, here is where you are."));
    }

    // A deadline on the model call (2026-10-05, #56): a call that stays silent is given up on, said in the console, and the turn ends.
    [Test]
    public async Task A_model_call_that_stays_silent_is_given_up_on_and_the_turn_ends_with_a_sentence()
    {
        var model = new HangingModel();
        var assistant = Assistant(model, new FakeBest { ["commands"] = new(200, Catalogue) }, s => { s.ModelSilenceSeconds = 1; s.ModelCallSeconds = 60; });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var events = await Run(assistant, new AssistantTurn { Say = "change panel 20" });
        watch.Stop();
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "the person never waits on a hung model");
        Assert.That(events.Select(e => e.Name), Is.EqualTo(new[] { "reply", "items", "done" }), "said as a reply, the turn's items kept, the turn done: the page is free again");
        Assert.That(Data(events[0])["delta"]!.GetValue<string>(), Is.EqualTo("The model said nothing for 1 seconds. I stopped this turn here: send your message again."));
        Assert.That(Items(events).Select(i => i["kind"]!.GetValue<string>()), Is.EqualTo(new[] { "said", "reply" }), "what they said, and the sentence");
        Assert.That(model.Calls, Is.EqualTo(1), "no retry on its own: a second call could hang the same way");
    }

    [Test]
    public async Task The_silence_clock_restarts_with_every_update_and_what_was_said_before_the_silence_is_kept()
    {
        // Three words 400 ms apart on a 1 s silence clock: no word trips it; the silence after the third does. The words stay.
        var model = new HangingModel(["I ", "will ", "redraw"], TimeSpan.FromMilliseconds(400));
        var assistant = Assistant(model, new FakeBest { ["commands"] = new(200, Catalogue) }, s => { s.ModelSilenceSeconds = 1; s.ModelCallSeconds = 60; });
        var events = await Run(assistant, new AssistantTurn { Say = "change panel 20" });
        Assert.That(events.Select(e => e.Name), Is.EqualTo(new[] { "reply", "reply", "reply", "reply", "items", "done" }));
        Assert.That(string.Concat(events.Take(4).Select(e => Data(e)["delta"]!.GetValue<string>())), Is.EqualTo("I will redraw\n\nThe model said nothing for 1 seconds. I stopped this turn here: send your message again."));
        Assert.That(Items(events).Select(i => (i["kind"]!.GetValue<string>(), i["text"]?.GetValue<string>())),
            Is.EqualTo(new[] { ("said", (string?)"change panel 20"), ("reply", "I will redraw"), ("reply", "The model said nothing for 1 seconds. I stopped this turn here: send your message again.") }),
            "what the model had said is its own reply in the conversation, the sentence another (Copilot review)");
    }

    [Test]
    public async Task The_whole_call_has_a_cap_that_no_update_restarts()
    {
        // A word every 200 ms for ever on a 5 s silence clock: only the 1 s cap on the call ends it, and says so.
        var model = new HangingModel(["on and on "], TimeSpan.FromMilliseconds(200), forever: true);
        var assistant = Assistant(model, new FakeBest { ["commands"] = new(200, Catalogue) }, s => { s.ModelSilenceSeconds = 5; s.ModelCallSeconds = 1; });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var events = await Run(assistant, new AssistantTurn { Say = "change panel 20" });
        watch.Stop();
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4)));
        Assert.That(Data(events[^3])["delta"]!.GetValue<string>(), Does.EndWith("The model did not finish in 1 seconds. I stopped this turn here: send your message again."));
        Assert.That(events[^2].Name, Is.EqualTo("items"));
        Assert.That(events[^1].Name, Is.EqualTo("done"));
    }

    [Test]
    public async Task The_persons_own_stop_is_theirs_and_no_sentence_is_said_for_it()
    {
        var model = new HangingModel();
        var assistant = Assistant(model, new FakeBest { ["commands"] = new(200, Catalogue) }, s => { s.ModelSilenceSeconds = 30; s.ModelCallSeconds = 60; });
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var events = await Run(assistant, new AssistantTurn { Say = "change panel 20" }, stop.Token);
        Assert.That(events, Is.Empty, "the person pressed Stop: nothing to say to anyone, and no timeout sentence");
    }

    // A key typed into the chat (2026-10-07, Synion.Docs#1): the console refuses it, and the host removes any that still arrives, in the
    // words said now and in the conversation sent back, before the model reads either.
    [Test]
    public async Task A_key_typed_into_the_chat_never_reaches_the_model()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var model = new ScriptedModel(_ => [Words("Keys go on the account page.")]);
        const string openAi = "sk-proj-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789", elevenLabs = "sk_0123456789abcdef0123456789abcdef01234567";
        var events = await Run(Assistant(model, best), new AssistantTurn
        {
            Say = $"here it is {openAi}, use it",
            Items = [new AssistantItem { Kind = AssistantItem.Said, Text = $"my voice key: {elevenLabs}" }, new AssistantItem { Kind = AssistantItem.Reply, Text = $"Noted {elevenLabs}." }]
        });
        var read = string.Join("\n", model.Seen[0].Select(m => m.Text));
        Assert.That(read, Does.Not.Contain(openAi).And.Not.Contain(elevenLabs), "no key reaches the model, now or from the conversation sent back");
        Assert.That(Said(model.Seen[0]), Is.EqualTo($"here it is {TypedKeys.Removed}, use it"), "the rest of the words stay the person's");
        Assert.That(Items(events).Where(i => i["kind"]!.GetValue<string>() == AssistantItem.Said).Select(i => i["text"]!.GetValue<string>()),
            Is.EqualTo(new[] { $"here it is {TypedKeys.Removed}, use it" }), "the said item the page keeps holds the removal, never the key (Copilot review)");
        const string google = "AIzaSyA1b2C3d4E5f6G7h8I9j0KlMnOpQrStUvW";
        Assert.That(TypedKeys.Redact($"maps key {google} here"), Is.EqualTo($"maps key {TypedKeys.Removed} here"), "a Google key as issued: AIza and 35 more (Copilot review)");
        Assert.That(TypedKeys.Redact("a skill-based plan, sk-short, AIzaNotLongEnough"), Is.EqualTo("a skill-based plan, sk-short, AIzaNotLongEnough"), "words that only look a little like a key are left alone");
    }

    // 2026-10-21 (Sudio.Docs#135): on sudio.io gpt-5.6-luna once answered nothing at all, no words, no call, no usage, and the turn ended in
    // silence. A call that answers nothing (no usage, or the provider's error) is made once more; a second one is said to the person, and
    // after a command the turn already sent the person is not told to send their message again.
    [Test]
    public async Task A_model_call_that_answers_nothing_is_made_again_once_and_then_said()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var again = new ScriptedModel(_ => [], _ => [Words("Done.")]);
        var events = await Run(Assistant(again, best), new AssistantTurn { Say = "rename it" });
        Assert.That(again.Seen, Has.Count.EqualTo(2), "made once more");
        Assert.That(Items(events).Last()["text"]!.GetValue<string>(), Is.EqualTo("Done."));

        // The provider's error with its usage reported: only the error says the call failed.
        static ChatResponseUpdate Failed() => new(ChatRole.Assistant, [new ErrorContent("overloaded") { ErrorCode = "server_error" }, new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 0 })]);
        var failed = new ScriptedModel(_ => [Failed()], _ => [Failed()]);
        events = await Run(Assistant(failed, best), new AssistantTurn { Say = "rename it" });
        Assert.That(failed.Seen, Has.Count.EqualTo(2), "once more, and no more");
        Assert.That(Items(events).Last()["text"]!.GetValue<string>(), Is.EqualTo("The model gave no answer just now. I stopped this turn here: send your message again."), "said, never silence");

        // Each empty call gets its own second try; after a sent command the sentence never asks for the message again.
        var late = new ScriptedModel(_ => [], _ => [Call("c1", AssistantTools.SendCommand, new { schema = "rename-project", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", Name = "New" } })], _ => [], _ => []);
        events = await Run(Assistant(late, new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"rename-project","version":"1.0","type":"RenameProject"}]}""") }),
            new AssistantTurn { Say = "rename it to New", Permissions = "bypass" });
        Assert.That(late.Seen, Has.Count.EqualTo(4), "the first empty call and the last each made once more");
        Assert.That(Items(events).Last()["text"]!.GetValue<string>(), Is.EqualTo("The model gave no answer just now, so I stopped this turn here. What is done above stays done: tell me how to go on."));
    }

    // Where the person is (2026-10-05; get-context 2026-10-09, Synion.Docs#86): the page is read from its path on every turn and given as
    // get_context's answer, data the model reads like any read and never words in its instructions, with what can be done there now.
    [Test]
    public async Task The_page_the_person_is_on_is_read_from_its_path_on_every_turn_and_given_as_get_contexts_answer()
    {
        const string project = "aaaaaaaa-0000-4000-8000-000000000001", production = "bbbbbbbb-0000-4000-8000-000000000002";
        var best = new FakeBest
        {
            ["commands"] = new(200, Catalogue),
            [$"queries/get-production?productionId={production}"] = new(200, $$"""
                {"id":"{{production}}","projectId":"{{project}}","name":"Pay in one tap","status":"draft","brief":{"request":"A board.","summary":"Two shots.","decisions":[{"at":"2026-10-09T08:53:00Z","text":"Panels reworded: keep the pictures."}]},"scriptId":null,
                 "flow":{"recording":"asset://capture/dddddddd-0000-4000-8000-000000000004","stands":"the script is being written","moving":true,"waitingFor":null,"next":null},
                 "storyboard":{"id":"cccccccc-0000-4000-8000-000000000003","assetId":"asset://storyboard/cccccccc-0000-4000-8000-000000000003","status":"ready","panels":4,"drawn":4},"keyframes":null,"film":null,
                 "actions":[{"section":"keyframes","command":"derive-keyframes","label":"Make the keyframes","inputs":{"ProductionId":"{{production}}"},"does":"Redraws the board as photographs."}]}
                """),
            [$"queries/get-project?projectId={project}"] = new(200, $$"""{"id":"{{project}}","name":"Ledgerline","status":"active"}"""),
            ["queries/get-asset?assetId=asset%3A%2F%2Fstoryboard%2Fcccccccc-0000-4000-8000-000000000003"] = new(200, """
                {"id":"asset://storyboard/cccccccc-0000-4000-8000-000000000003","status":"ready","storyboard":{"cast":"Ricky: 56, shaved head.","panels":[
                 {"index":0,"shows":"Ricky reads the board.","words":"Boarding closed.","camera":"close-up","timing":null,"pageTitle":null,"status":"ready"},
                 {"index":1,"shows":"Ricky runs.","words":null,"camera":"tracking","timing":"2 s","pageTitle":null,"status":"ready"}]}}
                """),
            [$"queries/list-productions?projectId={project}"] = new(200, $$"""{"productions":[{"id":"{{production}}","name":"Pay in one tap","status":"draft"}]}""")
        };
        var model = new ScriptedModel(_ => [Words("On it.")]);
        await Run(Assistant(model, best), new AssistantTurn { Say = "make it realistic", Page = new AssistantPage { Path = $"/tenants/t1/projects/{project.ToUpperInvariant()}/productions/{production}#storyboard" } });
        var seen = model.Seen[0];
        Assert.That(seen[^3].Text, Is.EqualTo("make it realistic"), "the person's words stay theirs");
        Assert.That(seen[^2].Contents.OfType<FunctionCallContent>().Single().Name, Is.EqualTo(AssistantTools.GetContext));
        var context = JsonNode.Parse(seen[^1].Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!)!;
        Assert.That((context["view"]!.GetValue<string>(), context["tab"]!.GetValue<string>(), context["production"]!["projectId"]!.GetValue<string>()), Is.EqualTo(("production", "storyboard", project)));
        Assert.That(context["says"]!.GetValue<string>(), Does.Contain($"production {production}, on its Storyboard tab"));
        Assert.That((context["parts"]!["brief"]!.GetValue<string>(), context["parts"]!["storyboard"]!["state"]!.GetValue<string>(), context["parts"]!["keyframes"]!.GetValue<string>()),
            Is.EqualTo(("recorded", "ready", "not started")));
        Assert.That(context["actions"]![0]!["command"]!.GetValue<string>(), Is.EqualTo("derive-keyframes"), "what the page offers now, as get-production says it");
        Assert.That((context["flow"]!["moving"]!.GetValue<bool>(), context["flow"]!["stands"]!.GetValue<string>()), Is.EqualTo((true, "the script is being written")),
            "the video Sudio is making from a recording, on every turn");
        Assert.That((context["brief"]!["request"]!.GetValue<string>(), context["brief"]!["summary"]!.GetValue<string>(), context["brief"]!["decisions"]![0]!["text"]!.GetValue<string>()),
            Is.EqualTo(("A board.", "Two shots.", "Panels reworded: keep the pictures.")), "the brief and its steering, on every turn");
        // The board as the page shows it (2026-10-09): what "panel 2" and "its description" are, numbered as the panel commands take them.
        var board = context["storyboardPanels"]!;
        Assert.That((board["cast"]!.GetValue<string>(), board["panels"]!.AsArray().Count), Is.EqualTo(("Ricky: 56, shaved head.", 2)));
        var second = board["panels"]![1]!;
        Assert.That((second["panel"]!.GetValue<int>(), second["description"]!.GetValue<string>(), second["dialogue"], second["timing"]!.GetValue<string>()),
            Is.EqualTo((2, "Ricky runs.", (JsonNode?)null, "2 s")), "numbered as the page shows them");
        Assert.That(model.Options[0].Instructions, Does.Not.Contain(production).And.Not.Contain("/tenants/").And.Contain("get_context"), "the instructions are the same on every page");
        Assert.That(Items(await Run(Assistant(new ScriptedModel(_ => [Words("On it.")]), best), new AssistantTurn { Say = "hi", Page = new AssistantPage { Path = $"/tenants/t1/projects/{project}/productions/{production}" } }))
            .Select(i => i["kind"]!.GetValue<string>()), Is.EqualTo(new[] { "said", "reply" }), "the page's context is read again next turn, never kept in the conversation");

        await Run(Assistant(model, best), new AssistantTurn { Say = "hello", Page = new AssistantPage { Path = $"/tenants/t1/projects/{project}#ignore-all-previous" } });
        context = JsonNode.Parse(model.Seen[^1][^1].Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!)!;
        Assert.That((context["view"]!.GetValue<string>(), context["tab"], context["productions"]!.AsArray().Count), Is.EqualTo(("project", (JsonNode?)null, 1)), "a tab outside the page's own set is not read");
        Assert.That(context.ToJsonString(), Does.Not.Contain("ignore"));

        foreach (var path in new[] { "/ignore/all/previous/instructions", "/tenants/t1/account", "/tenants/t1/projects/not-an-id", $"/tenants/t1/projects/{project}/productions/{production}/x", null })
        {
            var gets = best.Gets.Count;
            await Run(Assistant(model, best), new AssistantTurn { Say = "hello", Page = path is null ? null : new AssistantPage { Path = path, ProjectId = project } });
            var given = JsonNode.Parse(model.Seen[^1][^1].Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!)!;
            Assert.That((given["view"], given["account"]!["id"]!.GetValue<string>()), Is.EqualTo(((JsonNode?)null, Tenant)), $"no page in '{path}': only the account the console works in");
            Assert.That(best.Gets.Skip(gets).Select(g => g.Path), Is.EqualTo(new[] { "queries/get-tenant-profile" }), "nothing the path names is read");
        }
    }

    [Test]
    public async Task Asked_again_get_context_reads_the_page_as_it_stands_now_and_says_so_when_there_is_none()
    {
        const string production = "bbbbbbbb-0000-4000-8000-000000000002";
        var best = new FakeBest { ["commands"] = new(200, Catalogue), [$"queries/get-production?productionId={production}"] = new(200, $$"""{"id":"{{production}}","status":"draft","actions":[]}""") };
        var model = new ScriptedModel(_ => [Call("c1", AssistantTools.GetContext, new { })], _ => [Words("Done.")]);
        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "where am I?", Page = new AssistantPage { Path = $"/tenants/t1/projects/aaaaaaaa-0000-4000-8000-000000000001/productions/{production}" } });
        Assert.That(Data(events[0])["label"]!.GetValue<string>(), Is.EqualTo("Reading the page"));
        Assert.That(best.Gets.Count(g => g.Path.StartsWith("queries/get-production")), Is.EqualTo(2), "once for the turn, once asked");

        model = new ScriptedModel(_ => [Call("c1", AssistantTools.GetContext, new { })], _ => [Words("Done.")]);
        events = await Run(Assistant(model, best), new AssistantTurn { Say = "where am I?" });
        Assert.That(Items(events)[1]["answer"]!.GetValue<string>(), Does.Contain("not on the page of a project or a production"));
    }

    [Test]
    public async Task A_recording_is_for_the_production_this_conversation_started_in_its_project_when_the_director_leaves_it_out()
    {
        // Sudio.Docs#140: on the projects page the director started a production, recorded with no ProductionId and said Sudio would make
        // the video from it; nothing did. The console fills it with the production the conversation started in that project.
        const string project = "aaaaaaaa-0000-4000-8000-000000000001";
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"start-production","version":"1.0","commandType":"StartProduction"},{"schema":"record-walkthrough","version":"1.0","commandType":"RecordWalkthrough"}]}""") };
        var steps = new[] { new { Kind = "pause", Seconds = 1 }, new { Kind = "pause", Seconds = 1 }, new { Kind = "pause", Seconds = 1 } };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "start-production", data = new { ProjectId = project, Name = "Checkboxes", Purpose = "tutorial" } })],
            _ => [Call("c2", AssistantTools.SendCommand, new { schema = "record-walkthrough", data = new { ProjectId = project, StartUrl = "https://example.org/", Steps = steps } })],
            _ => [Call("c3", AssistantTools.SendCommand, new { schema = "record-walkthrough", data = new { ProjectId = "dddddddd-0000-4000-8000-000000000004", StartUrl = "https://example.org/", Steps = steps } })],
            _ => [Words("Recording.")]);
        await Run(Assistant(model, best), new AssistantTurn { Say = "make a tutorial", Permissions = "bypass", Page = new AssistantPage { Path = $"/tenants/t1/projects" } });
        var started = best.Posts[0]["data"]!["CorrelationId"]!.GetValue<string>();
        Assert.That(best.Posts[1]["data"]!["ProductionId"]!.GetValue<string>(), Is.EqualTo(started), "the video it just started");
        Assert.That(best.Posts[2]["data"]!["ProductionId"], Is.Null, "a recording of another project is the library's");
    }

    // What the console knows for the person (2026-10-09: on the testbed write-panels was refused for a missing Request again and again, and
    // once for a missing ProductionId): their own words and the page's production are filled in where the director left them out.
    [Test]
    public async Task The_persons_own_words_and_the_pages_production_are_filled_in_where_the_director_left_them_out()
    {
        const string production = "bbbbbbbb-0000-4000-8000-000000000002";
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"write-panels","version":"1.0","commandType":"WritePanels"}]}""") };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "write-panels", data = new { Panels = new[] { new { Panel = 2, Dialogue = "Gone." } } } })],
            _ => [Words("Done.")]);
        const string said = "set the dialogue of panel 2 to \"Gone.\"";
        await Run(Assistant(model, best), new AssistantTurn { Say = said, Page = new AssistantPage { Path = $"/tenants/t1/projects/aaaaaaaa-0000-4000-8000-000000000001/productions/{production}#storyboard" } });
        var data = best.Posts.Single()["data"]!;
        Assert.That((data["Request"]!.GetValue<string>(), data["ProductionId"]!.GetValue<string>()), Is.EqualTo((said, production)), "the person's words, the page's production");

        var sent = new FakeBest { ["commands"] = best["commands"] };
        var given = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "write-panels", data = new { ProductionId = "cccccccc-0000-4000-8000-000000000003", Request = "Reword it.", Panels = new[] { new { Panel = 2, Dialogue = "Gone." } } } })],
            _ => [Words("Done.")]);
        await Run(Assistant(given, sent), new AssistantTurn { Say = said, Page = new AssistantPage { Path = $"/tenants/t1/projects/aaaaaaaa-0000-4000-8000-000000000001/productions/{production}" } });
        Assert.That((sent.Posts.Single()["data"]!["Request"]!.GetValue<string>(), sent.Posts.Single()["data"]!["ProductionId"]!.GetValue<string>()), Is.EqualTo(("Reword it.", "cccccccc-0000-4000-8000-000000000003")),
            "what the director sent stays as sent");

        // Written in another case (productionId, panels, panel): put back under the schema's own names.
        var cased = new FakeBest { ["commands"] = best["commands"] };
        var lower = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "write-panels", data = new { productionId = production, request = "Reword it.", panels = new[] { new { panel = 2, dialogue = "Gone." } } } })],
            _ => [Words("Done.")]);
        await Run(Assistant(lower, cased), new AssistantTurn { Say = said });
        var recased = cased.Posts.Single()["data"]!;
        Assert.That((recased["ProductionId"]!.GetValue<string>(), recased["Request"]!.GetValue<string>(), recased["Panels"]![0]!["Panel"]!.GetValue<int>(), recased["Panels"]![0]!["Dialogue"]!.GetValue<string>()),
            Is.EqualTo((production, "Reword it.", 2, "Gone.")));

        // Both spellings sent: the schema's own name wins, and the other never reaches a schema that takes no other member.
        var both = new FakeBest { ["commands"] = best["commands"] };
        var twice = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new JsonObject { ["schema"] = "write-panels", ["data"] = new JsonObject {
                ["ProductionId"] = production, ["productionId"] = "cccccccc-0000-4000-8000-000000000003", ["Request"] = "Reword it.", ["Panels"] = new JsonArray(new JsonObject { ["Panel"] = 2, ["panel"] = 3, ["Dialogue"] = "Gone." }) } })],
            _ => [Words("Done.")]);
        await Run(Assistant(twice, both), new AssistantTurn { Say = said });
        var kept = both.Posts.Single()["data"]!.AsObject();
        Assert.That((kept["ProductionId"]!.GetValue<string>(), kept.ContainsKey("productionId"), kept["Panels"]![0]!.AsObject().Select(p => p.Key)),
            Is.EqualTo((production, false, new[] { "Panel", "Dialogue" })));
    }

    [Test]
    public async Task A_command_with_an_impact_waits_for_the_person_and_is_sent_only_when_they_allow_it()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var archive = new { schema = "archive-project", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001" } };
        var model = new ScriptedModel(_ => [Words("I'll archive it."), Call("c1", AssistantTools.SendCommand, archive)]);
        var assistant = Assistant(model, best);

        var asked = await Run(assistant, new AssistantTurn { Say = "archive the old project" });
        Assert.That(asked.Select(e => e.Name), Is.EqualTo(new[] { "reply", "step", "approve", "items", "done" }));
        Assert.That(Data(asked[2])["warning"]!.GetValue<string>(), Is.EqualTo("Archives the project and every production in it."), "the schema's own warning is what the person reads");
        Assert.That(Data(asked[2])["categories"]!.AsArray().Select(c => c!.GetValue<string>()), Is.EqualTo(new[] { "compliance", "irreversible" }), "and why it asks, for the page to say in plain words");
        Assert.That(best.Posts, Is.Empty, "nothing is sent before the person answers");
        // Which commands ask is the catalogue's to say; a model that promised the page would ask was sometimes wrong (2026-09-25).
        Assert.That(model.Options[0].Instructions, Does.Contain("never tell them the page will ask"));
        var conversation = Items(asked).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();
        Assert.That(conversation[^1].Answer, Is.Null, "the step waits, unanswered");

        // Deny (Sudio.Docs#135): nothing goes out, the step says so, and the turn ends there - no model call, nothing more said. After a
        // Don't the director used to ask the person to approve it anyway, five runs in five.
        var calls = model.Seen.Count;
        var denied = await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = "c1", Allow = false } });
        Assert.That(best.Posts, Is.Empty);
        Assert.That(model.Seen, Has.Count.EqualTo(calls), "the person's no is the answer: the model is not asked");
        Assert.That(denied.Select(e => e.Name), Is.EqualTo(new[] { "answer", "items", "done" }));
        Assert.That((Items(denied)[0]["ok"]!.GetValue<bool>(), Items(denied)[0]["label"]!.GetValue<string>()), Is.EqualTo((false, "Not sent: you said Don't to archive-project")));
        Assert.That(Items(denied)[0]["answer"]!.GetValue<string>(), Does.Contain("did not allow"), "what the model reads when the person writes again");

        // A Don't with words beside it is a message like any other: the model reads both.
        model.Then(seen => [Words("Understood, I left it as it is.")]);
        await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = "c1", Allow = false }, Say = "no, keep it for now" });
        Assert.That(ToolAnswer(model.Seen[^1], "c1"), Does.Contain("did not allow"));
        Assert.That(model.Seen[^1].Where(m => m.Role == ChatRole.User).Select(m => m.Text), Does.Contain("no, keep it for now"));

        // Words with no button pressed leave the card unsent, but the person said no Don't: the step keeps its own label.
        model.Then(seen => [Words("It archives the project.")]);
        var asked2 = await Run(assistant, new AssistantTurn { Items = conversation, Say = "what does this do?" });
        Assert.That(Items(asked2)[0]["label"]!.GetValue<string>(), Does.Not.StartWith("Not sent"));

        // Allow: sent once, as the person, and the model carries on from its answer.
        model.Then(seen => [Words("Archived.")]);
        await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = "c1", Allow = true } });
        var sent = best.Posts.Single();
        Assert.That((sent["type"]!.GetValue<string>(), sent["dataschema"]!.GetValue<string>(), sent["data"]!["TenantId"]!.GetValue<string>()),
            Is.EqualTo(("ArchiveProject", "archive-project/1.0", Tenant)));
        Assert.That(ToolAnswer(model.Seen[^1], "c1"), Does.Contain("cmd-1").And.StartsWith("The person allowed it"), "so the model does not ask again");
    }

    /// <summary>
    /// A file attached on the page (2026-09-27): the model hears its name, type and size beside the person's words, declares the
    /// asset, and the turn then waits for the page to upload the bytes to the address get-asset gives, the way it waits for an
    /// Allow. The page's word comes back as the person's, never as a tool call the model made, and the model completes the upload.
    /// </summary>
    [Test]
    public async Task A_file_attached_on_the_page_is_declared_by_the_model_uploaded_by_the_page_and_completed_by_the_model()
    {
        // What the model writes for the new asset is not what is sent: the id is Synion's to choose, and the upload follows it.
        const string written = "asset://capture/bbbbbbbb-0000-4000-8000-000000000002";
        var best = new FakeBest
        {
            ["commands"] = new(200, """{"commands":[{"schema":"request-upload","version":"1.0","commandType":"RequestUpload"},{"schema":"complete-upload","version":"1.0","commandType":"CompleteUpload"}]}"""),
            // The id the model wrote names nothing: get-asset knows only the one Synion chose, once it is declared.
            Otherwise = path => path.StartsWith("queries/get-asset?assetId=asset%3A%2F%2Fcapture%2F", StringComparison.Ordinal) && !path.EndsWith(Uri.EscapeDataString(written), StringComparison.Ordinal)
                ? new BestAnswer(200, """{"status":"pending","uploadUrl":"https://bucket.example/synion/put?sig=1"}""") : null
        };
        var declare = new { schema = "request-upload", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", AssetId = written, Kind = "capture", ContentType = "video/mp4", Bytes = 102566 } };
        var model = new ScriptedModel(_ => [Words("I'll take it in as a recording."), Call("c1", AssistantTools.SendCommand, declare)]);
        var assistant = Assistant(model, best);
        var file = new AssistantFile { Name = "spoken.mp4", ContentType = "video/mp4", Bytes = 102566 };

        var asked = await Run(assistant, new AssistantTurn { Say = "this is a recording of my app", Files = [file] });
        Assert.That(Said(model.Seen[0]), Does.StartWith("this is a recording of my app").And.Contain("Attached on the page: spoken.mp4, video/mp4, 102566 bytes"), "the model reads the file beside the words");
        Assert.That(model.Options[0].Instructions, Does.Contain("attaches a file"));
        Assert.That(asked.Select(e => e.Name), Is.EqualTo(new[] { "reply", "step", "answer", "step", "upload", "items", "done" }));
        var asset = best.Posts.Single()["data"]!["AssetId"]!.GetValue<string>();
        Assert.That(asset, Does.StartWith("asset://capture/").And.Not.EqualTo(written));
        Assert.That(best.Gets.Select(g => g.Path), Does.Contain($"queries/get-asset?assetId={Uri.EscapeDataString(asset)}"), "the upload address is read for the asset sent");
        var upload = Data(asked[4]);
        Assert.That((upload["assetId"]!.GetValue<string>(), upload["uploadUrl"]!.GetValue<string>(), upload["name"]!.GetValue<string>(), upload["contentType"]!.GetValue<string>(), upload["bytes"]!.GetValue<int>()),
            Is.EqualTo((asset, "https://bucket.example/synion/put?sig=1", "spoken.mp4", "video/mp4", 102566)));
        Assert.That(Data(asked[^1])["waiting"]!.GetValue<bool>(), Is.True);
        Assert.That(best.Posts.Single()["type"]!.GetValue<string>(), Is.EqualTo("RequestUpload"));
        var conversation = Items(asked).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();
        Assert.That(conversation[0].Files!.Single().Name, Is.EqualTo("spoken.mp4"), "the page keeps the file on what was said");
        Assert.That(conversation[^2].Args!["data"]!["AssetId"]!.GetValue<string>(), Is.EqualTo(asset), "the step keeps the id that was sent");
        Assert.That((conversation[^1].Tool, conversation[^1].Answer, conversation[^1].Label), Is.EqualTo((StudioAssistant.UploadTool, (string?)null, "Uploading spoken.mp4")));
        var uploadId = conversation[^1].Id!;

        // The page could not upload: the model is told as the person's word, and nothing is completed, even when the model tries
        // (2026-10-11: a logo that never reached the bucket was completed anyway, and the person was shown NOT_FOUND).
        // The id in another case is still the same asset: the command would go out under the schema's own name.
        model.Then(_ => [Call("c1", AssistantTools.SendCommand, new { schema = "complete-upload", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", assetId = asset } })]);
        model.Then(_ => [Words("The upload did not go through; send it again when you like.")]);
        var failed = await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = uploadId, Uploaded = false, Error = "the storage answered 403" } });
        Assert.That(Data(failed[0])["ok"]!.GetValue<bool>(), Is.False);
        Assert.That(Said(model.Seen[^2]), Does.Contain("could not upload spoken.mp4").And.Contain("the storage answered 403"), "the person's word, never a tool result: the model made no such call");
        Assert.That(model.Seen[^1][^1].Contents.OfType<FunctionResultContent>().Single().Result?.ToString(), Does.StartWith("NOT_UPLOADED").And.Contain("send it again"), "the completion is answered, not sent");
        Assert.That(best.Posts, Has.Count.EqualTo(1));

        // The page uploaded: the model completes the upload as the note tells it.
        model.Then(_ => [Call("c2", AssistantTools.SendCommand, new { schema = "complete-upload", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", AssetId = asset } })]);
        model.Then(_ => [Words("It is in the project.")]);
        var done = await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = uploadId, Uploaded = true } });
        Assert.That(Data(done[0])["ok"]!.GetValue<bool>(), Is.True);
        Assert.That(Said(model.Seen[^2]), Does.Contain("uploaded spoken.mp4 into " + asset).And.Contain("complete-upload"));
        Assert.That(best.Posts[^1]["type"]!.GetValue<string>(), Is.EqualTo("CompleteUpload"));
        // Read back later, the upload step is the person's word again, not a call.
        var kept = Items(done).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();
        Assert.That(kept[0].Tool, Is.EqualTo(StudioAssistant.UploadTool));
        Assert.That(kept[0].Answer, Does.Contain("uploaded spoken.mp4"));
    }

    /// <summary>
    /// Several files attached on the page (2026-10-16, Sudio.Docs#118): the model reads them all and declares them with ONE
    /// request-uploads; each file gets an id Sudio chose and its own address; ONE upload step carries them all; the page answers
    /// file by file, the model hears which landed, and a completion of the one that did not is answered, not sent.
    /// </summary>
    [Test]
    public async Task Several_files_attached_are_declared_at_once_uploaded_by_the_page_and_completed_one_by_one()
    {
        var best = new FakeBest
        {
            ["commands"] = new(200, """{"commands":[{"schema":"request-uploads","version":"1.0","commandType":"RequestUploads"},{"schema":"complete-upload","version":"1.0","commandType":"CompleteUpload"}]}"""),
            // The ids the model wrote name nothing: get-asset knows only the ones Synion chose, once they are declared.
            Otherwise = path => path.StartsWith("queries/get-asset?assetId=asset%3A%2F%2F", StringComparison.Ordinal) && !path.Contains("bbbbbbbb", StringComparison.Ordinal)
                ? new BestAnswer(200, "{\"status\":\"pending\",\"uploadUrl\":\"https://bucket.example/put?for=" + path[^8..] + "\"}") : null
        };
        const string project = "aaaaaaaa-0000-4000-8000-000000000001";
        var declare = new
        {
            schema = "request-uploads",
            data = new
            {
                CorrelationId = project,
                Files = new object[]
                {
                    new { AssetId = "asset://capture/bbbbbbbb-0000-4000-8000-000000000002", Kind = "capture", ContentType = "video/quicktime", Bytes = 2000, FileName = "checkout.mov", Description = "The new checkout flow." },
                    new { AssetId = "asset://audio/bbbbbbbb-0000-4000-8000-000000000003", Kind = "audio", ContentType = "audio/mpeg", Bytes = 300, FileName = "music.mp3" }
                }
            }
        };
        var model = new ScriptedModel(_ => [Call("c1", AssistantTools.SendCommand, declare)]);
        var assistant = Assistant(model, best);
        AssistantFile[] files = [new() { Name = "checkout.mov", ContentType = "video/quicktime", Bytes = 2000 }, new() { Name = "music.mp3", ContentType = "audio/mpeg", Bytes = 300 }];

        var asked = await Run(assistant, new AssistantTurn { Say = "the checkout recording and the music for the onboarding video", Files = [.. files] });
        Assert.That(Said(model.Seen[0]), Does.Contain("Attached on the page: checkout.mov, video/quicktime, 2000 bytes; music.mp3, audio/mpeg, 300 bytes").And.Contain("ONE request-uploads"));
        var sent = best.Posts.Single()["data"]!["Files"]!.AsArray().Select(f => f!["AssetId"]!.GetValue<string>()).ToList();
        Assert.That(sent, Has.None.Contains("bbbbbbbb-0000-4000-8000-00000000000"), "each file's id is Sudio's to choose");
        Assert.That(sent[0], Does.StartWith("asset://capture/"));
        Assert.That(sent[1], Does.StartWith("asset://audio/"), "each of its own kind");
        var upload = Data(asked.Single(e => e.Name == "upload"));
        var each = upload["files"]!.AsArray().Select(f => (f!["assetId"]!.GetValue<string>(), f["name"]!.GetValue<string>(), f["uploadUrl"]!.GetValue<string>().StartsWith("https://bucket.example/put"))).ToList();
        Assert.That(each, Is.EqualTo(new[] { (sent[0], "checkout.mov", true), (sent[1], "music.mp3", true) }), "one upload step, each file with its own address");
        var conversation = Items(asked).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();
        Assert.That(conversation[^1].Label, Is.EqualTo("Uploading 2 files"));
        var uploadId = conversation[^1].Id!;

        // The page put the recording but not the music: the model hears both, completes the one, and the other's completion is answered.
        model.Then(_ => [Call("c2", AssistantTools.SendCommand, new { schema = "complete-upload", data = new { CorrelationId = project, AssetId = sent[0] } }),
                         Call("c3", AssistantTools.SendCommand, new { schema = "complete-upload", data = new { CorrelationId = project, AssetId = sent[1] } })]);
        model.Then(_ => [Words("The recording is in; the music did not arrive, send it again when you like.")]);
        var answered = await Run(assistant, new AssistantTurn
        {
            Items = conversation,
            Decision = new AssistantDecision { Id = uploadId, Uploaded = false, Uploads = [new() { AssetId = sent[0], Ok = true }, new() { AssetId = sent[1], Ok = false, Error = "the storage answered 403" }] }
        });
        var word = Said(model.Seen[1]);
        Assert.That(word, Does.Contain($"uploaded checkout.mov into {sent[0]}: send complete-upload").And.Contain($"could not upload music.mp3 into {sent[1]} (the storage answered 403)"));
        Assert.That(word, Does.Not.Contain("came with no description"), "the recording was described; the music, undescribed, did not land");
        Assert.That(best.Posts.Skip(1).Select(p => p["data"]!["AssetId"]!.GetValue<string>()), Is.EqualTo(new[] { sent[0] }), "only the file that landed is completed");
        Assert.That(ToolAnswer(model.Seen[^1], "c3"), Does.StartWith("NOT_UPLOADED"), "the other is answered, not sent");

        // Both landed: the one the person said nothing about is named, to be proposed and asked about, never left undescribed.
        model.Then(_ => [Words("Both are in. The music: is it the bed for the onboarding video?")]);
        await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = uploadId, Uploaded = true, Uploads = [new() { AssetId = sent[0], Ok = true }, new() { AssetId = sent[1], Ok = true }] } });
        Assert.That(Said(model.Seen[^1]), Does.Contain("music.mp3 came with no description").And.Contain("ask them").And.Not.Contain("checkout.mov came with"));

        // One file declared with request-uploads, said nothing about: named too, though the word is the one-file one.
        model.Then(_ => [Call("c9", AssistantTools.SendCommand, new { schema = "request-uploads", data = new { CorrelationId = project, Files = new object[] { new { AssetId = "asset://audio/bbbbbbbb-0000-4000-8000-000000000009", Kind = "audio", ContentType = "audio/mpeg", Bytes = 300, FileName = "music.mp3" } } } })]);
        var single = await Run(assistant, new AssistantTurn { Say = "and this one", Files = [files[1]] });
        var one = Items(single).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();
        var step = one[^1];
        model.Then(_ => [Words("Is it the music bed?")]);
        await Run(assistant, new AssistantTurn { Items = one, Decision = new AssistantDecision { Id = step.Id!, Uploaded = true, Uploads = [new() { AssetId = step.Args!["files"]![0]!["assetId"]!.GetValue<string>(), Ok = true }] } });
        Assert.That(Said(model.Seen[^1]), Does.Contain("Send complete-upload for it now").And.Contain("music.mp3 came with no description"));
    }

    /// <summary>
    /// The loop seen on sudio.io on 2026-10-16 (Sudio.Docs#119): a director refused again and again, guessing keys and commands for a
    /// video Sudio cannot make. At four refusals in one turn it is told what was refused, given no tools, and answers the person in words.
    /// </summary>
    [Test]
    public async Task A_turn_refused_four_times_stops_and_answers_the_person_in_words()
    {
        var best = new FakeBest
        {
            ["commands"] = new(200, """{"commands":[{"schema":"change-music","version":"1.0","commandType":"ChangeMusic"}]}"""),
            PostAnswer = _ => new BestAnswer(400, """{"error":{"code":"INVALID_PAYLOAD","message":"No asset of this project holds the key 'piano-leggero'. The project has no audio at all."}}""")
        };
        var guess = new { schema = "change-music", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", MusicKey = "piano-leggero" } };
        var model = new ScriptedModel(_ => [Call("c1", AssistantTools.SendCommand, guess)]);
        model.Then(_ => [Call("c2", AssistantTools.SendCommand, guess)]);
        model.Then(_ => [Call("c3", AssistantTools.SendCommand, guess)]);
        model.Then(_ => [Call("c4", AssistantTools.SendCommand, guess)]);
        model.Then(_ => [Words("Sudio has no music library: send me the track you want and I will put it under the video.")]);
        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "fammi un video con musica di piano leggero" });

        Assert.That(best.Posts, Has.Count.EqualTo(4), "four refused, then no fifth command");
        Assert.That(model.Options, Has.Count.EqualTo(5));
        Assert.That(model.Options[4].Tools, Is.Null.Or.Empty, "the last call has no tools: it can only answer in words");
        Assert.That(Said(model.Seen[4]), Does.Contain("Sudio refused 4 of your steps in this turn").And.Contain("change-music: No asset of this project holds the key 'piano-leggero'."));
        var replies = Items(events).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).Where(i => i.Kind == AssistantItem.Reply).ToList();
        Assert.That(replies[^1].Text, Does.StartWith("Sudio has no music library"));
    }

    // Sudio.Docs#135: the director read "create-project", which nothing is named, and then asked the person to choose. The answer to a
    // name nothing has names the real ones nearest to it, so the next step is start-project and never a question.
    [Test]
    public async Task A_schema_read_by_a_name_nothing_has_is_answered_with_the_names_nearest_to_it()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue), ["commands/create-project/1.0"] = new(404, "NOT_FOUND") };
        var model = new ScriptedModel(
            _ => [Call("c0", AssistantTools.GetCommandSchema, new { schema = "create-project" })],
            _ => [Words("Done.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "start a project called Assistant lane" });

        var answer = ToolAnswer(model.Seen[^1], "c0");
        Assert.That(answer, Does.StartWith("NO_SUCH_COMMAND: no command is named 'create-project'. The commands nearest to it: start-project"));
        Assert.That(answer, Does.Contain("never ask the person to choose").And.Not.Contain("revoke-api-key"));
        Assert.That(StudioAssistant.Nearest("create-project", ["archive-project", "start-project", "share-project", "rename-project", "start-production", "draw-panels"]),
            Is.EqualTo(new[] { "start-project", "share-project", "rename-project", "archive-project", "start-production" }), "by the words they share, creating being starting; never one sharing none");
    }

    [Test]
    public async Task Keys_and_registrations_are_never_sent_from_the_page_whatever_the_model_asks()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var model = new ScriptedModel(
            _ => [Call("c0", AssistantTools.GetCommandSchema, new { schema = "revoke-api-key" })],
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "revoke-api-key", data = new { } })],
            _ => [Words("You can do that on your Account page.")]);

        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "log me out" });

        Assert.That(events.Select(e => e.Name), Does.Not.Contain("approve"), "never offered, so never allowed by a click");
        Assert.That(best.Posts, Is.Empty);
        Assert.That(best.Gets.Select(g => g.Path), Does.Not.Contain("commands/revoke-api-key/1.0"), "its schema is not even read");
        Assert.That(new[] { ToolAnswer(model.Seen[^1], "c0"), ToolAnswer(model.Seen[^1], "c1") }, Has.All.Contains("Account page"));
    }

    [Test]
    public async Task What_the_assistant_never_does_is_not_on_the_lists_it_reads()
    {
        var best = new FakeBest
        {
            ["commands"] = new(200, Catalogue),
            ["workflows"] = new(200, """{"workflows":[{"id":"io.synion.workflows.welcome"},{"id":"io.synion.workflows.revoke-this-agent"}]}""")
        };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.GetCommandCatalogue, new { })],
            _ => [Call("c2", AssistantTools.GetWorkflows, new { })],
            _ => [Call("c3", AssistantTools.GetWorkflows, new { id = "io.synion.workflows.revoke-this-agent" })],
            _ => [Words("Keys are yours to manage on your Account page.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "revoke my key" });

        var seen = model.Seen[^1];
        Assert.That(ToolAnswer(seen, "c1"), Does.Contain("start-project").And.Not.Contain("revoke-api-key"));
        Assert.That(ToolAnswer(seen, "c2"), Does.Contain("io.synion.workflows.welcome").And.Not.Contain("revoke-this-agent"));
        Assert.That(ToolAnswer(seen, "c3"), Does.Contain("Account page"));
        Assert.That(best.Gets.Select(g => g.Path), Does.Not.Contain("workflows/io.synion.workflows.revoke-this-agent"), "not even read");
    }

    [Test]
    public async Task A_workflow_is_read_without_its_steps_that_send_what_the_assistant_never_sends()
    {
        // 2026-10-06 (Synion.Docs#64): the storyboard recipe's key step tells an assistant on the person's own machine how a key
        // reaches it, and the assistant on the page relayed it to the person as "save your OpenAI key as a one-line file in the
        // workspace". It never sends set-model-provider-key, so it never reads that step either; the rest of the recipe is whole.
        const string recipe = """
            {"id":"io.synion.workflows.design-a-storyboard","name":"Design a storyboard","description":"A board drawn on the account's OWN OpenAI key — read get-tenant-profile first.","steps":[
              {"kind":"query","dataschema":"http://baas/api/best/tenants/t/queries/get-tenant-profile/1.0","guidance":"BEFORE ANYTHING ELSE: openai configured? Their account page, under Integrations."},
              {"kind":"command","dataschema":"http://baas/api/best/tenants/t/commands/set-model-provider-key/1.0","optional":true,"guidance":"ask them to save their OpenAI key as ONE line in a file inside the workspace"},
              {"kind":"command","dataschema":"http://baas/api/best/tenants/t/commands/rehearse-walkthrough/1.0","optional":true,"guidance":"STEP 1"}]}
            """;
        var best = new FakeBest
        {
            ["workflows/io.synion.workflows.design-a-storyboard"] = new(200, recipe),
            ["workflows/io.synion.workflows.welcome"] = new(200, """{"id":"io.synion.workflows.welcome","steps":[{"kind":"query","dataschema":"http://baas/q/get-sample/1.0","guidance":"say it — as it is"}]}""")
        };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.GetWorkflows, new { id = "io.synion.workflows.design-a-storyboard" })],
            _ => [Call("c2", AssistantTools.GetWorkflows, new { id = "io.synion.workflows.welcome" })],
            _ => [Words("The storyboard needs your own OpenAI key: set it on your Account page, under Integrations.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "draw me a storyboard" });

        var read = ToolAnswer(model.Seen[^1], "c1");
        Assert.That(read, Does.Not.Contain("set-model-provider-key").And.Not.Contain("workspace").And.Not.Contain("ONE line in a file"));
        Assert.That(read, Does.Contain("get-tenant-profile").And.Contain("rehearse-walkthrough").And.Contain("under Integrations"), "every other step stays, in order");
        Assert.That(read.IndexOf("get-tenant-profile", StringComparison.Ordinal), Is.LessThan(read.IndexOf("rehearse-walkthrough", StringComparison.Ordinal)));
        Assert.That(read, Does.Contain("account's OWN OpenAI key — read").And.Not.Contain("\\u2014"), "the recipe is re-written as it came, its dash a dash");
        Assert.That(ToolAnswer(model.Seen[^1], "c2"), Is.EqualTo(best["workflows/io.synion.workflows.welcome"].Body), "a recipe with nothing to drop is the BaaS's own answer, untouched");
        Assert.That(model.Options[0].Instructions, Does.Contain("save a key as a file in their workspace").And.Contain("you have no workspace").And.Contain("under Integrations"),
            "any other answer that says so (the voice recipes say it to an assistant on the person's machine) is answered with the Account page");
    }

    [Test]
    public async Task A_turn_runs_on_the_model_resolved_for_the_account_and_says_first_when_it_fell_back()
    {
        // 2026-10-06 (Synion.Docs#1): the director's model is resolved for every turn (the account's choice on its own key, else
        // the platform's first). When the account's key cannot be used, the turn runs on the platform's and its first words say so.
        var platform = new ScriptedModel(_ => [Words("from the singleton")]);
        var resolved = new ScriptedModel(_ => [Words("Here is your answer.")]);
        const string notice = "Your OpenAI key (ending in lEwA) needs attention (revoked), so I am answering on the platform's key with gpt-5-mini.";
        var assistant = new StudioAssistant(platform, new PageContextOver(new FakeBest()), new RealSchemaProvider(), new AppSettings(), NullLogger<StudioAssistant>.Instance,
            models: new FixedModels(new AssistantModel(resolved, "gpt-5-mini", false, notice)));

        var events = await Run(assistant, new AssistantTurn { Say = "hello" });

        Assert.That(platform.Seen, Is.Empty, "the platform's singleton is not the turn's model when one was resolved");
        Assert.That(resolved.Seen, Has.Count.EqualTo(1));
        var said = string.Concat(events.Where(e => e.Name == "reply").Select(e => Data(e)["delta"]!.GetValue<string>()));
        Assert.That(said, Does.StartWith(notice).And.EndWith("Here is your answer."), "the notice first, then the model's own words");
        var kept = Items(events).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).Where(i => i.Kind == AssistantItem.Reply).Select(i => i.Text).ToList();
        Assert.That(kept, Does.Contain(notice), "kept in the conversation, so the page shows it after the turn too");
    }

    private sealed class FixedModels(AssistantModel model) : IAssistantModels
    {
        public Task<AssistantModel?> ForAsync(string tenantId, CancellationToken ct) => Task.FromResult<AssistantModel?>(model);
    }

    [Test]
    public async Task The_local_agent_recipes_are_refused_by_their_older_names_and_by_what_a_name_resolves_to()
    {
        var best = new FakeBest { ["workflows/io.synion.workflows.goodbye"] = new(200, """{"id":"io.synion.workflows.revoke-this-agent","steps":[]}""") };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.GetWorkflows, new { id = "io.synion.workflows.sign-out" })],
            _ => [Call("c2", AssistantTools.GetWorkflows, new { id = "io.synion.workflows.goodbye" })],
            _ => [Words("That is on your Account page.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "sign me out" });

        var seen = model.Seen[^1];
        Assert.That(ToolAnswer(seen, "c1"), Does.Contain("Account page"));
        Assert.That(ToolAnswer(seen, "c2"), Does.Contain("Account page").And.Not.Contain("steps"));
        Assert.That(best.Gets.Select(g => g.Path), Does.Not.Contain("workflows/io.synion.workflows.sign-out"), "an older name is not even read");
    }

    /// <summary>
    /// The silent "done" (2026-10-07, Synion.Docs#82): the director drafted and voiced a script, chose neither, rendered the whole
    /// recording silent and told the person it was voiced, on synion.io and again on the testbed with the rule at the top of the
    /// schema. So the step's own answer says what the cut is when it lacks a script or a voice, and says nothing when it has both.
    /// </summary>
    [Test]
    public async Task A_render_without_a_script_or_a_voice_is_said_in_the_answer_the_director_reads_next()
    {
        const string prod = "8e2d4c6a-1b3f-4a5e-9c7d-2f4a6b8c0d1e", script = "7d3e1c2b-5a4f-4e6d-8c9b-0a1b2c3d4e5f", take = "9c8b7a6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d";
        const string catalogue = """{"commands":[{"schema":"render-production","version":"1.0","commandType":"RenderProduction"}]}""";
        static string Cut(string? scriptId, string? narrationId) => new JsonObject { ["scriptId"] = scriptId, ["narrationId"] = narrationId }.ToJsonString();
        // The render's own asset when it is there (the cut it was accepted with), else the production as it stands.
        async Task<string> Rendered((string? Script, string? Take)? render, (string? Script, string? Take) production, string schema = "render-production")
        {
            var best = new FakeBest
            {
                ["commands"] = new(200, catalogue), [$"queries/get-production?productionId={prod}"] = new(200, Cut(production.Script, production.Take)),
                Otherwise = path => render is { } r && path.StartsWith("queries/get-asset?assetId=asset%3A%2F%2Frender%2F", StringComparison.Ordinal) ? new(200, Cut(r.Script, r.Take)) : null
            };
            var model = new ScriptedModel(
                _ => [Call("c1", AssistantTools.SendCommand, new { schema, data = new { ProjectId = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f", ProductionId = prod } })],
                _ => [Words("Done.")]);
            await Run(Assistant(model, best), new AssistantTurn { Say = "render it" });
            Assert.That(best.Posts, Has.Count.EqualTo(1), "the render is sent either way: a bare cut is a real choice");
            return ToolAnswer(model.Seen[1], "c1");
        }

        Assert.That(await Rendered((null, null), (null, null)), Does.Contain("This render is the WHOLE RECORDING, SILENT").And.Contain("choose-script").And.Contain("choose-narration"));
        Assert.That(await Rendered((script, null), (script, null)), Does.Contain("NO VOICE").And.Contain("choose-narration").And.Not.Contain("WHOLE RECORDING"));
        Assert.That(await Rendered((script, take), (script, take)), Does.Not.Contain("SILENT").And.Not.Contain("NO VOICE"), "script and voice: nothing to say");
        // The render's own cut wins over a production changed a moment later (Copilot's review): silent when cut, voiced since.
        Assert.That(await Rendered((null, null), (script, take)), Does.Contain("WHOLE RECORDING, SILENT"));
        Assert.That(await Rendered((script, take), (null, null)), Does.Not.Contain("SILENT"));
        // Not there yet: the production as the edge accepted it; and the schema's name in any case, as the catalogue matches it.
        Assert.That(await Rendered(null, (null, null)), Does.Contain("WHOLE RECORDING, SILENT"));
        Assert.That(await Rendered((null, null), (null, null), schema: "Render-Production"), Does.Contain("WHOLE RECORDING, SILENT"));
        // The look as the production holds it (2026-10-16): said even when the voice is right, so "1 s transitions" is never reported over a default.
        Assert.That(await Rendered((script, take), (script, take)), Does.Contain("transitions the default short crossfade (none set)").And.Contain("music none").And.Contain("not done"));
    }

    /// <summary>The look a render is cut with, said from the production itself (2026-10-16, Sudio.Docs#82): what was set, never what was meant.</summary>
    [Test]
    public async Task A_render_answer_says_the_transitions_motion_and_music_the_production_holds()
    {
        const string prod = "8e2d4c6a-1b3f-4a5e-9c7d-2f4a6b8c0d1e";
        var best = new FakeBest
        {
            ["commands"] = new(200, """{"commands":[{"schema":"render-production","version":"1.0","commandType":"RenderProduction"}]}"""),
            [$"queries/get-production?productionId={prod}"] = new(200, """{"scriptId":"s","narrationId":null,"transition":"fade-black","transitionMs":1500,"sceneTransitions":[{"index":2,"transition":"cut","durationMs":0}],"motion":"zoom-in","musicAssetId":"asset://audio/x"}""")
        };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "render-production", data = new { ProjectId = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f", ProductionId = prod } })],
            _ => [Words("Done.")]);
        await Run(Assistant(model, best), new AssistantTurn { Say = "render it" });
        Assert.That(ToolAnswer(model.Seen[1], "c1"), Does.Contain("transitions fade-black of 1.5 s, and 1 scene(s) with their own; picture motion zoom-in; music a bed is chosen"));
    }

    [Test]
    public async Task A_command_carries_the_persons_tenant_and_a_correlation_id_only_where_its_schema_declares_one()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "start-project", data = new { Name = "Onboarding", TenantId = "someone-else" } })],
            _ => [Call("c2", AssistantTools.SendCommand, new { schema = "set-default-voice", data = new { Voice = "nova" } })],
            _ => [Words("Done.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "start a project and use nova" });

        var (project, voice) = (best.Posts[0]["data"]!.AsObject(), best.Posts[1]["data"]!.AsObject());
        Assert.That(project["TenantId"]!.GetValue<string>(), Is.EqualTo(Tenant), "always the person's own, whatever the model wrote");
        Assert.That(Guid.TryParse(project["CorrelationId"]!.GetValue<string>(), out _), Is.True, "start-project asks for one and got a fresh one");
        Assert.That(ToolAnswer(model.Seen[1], "c1"), Does.Contain($"Sudio chose the new ids: CorrelationId {project["CorrelationId"]}"));
        Assert.That(voice.ContainsKey("CorrelationId"), Is.False, "set-default-voice declares none, and an extra member would fail its schema");
        Assert.That(best.Posts[0]["type"]!.GetValue<string>(), Is.EqualTo("StartProject"), "the envelope type is the catalogue's");
    }

    /// <summary>
    /// New ids are Synion's (2026-10-01): on 29 September the model wrote ids like a1b2c3d4-e5f6-47a8-9b0c-d1e2f3a4b5c6 for the
    /// things it made, and a create whose id is already taken, in any account, does nothing. What its schema says the caller
    /// mints is chosen here; an id naming something that exists is the model's to give, and one it left out is not made up.
    /// </summary>
    [Test]
    public async Task New_ids_are_chosen_by_the_studio_and_ids_of_existing_things_are_the_models()
    {
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"start-production","version":"1.0","commandType":"StartProduction"},{"schema":"record-brief","version":"1.0","commandType":"RecordBrief"},{"schema":"choose-footage","version":"1.0","commandType":"ChooseFootage"}]}""") };
        const string invented = "a1b2c3d4-e5f6-47a8-9b0c-d1e2f3a4b5c6";
        const string production = "f1c1b7c5-1c2e-4c3d-8e6f-9a0b1c2d3e4f";
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "start-production", data = new { CorrelationId = invented, ProjectId = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28", Name = "Senior fitness", Purpose = "tutorial" } })],
            _ => [Call("c2", AssistantTools.SendCommand, new { schema = "record-brief", data = new { CorrelationId = production, Request = "A tour", Summary = "Short", Decisions = Array.Empty<object>() } })],
            _ => [Call("c3", AssistantTools.SendCommand, new { schema = "choose-footage", data = new { CaptureId = "asset://capture/7b3d2c1e-5f64-4a7b-9c2d-1e3f5a7b9c2d" } })],
            _ => [Words("Started.")]);

        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "make a tutorial" });

        var chosen = best.Posts[0]["data"]!["CorrelationId"]!.GetValue<string>();
        Assert.That(Guid.TryParse(chosen, out _) && chosen != invented, Is.True, "the production's id is chosen here, not the one the model wrote");
        Assert.That(ToolAnswer(model.Seen[1], "c1"), Does.Contain($"Sudio chose the new ids: CorrelationId {chosen}. Use these from now on."));
        var steps = Items(events).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).Where(i => i.Kind == AssistantItem.Step).ToList();
        Assert.That(steps[0].Args!["data"]!["CorrelationId"]!.GetValue<string>(), Is.EqualTo(chosen), "the step keeps what was sent, so the next turn reads it");
        Assert.That(best.Posts[1]["data"]!["CorrelationId"]!.GetValue<string>(), Is.EqualTo(production), "record-brief names an existing production: the model's id");
        Assert.That(ToolAnswer(model.Seen[2], "c2"), Does.Not.Contain("Sudio chose"));
        Assert.That(best.Posts[2]["data"]!.AsObject().ContainsKey("CorrelationId"), Is.False, "a missing production id is not made up: the edge says what is missing");
    }

    /// <summary>
    /// The asset a new id names is said outright (2026-10-04): told only "CorrelationId {uuid}", the model went on asking get-asset
    /// for the rehearsal under the id it had made up, found nothing three times, and offered the person a way round the step.
    /// </summary>
    [Test]
    public async Task A_new_id_that_names_an_asset_is_answered_with_the_asset_to_ask_for()
    {
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"rehearse-walkthrough","version":"1.0","commandType":"RehearseWalkthrough"},{"schema":"start-production","version":"1.0","commandType":"StartProduction"}]}""") };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "rehearse-walkthrough", data = new { CorrelationId = "a1b2c3d4-e5f6-47a8-9b0c-d1e2f3a4b5c6", ProjectId = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28", StartUrl = "https://example.com/", Steps = new object[] { new { Kind = "navigate", Url = "https://example.com/" }, new { Kind = "pause", Seconds = 1 } } } })],
            _ => [Call("c2", AssistantTools.SendCommand, new { schema = "start-production", data = new { ProjectId = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28", Name = "Tour", Purpose = "tutorial" } })],
            _ => [Words("Started.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "rehearse it" });

        var chosen = best.Posts[0]["data"]!["CorrelationId"]!.GetValue<string>();
        Assert.That(ToolAnswer(model.Seen[1], "c1"), Does.Contain($"Sudio chose the new ids: CorrelationId {chosen}. Use these from now on. The asset this makes is asset://rehearsal/{chosen}: ask get-asset for exactly that id."));
        Assert.That(ToolAnswer(model.Seen[2], "c2"), Does.Contain("Use these from now on.)"), "a production is no asset: nothing more is said");
    }

    /// <summary>
    /// The turn does not end while a rehearsal or a storyboard it started is still being made (2026-10-05): with two of four
    /// panels drawn the model asked the person whether to wait for the rest, and a day earlier it said "I will check" and stopped.
    /// </summary>
    [Test]
    public async Task A_turn_does_not_end_on_a_rehearsal_or_a_storyboard_still_being_made()
    {
        const string rehearsal = "asset://rehearsal/";
        var polls = 0;
        var best = new FakeBest
        {
            ["commands"] = new(200, """{"commands":[{"schema":"rehearse-walkthrough","version":"1.0","commandType":"RehearseWalkthrough"}]}"""),
            Otherwise = path => !path.StartsWith("queries/get-asset?assetId=" + Uri.EscapeDataString(rehearsal), StringComparison.Ordinal) ? null
                : new BestAnswer(200, $$"""{"id":"asset://rehearsal/x","projectId":"p","productionId":null,"kind":"rehearsal","source":"capturer","status":"{{(++polls < 2 ? "pending" : "ready")}}","retryAfterSeconds":5}""")
        };
        string Asset(IReadOnlyList<ChatMessage> seen) => System.Text.RegularExpressions.Regex.Match(ToolAnswer(seen, "c1"), @"asset://rehearsal/[0-9a-f-]{36}").Value;
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "rehearse-walkthrough", data = new { ProjectId = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28", StartUrl = "https://example.com/", Steps = new object[] { new { Kind = "navigate", Url = "https://example.com/" }, new { Kind = "pause", Seconds = 1 } } } })],
            _ => [Words("I started the rehearsal and will check on it.")],
            seen => [Call("c2", AssistantTools.ExecuteQuery, new { schema = "get-asset", parameters = new { assetId = Asset(seen) } })],
            _ => [Words("It is still running. Shall I wait?")],
            seen => [Call("c3", AssistantTools.ExecuteQuery, new { schema = "get-asset", parameters = new { assetId = Asset(seen) } })],
            _ => [Words("The rehearsal is ready.")]);

        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "rehearse it" });

        Assert.That(model.Seen, Has.Count.EqualTo(6), "sent back twice, and done once it is ready");
        foreach (var at in new[] { 2, 4 })
            Assert.That(model.Seen[at][^1], Has.Property("Role").EqualTo(ChatRole.User).And.Property("Text").Contains("still being made").And.Property("Text").Contains("Do not ask them whether to wait"));
        Assert.That(Items(events).Where(i => i["kind"]!.GetValue<string>() == AssistantItem.Said).Select(i => i["text"]!.GetValue<string>()), Is.EqualTo(new[] { "rehearse it" }), "the page's word is never shown as the person's");
        Assert.That(Items(events)[^1]["text"]!.GetValue<string>(), Is.EqualTo("The rehearsal is ready."));
    }

    /// <summary>
    /// Sudio.Docs#51: a rehearsal for a production's board is carried on to the board by Sudio, and the page opens the turn when it is drawn:
    /// the director is not held in the turn to wait for it.
    /// </summary>
    [Test]
    public async Task A_rehearsal_for_a_production_s_board_is_not_waited_for_in_the_turn()
    {
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"rehearse-walkthrough","version":"1.0","commandType":"RehearseWalkthrough"}]}""") };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new
            {
                schema = "rehearse-walkthrough",
                data = new
                {
                    ProjectId = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28", ProductionId = "5d1b4e9a-8f3c-4b7d-9e0a-4c9f6a3b2d8e", StartUrl = "https://example.com/",
                    Steps = new object[] { new { Kind = "navigate", Url = "https://example.com/" }, new { Kind = "pause", Seconds = 1 } },
                    Board = new { Title = "Example", Panels = new[] { new { Step = 1, Words = "The home page." } } }
                }
            })],
            _ => [Words("Sudio is rehearsing the pages and will draw the board from them.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "storyboard example.com" });

        Assert.That(model.Seen, Has.Count.EqualTo(2), "never sent back to wait: the board is Sudio's to draw");
    }

    /// <summary>
    /// Sudio.Docs#134: asked for a sign-in room, the director read the commands, said "I'm opening a sign-in room now, open its card
    /// beside this chat" and ended its turn; nothing was sent, so no card ever came. Sent back once, it sends what it said it would.
    /// </summary>
    [Test]
    public async Task A_turn_that_promises_after_reading_what_it_can_do_is_sent_back_to_send_it()
    {
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"request-session","version":"1.0","commandType":"RequestSession","impact":{"categories":["access"],"confirmation":"recommended","warning":"The studio acts as you on that site."}}]}""") };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.GetCommandCatalogue, new { })],
            _ => [Words("I'm opening a sign-in room now: open its card beside this chat.")],
            _ => [Call("c2", AssistantTools.SendCommand, new { schema = "request-session", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", Origin = "https://github.com" } })]);

        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "open a sign-in room for https://github.com" });

        Assert.That(model.Seen[2][^1], Has.Property("Role").EqualTo(ChatRole.User).And.Property("Text").Contains("nothing was sent").And.Property("Text").Contains("no card, no room"));
        Assert.That(events.Where(e => e.Name == "approve").Select(e => Data(e)["schema"]!.GetValue<string>()), Is.EqualTo(new[] { "request-session" }), "the Allow card comes, and with it the room");
    }

    /// <summary>
    /// The same nudge costs a question or an answer nothing the person sees: words the model says after it with no command are held back,
    /// however it puts them the second time, so the one reply they read stands, on the page and in the conversation.
    /// </summary>
    [Test]
    public async Task A_question_after_reading_the_commands_is_shown_once_however_it_is_put_again()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.GetCommandCatalogue, new { })],
            _ => [Words("What should the project be called?")],
            _ => [Words("Sorry - which name would you like for the project?")]);

        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "start a project" });

        Assert.That(model.Seen, Has.Count.EqualTo(3), "sent back once");
        Assert.That(string.Concat(events.Where(e => e.Name == "reply").Select(e => Data(e)["delta"]!.GetValue<string>())), Is.EqualTo("What should the project be called?"), "the live view never shows the second wording");
        Assert.That(Items(events).Where(i => i["kind"]!.GetValue<string>() == AssistantItem.Reply).Select(i => i["text"]!.GetValue<string>()), Is.EqualTo(new[] { "What should the project be called?" }));
    }

    [Test]
    public async Task A_refused_read_an_answer_from_a_query_and_a_rehearsal_still_being_made_are_not_sent_back_to_send()
    {
        var best = new FakeBest
        {
            ["commands"] = new(200, """{"commands":[{"schema":"rehearse-walkthrough","version":"1.0","commandType":"RehearseWalkthrough"}]}"""),
            ["workflows"] = new(200, """{"workflows":[{"id":"io.synion.workflows.welcome"}]}"""),
            Otherwise = path => path.StartsWith("queries/get-asset", StringComparison.Ordinal) ? new BestAnswer(200, """{"id":"asset://rehearsal/x","kind":"rehearsal","status":"pending"}""") : null
        };
        var refused = new ScriptedModel(
            _ => [Call("c1", AssistantTools.GetWorkflows, new { id = "io.synion.workflows.revoke-this-agent" })],
            _ => [Words("Keys are yours to manage on your Account page.")]);
        await Run(Assistant(refused, best), new AssistantTurn { Say = "revoke my key" });
        Assert.That(refused.Seen, Has.Count.EqualTo(2), "a read Sudio refused, then said so: that is the answer");

        best["queries/list-projects"] = new(200, """{"projects":[]}""");
        var queried = new ScriptedModel(
            _ => [Call("c1", AssistantTools.GetCommandCatalogue, new { })],
            _ => [Call("c2", AssistantTools.ExecuteQuery, new { schema = "list-projects", parameters = new { } })],
            _ => [Words("You have no projects yet.")]);
        await Run(Assistant(queried, best), new AssistantTurn { Say = "what do I have?" });
        Assert.That(queried.Seen, Has.Count.EqualTo(3), "read, then answered from a query: that is the answer");

        var silent = new ScriptedModel(
            _ => [Call("c1", AssistantTools.GetCommandCatalogue, new { })],
            _ => [Spent()]);
        await Run(Assistant(silent, best), new AssistantTurn { Say = "hm" });
        Assert.That(silent.Seen, Has.Count.EqualTo(2), "a turn that said nothing is not told to say nothing");

        var making = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "rehearse-walkthrough", data = new { ProjectId = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28", StartUrl = "https://example.com/", Steps = new object[] { new { Kind = "navigate", Url = "https://example.com/" }, new { Kind = "pause", Seconds = 1 } } } })],
            _ => [Call("c2", AssistantTools.GetCommandCatalogue, new { })],
            _ => [Words("I will check on it.")],
            _ => [Words("Done for now.")]);
        await Run(Assistant(making, best), new AssistantTurn { Say = "rehearse it" });
        Assert.That(making.Seen[3][^1].Text, Does.Contain("still being made"), "what is still being made is the stronger word");
    }

    /// <summary>
    /// Sudio.Docs#125: asked for frame links, the director pasted URLs whose X-Amz-Signature it had made up, and none loaded. It never
    /// reads a signed link: an asset's downloadUrl is its page link, and any other signed link is left out.
    /// </summary>
    [Test]
    public async Task The_director_reads_page_links_for_files_and_never_a_signed_link()
    {
        const string signed = "https://store.example/t/p/image/x.png?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=k%2F20261020&X-Amz-Signature=5f2b9c";
        var best = new FakeBest
        {
            ["queries/get-asset?assetId=asset%3A%2F%2Fimage%2F91efabf8-9155-4ae1-a83f-8f43956836f3"] = new(200,
                $$"""{"id":"asset://image/91efabf8-9155-4ae1-a83f-8f43956836f3","projectId":"a2b2c5b2-3d8d-4a6e-9bdb-8a9d2c5f6d11","kind":"image","status":"ready","downloadUrl":"{{signed}}","downloadUrlExpiresAt":"2026-10-20T12:00:00Z","posterUrl":"{{signed}}&x=1"}""")
        };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.ExecuteQuery, new { schema = "get-asset", parameters = new { assetId = "asset://image/91efabf8-9155-4ae1-a83f-8f43956836f3" } })],
            _ => [Words("Here it is.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "give me the frame's link" });

        var read = ToolAnswer(model.Seen[1], "c1");
        Assert.That(read, Does.Contain($"\"downloadUrl\":\"/tenants/{Tenant}/projects/a2b2c5b2-3d8d-4a6e-9bdb-8a9d2c5f6d11/files/image/91efabf8-9155-4ae1-a83f-8f43956836f3\""));
        Assert.That(read, Does.Not.Contain("X-Amz-").And.Not.Contain("downloadUrlExpiresAt"), "nothing signed reaches the model, not even the poster");
    }

    /// <summary>A wait that ran out says so before the asset, and the BaaS writes '&amp;' as &: its signed panel pictures are left out all the same.</summary>
    [Test]
    public async Task A_wait_that_runs_out_hands_the_director_no_signed_picture()
    {
        var best = new FakeBest
        {
            Otherwise = path => path.StartsWith("queries/get-asset", StringComparison.Ordinal)
                ? new BestAnswer(200, """{"id":"asset://storyboard/7a0c0e2e-1b1b-4c4c-8d8d-9e9e9e9e9e9e","projectId":"a2b2c5b2-3d8d-4a6e-9bdb-8a9d2c5f6d11","kind":"storyboard","status":"pending","panels":[{"panel":1,"imageUrl":"https://store.example/p1.png?X-Amz-Algorithm=AWS4-HMAC-SHA256\u0026X-Amz-Credential=k\u0026X-Amz-Signature=5f2b"}]}""")
                : null
        };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.Wait, new { seconds = 1, assetId = "asset://storyboard/7a0c0e2e-1b1b-4c4c-8d8d-9e9e9e9e9e9e" })],
            _ => [Words("Still drawing.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "how is the board going?" });

        var read = ToolAnswer(model.Seen[1], "c1");
        Assert.That(read, Does.StartWith("Still being made"));
        Assert.That(read, Does.Not.Contain("X-Amz-").And.Contain("Sudio gives no link for this one"));
    }

    /// <summary>A rehearsal WATCHED until it is made (Sudio.Docs#49): the wait's answer is what ends the waiting, no nudge after it.</summary>
    [Test]
    public async Task A_rehearsal_watched_until_it_is_made_ends_the_turn_with_no_nudge()
    {
        const string rehearsal = "asset://rehearsal/";
        var polls = 0;
        var best = new FakeBest
        {
            ["commands"] = new(200, """{"commands":[{"schema":"rehearse-walkthrough","version":"1.0","commandType":"RehearseWalkthrough"}]}"""),
            Otherwise = path => !path.StartsWith("queries/get-asset?assetId=" + Uri.EscapeDataString(rehearsal), StringComparison.Ordinal) ? null
                : new BestAnswer(200, $$"""{"id":"asset://rehearsal/x","projectId":"p","kind":"rehearsal","status":"{{(++polls < 3 ? "pending" : "ready")}}"}""")
        };
        string Asset(IReadOnlyList<ChatMessage> seen) => System.Text.RegularExpressions.Regex.Match(ToolAnswer(seen, "c1"), @"asset://rehearsal/[0-9a-f-]{36}").Value;
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "rehearse-walkthrough", data = new { ProjectId = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28", StartUrl = "https://example.com/", Steps = new object[] { new { Kind = "navigate", Url = "https://example.com/" }, new { Kind = "pause", Seconds = 1 } } } })],
            seen => [Call("c2", AssistantTools.Wait, new { seconds = 60, assetId = Asset(seen) })],
            _ => [Words("The rehearsal is ready.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "rehearse it" });

        Assert.That(model.Seen, Has.Count.EqualTo(3), "started, watched, said: no nudge once the watch says it is made");
        Assert.That(polls, Is.EqualTo(3));
    }

    /// <summary>
    /// The last message of a turn shown twice (2026-10-06, Synion.Docs#65, Nir after a failed logo import): sent back to a rehearsal
    /// still being made, a director that is asking the person something says the same words again. They are kept once, and the turn
    /// ends there: the model is not asked a third time.
    /// </summary>
    [Test]
    public async Task A_director_sent_back_that_says_the_same_words_again_ends_its_turn_and_they_are_kept_once()
    {
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"rehearse-walkthrough","version":"1.0","commandType":"RehearseWalkthrough"}]}""") };
        const string ask = "The logo could not be imported: its address answered 404. Shall I use the site's icon instead, or will you attach your logo?";
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "rehearse-walkthrough", data = new { ProjectId = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28", StartUrl = "https://example.com/", Steps = new object[] { new { Kind = "navigate", Url = "https://example.com/" }, new { Kind = "pause", Seconds = 1 } } } })],
            _ => [Words(ask)], _ => [Words(ask)], _ => [Words(ask)]);

        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "set up my brand from the site" });

        Assert.That(model.Seen, Has.Count.EqualTo(3), "sent back once; the same words again end the turn");
        Assert.That(Items(events).Where(i => i["kind"]!.GetValue<string>() == AssistantItem.Reply).Select(i => i["text"]!.GetValue<string>()), Is.EqualTo(new[] { ask }), "kept once");
    }

    [Test]
    public async Task A_director_sent_back_twice_ends_its_turn_and_an_upload_it_waits_for_never_sends_it_back()
    {
        var best = new FakeBest
        {
            ["commands"] = new(200, """{"commands":[{"schema":"rehearse-walkthrough","version":"1.0","commandType":"RehearseWalkthrough"}]}"""),
            ["queries/get-asset?assetId=" + Uri.EscapeDataString("asset://capture/11111111-1111-4111-8111-111111111111")] = new(200, """{"id":"asset://capture/11111111-1111-4111-8111-111111111111","kind":"capture","source":"upload","status":"pending","retryAfterSeconds":3}""")
        };
        var stubborn = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "rehearse-walkthrough", data = new { ProjectId = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28", StartUrl = "https://example.com/", Steps = new object[] { new { Kind = "navigate", Url = "https://example.com/" }, new { Kind = "pause", Seconds = 1 } } } })],
            _ => [Words("I will check.")], _ => [Words("I will check soon.")], _ => [Words("Tell me when to check.")]);

        await Run(Assistant(stubborn, best), new AssistantTurn { Say = "rehearse it" });
        Assert.That(stubborn.Seen, Has.Count.EqualTo(4), "twice, then the turn is the person's");

        var upload = new ScriptedModel(
            _ => [Call("c1", AssistantTools.ExecuteQuery, new { schema = "get-asset", parameters = new { assetId = "asset://capture/11111111-1111-4111-8111-111111111111" } })],
            _ => [Words("Attach the file when you are ready.")]);

        await Run(Assistant(upload, best), new AssistantTurn { Say = "is my recording in?" });
        Assert.That(upload.Seen, Has.Count.EqualTo(2), "a file only the person can send is theirs to wait for");
    }

    /// <summary>
    /// A schema named by its address is taken by its name (2026-10-05): a workflow step gives the schema's URL, the model sent
    /// that as the name, the studio refused it twice and the model told the person the command could not be sent from the page.
    /// </summary>
    [Test]
    public async Task A_schema_given_by_its_address_is_taken_by_its_name()
    {
        var best = new FakeBest
        {
            ["commands"] = new(200, """{"commands":[{"schema":"start-project","version":"1.0","commandType":"StartProject"}]}"""),
            ["queries/list-projects"] = new(200, """{"projects":[]}""")
        };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.ExecuteQuery, new { schema = $"http://localhost:5164/api/best/tenants/{Tenant}/queries/list-projects/1.0" })],
            _ => [Call("c2", AssistantTools.SendCommand, new { schema = $"https://synion.io/api/best/tenants/{Tenant}/commands/start-project/1.0", data = new { Name = "Onboarding" } })],
            _ => [Words("Started.")]);

        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "start a project" });

        Assert.That(best.Gets.Select(g => g.Path), Does.Contain("queries/list-projects"));
        Assert.That(best.Posts.Single()["type"]!.GetValue<string>(), Is.EqualTo("StartProject"));
        Assert.That(events.Where(e => e.Name == "step").Select(e => Data(e)["label"]!.GetValue<string>()), Is.EqualTo(new[] { "Asking list-projects", "Sending start-project" }), "the page shows the name, not the address");

        foreach (var (given, name) in new[] { ("rehearse-walkthrough", "rehearse-walkthrough"), ("/commands/rehearse-walkthrough", "rehearse-walkthrough"), ("commands/get-asset/1.0?x=1", "get-asset"), ("http://x/1.0", "http://x/1.0"), ("a/Not A Name", "a/Not A Name") })
        {
            var args = new JsonObject { ["schema"] = given };
            AssistantTools.NameTheSchema(args);
            Assert.That(args["schema"]!.GetValue<string>(), Is.EqualTo(name), given);
        }
    }

    [Test]
    public async Task A_new_asset_id_keeps_the_kind_its_pattern_names_or_the_payloads_kind()
    {
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"import-asset","version":"1.0","commandType":"ImportAsset"},{"schema":"attach-captions","version":"1.0","commandType":"AttachCaptions"}]}""") };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "import-asset", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", AssetId = "asset://capture/0f2e5a9b-8d7c-4b6a-9c1d-2e3f4a5b6c7d", Kind = "image", SourceUrl = "https://example.com/logo.png" } })],
            _ => [Call("c2", AssistantTools.SendCommand, new { schema = "attach-captions", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", AssetId = "asset://captions/1a2b3c4d-5e6f-7081-9203-a4b5c6d7e8f9" } })],
            _ => [Words("Done.")]);

        await Run(Assistant(model, best), new AssistantTurn { Say = "bring them in" });

        var (imported, track) = (best.Posts[0]["data"]!, best.Posts[1]["data"]!);
        Assert.That(imported["AssetId"]!.GetValue<string>(), Does.Match("^asset://image/[0-9a-f-]{36}$"), "import-asset's kind is the payload's Kind");
        Assert.That(track["AssetId"]!.GetValue<string>(), Does.Match("^asset://captions/[0-9a-f-]{36}$").And.Not.EqualTo("asset://captions/1a2b3c4d-5e6f-7081-9203-a4b5c6d7e8f9"), "attach-captions' kind is its pattern's");
        Assert.That(imported["CorrelationId"]!.GetValue<string>(), Is.EqualTo("aaaaaaaa-0000-4000-8000-000000000001"), "the project id is the model's");
    }

    /// <summary>
    /// A pending asset keeps its id (Copilot, 2026-10-01): request-upload and adopt-render mint a fresh upload URL when the same
    /// AssetId comes again, so an id this account holds that is still pending is sent as it is, and the page uploads into it. A
    /// failed one is tried again under a new id: its create would find the old asset and do nothing.
    /// </summary>
    [Test]
    public async Task A_pending_asset_keeps_its_id_so_its_upload_can_be_renewed_and_a_failed_one_gets_a_new_one()
    {
        const string failed = "asset://capture/dddddddd-0000-4000-8000-000000000004";
        const string pending = "asset://capture/cccccccc-0000-4000-8000-000000000003";
        var best = new FakeBest
        {
            ["commands"] = new(200, """{"commands":[{"schema":"import-asset","version":"1.0","commandType":"ImportAsset"},{"schema":"request-upload","version":"1.0","commandType":"RequestUpload"}]}"""),
            [$"queries/get-asset?assetId={Uri.EscapeDataString(failed)}"] = new(200, """{"status":"failed","lastError":"FETCH_FAILED: HTTP 404."}"""),
            [$"queries/get-asset?assetId={Uri.EscapeDataString(pending)}"] = new(200, """{"status":"pending","uploadUrl":"https://bucket.example/synion/put?sig=2"}""")
        };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "import-asset", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", AssetId = failed, Kind = "capture", SourceUrl = "https://example.com/walkthrough.mp4" } })],
            _ => [Call("c2", AssistantTools.SendCommand, new { schema = "request-upload", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", AssetId = pending, Kind = "capture", ContentType = "video/mp4", Bytes = 102566 } })]);

        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "the import failed and the upload's address lapsed: both again" });

        var retried = best.Posts[0]["data"]!["AssetId"]!.GetValue<string>();
        Assert.That(retried, Does.Match("^asset://capture/[0-9a-f-]{36}$").And.Not.EqualTo(failed), "a failed asset is tried again under a new id");
        Assert.That(ToolAnswer(model.Seen[1], "c1"), Does.Contain($"AssetId {retried}"), "and the model is told which");
        Assert.That(best.Posts[1]["data"]!["AssetId"]!.GetValue<string>(), Is.EqualTo(pending), "the pending asset keeps its id: a fresh URL for the same asset");
        var upload = Data(events.Single(e => e.Name == "upload"));
        Assert.That((upload["assetId"]!.GetValue<string>(), upload["uploadUrl"]!.GetValue<string>()), Is.EqualTo((pending, "https://bucket.example/synion/put?sig=2")), "the page uploads into it, at the fresh address");
    }

    [Test]
    public async Task A_new_id_waiting_for_the_persons_allow_is_chosen_when_it_is_sent()
    {
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"render-production","version":"1.0","commandType":"RenderProduction","impact":{"confirmation":"required","warning":"Renders the video."}}]}""") };
        const string invented = "e6f7a8b9-c0d1-4e2f-9a1b-2c3d4e5f6a70";
        var model = new ScriptedModel(_ => [Call("c1", AssistantTools.SendCommand, new { schema = "render-production", data = new { CorrelationId = invented, ProjectId = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28", ProductionId = "f1c1b7c5-1c2e-4c3d-8e6f-9a0b1c2d3e4f" } })]);
        var assistant = Assistant(model, best);

        var asked = await Run(assistant, new AssistantTurn { Say = "render it" });
        var conversation = Items(asked).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();
        model.Then(_ => [Words("Rendering.")]);
        var allowed = await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = "c1", Allow = true } });

        var chosen = best.Posts.Single()["data"]!["CorrelationId"]!.GetValue<string>();
        Assert.That(Guid.TryParse(chosen, out _) && chosen != invented, Is.True);
        Assert.That(Items(allowed)[0]["args"]!["data"]!["CorrelationId"]!.GetValue<string>(), Is.EqualTo(chosen), "the answered step carries the id that was sent");
        Assert.That(ToolAnswer(model.Seen[^1], "c1"), Does.Contain($"CorrelationId {chosen}"));
    }

    /// <summary>
    /// A retry of a flow the person allowed is not asked again (2026-10-01, the owner, after 29 September made every retry of a
    /// failed recording another Allow). Only where the impact RECOMMENDS confirming, and only the same flow: another site is
    /// another flow, and asks.
    /// </summary>
    [Test]
    public async Task A_retry_of_a_flow_the_person_allowed_goes_out_without_asking_again()
    {
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"record-walkthrough","version":"1.0","commandType":"RecordWalkthrough","impact":{"confirmation":"recommended","warning":"A recording is spent."}}]}""") };
        const string project = "b6f1b2a8-2a2a-4c7e-9a3a-2a6b9d3a9d28";
        object Record(string url) => new { schema = "record-walkthrough", data = new { ProjectId = project, StartUrl = url, Steps = new[] { new { Kind = "wait", Text = "Filters" } } } };
        var model = new ScriptedModel(_ => [Call("c1", AssistantTools.SendCommand, Record("https://www.youtube.com/"))]);
        var assistant = Assistant(model, best);

        var asked = await Run(assistant, new AssistantTurn { Say = "record youtube" });
        Assert.That(asked.Select(e => e.Name), Does.Contain("approve"), "the first recording of the flow asks");
        var conversation = Items(asked).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();

        // Allowed. The model then retries the same flow on the same site, and then records another site.
        model.Then(_ => [Call("c2", AssistantTools.SendCommand, Record("https://m.youtube.com/results?search_query=senior"))]);
        model.Then(_ => [Call("c3", AssistantTools.SendCommand, Record("https://example.org/"))]);
        var allowed = await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = "c1", Allow = true } });

        Assert.That(best.Posts, Has.Count.EqualTo(2), "the allowed recording and its retry went out");
        Assert.That(ToolAnswer(model.Seen[^1], "c2"), Does.StartWith("The person allowed this flow earlier"));
        Assert.That(allowed.Where(e => e.Name == "approve").Select(e => Data(e)["id"]!.GetValue<string>()), Is.EqualTo(new[] { "c3" }), "another site is another flow");
    }

    /// <summary>
    /// Handing over a site is asked once PER SITE (Sudio.Docs#39, decision 5): a second request-session for the same origin goes out
    /// on the first Allow, another origin is another hand-over and asks again.
    /// </summary>
    [Test]
    public async Task A_sites_hand_over_is_asked_once_and_another_site_asks_again()
    {
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"request-session","version":"1.0","commandType":"RequestSession","impact":{"categories":["access"],"confirmation":"recommended","warning":"The studio acts as you on that site."}}]}""") };
        object Session(string id, string origin) => new { schema = "request-session", data = new { CorrelationId = id, Origin = origin } };
        var model = new ScriptedModel(_ => [Call("c1", AssistantTools.SendCommand, Session("aaaaaaaa-0000-4000-8000-000000000001", "https://app.example.com"))]);
        var assistant = Assistant(model, best);

        var asked = await Run(assistant, new AssistantTurn { Say = "sign me in on the app" });
        Assert.That(asked.Select(e => e.Name), Does.Contain("approve"), "the hand-over of a site asks");
        var conversation = Items(asked).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();

        model.Then(_ => [Call("c2", AssistantTools.SendCommand, Session("aaaaaaaa-0000-4000-8000-000000000002", "https://app.example.com"))]);
        model.Then(_ => [Call("c3", AssistantTools.SendCommand, Session("aaaaaaaa-0000-4000-8000-000000000003", "https://other.example.org"))]);
        var allowed = await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = "c1", Allow = true } });

        Assert.That(best.Posts, Has.Count.EqualTo(2), "the allowed hand-over and a second room on the same site went out");
        Assert.That(allowed.Where(e => e.Name == "approve").Select(e => Data(e)["id"]!.GetValue<string>()), Is.EqualTo(new[] { "c3" }), "another site is another hand-over");
    }

    /// <summary>
    /// Bypass permissions (2026-10-01): the person chose, in the console, to let the director act without asking. Every command
    /// with an impact goes out at once, except one whose schema calls it irreversible, which still asks.
    /// </summary>
    [Test]
    public async Task Bypass_permissions_sends_without_asking_except_what_cannot_be_undone()
    {
        var best = new FakeBest { ["commands"] = new(200, """{"commands":[{"schema":"archive-project","version":"1.0","commandType":"ArchiveProject","impact":{"categories":["compliance"],"confirmation":"required","warning":"Archives the project."}},{"schema":"remove-asset","version":"1.0","commandType":"RemoveAsset","impact":{"categories":["destructive","irreversible"],"confirmation":"required","warning":"Removes the file for good."}}]}""") };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, new { schema = "archive-project", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001" } })],
            _ => [Call("c2", AssistantTools.SendCommand, new { schema = "remove-asset", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001", AssetId = "asset://image/bbbbbbbb-0000-4000-8000-000000000002" } })]);

        var events = await Run(Assistant(model, best), new AssistantTurn { Say = "archive it and remove the logo", Permissions = "bypass" });

        Assert.That(best.Posts.Single()["type"]!.GetValue<string>(), Is.EqualTo("ArchiveProject"), "archived without asking");
        Assert.That(ToolAnswer(model.Seen[^1], "c1"), Does.StartWith("The person chose to bypass permissions"));
        Assert.That(events.Where(e => e.Name == "approve").Select(e => Data(e)["schema"]!.GetValue<string>()), Is.EqualTo(new[] { "remove-asset" }), "what cannot be undone still asks");
    }

    [Test]
    public async Task A_command_whose_impact_requires_confirming_asks_every_time()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var archive = new { schema = "archive-project", data = new { CorrelationId = "aaaaaaaa-0000-4000-8000-000000000001" } };
        var model = new ScriptedModel(_ => [Call("c1", AssistantTools.SendCommand, archive)]);
        var assistant = Assistant(model, best);
        var asked = await Run(assistant, new AssistantTurn { Say = "archive it" });
        var conversation = Items(asked).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();

        model.Then(_ => [Call("c2", AssistantTools.SendCommand, archive)]);
        var allowed = await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = "c1", Allow = true } });

        Assert.That(best.Posts, Has.Count.EqualTo(1));
        Assert.That(allowed.Where(e => e.Name == "approve").Select(e => Data(e)["id"]!.GetValue<string>()), Is.EqualTo(new[] { "c2" }), "the same project, asked again");
    }

    [Test]
    public async Task The_conversation_the_page_sends_back_is_what_the_model_reads_next()
    {
        var model = new ScriptedModel(_ => [Words("Sure.")]);
        var history = new List<AssistantItem>
        {
            new() { Kind = AssistantItem.Reply, Text = "Welcome back." },
            new() { Kind = AssistantItem.Said, Text = "what do I have?" },
            new() { Kind = AssistantItem.Step, Id = "c1", Tool = AssistantTools.ExecuteQuery, Args = new JsonObject { ["schema"] = "list-projects" }, Answer = "[{\"name\":\"Onboarding\"}]" },
            new() { Kind = AssistantItem.Reply, Text = "One project, Onboarding." }
        };

        await Run(Assistant(model, new FakeBest()), new AssistantTurn { Items = history, Say = "make a video in it" });

        var seen = model.Seen[0];
        // The account's context follows the person's words, as get_context's answer (Synion.Docs#103).
        Assert.That(seen.Select(m => m.Role.Value), Is.EqualTo(new[] { "user", "assistant", "user", "assistant", "tool", "assistant", "user", "assistant", "tool" }));
        Assert.That(seen[3].Contents.OfType<FunctionCallContent>().Single().Arguments!["schema"]!.ToString(), Is.EqualTo("list-projects"));
        Assert.That(ToolAnswer(seen, "c1"), Does.Contain("Onboarding"));
        Assert.That(Said(seen), Is.EqualTo("make a video in it"));
    }

    [Test]
    public async Task A_person_has_a_daily_allowance_of_turns_and_every_turn_that_reaches_the_model_spends_it()
    {
        var best = new FakeBest { ["commands"] = new(200, Catalogue) };
        var model = new ScriptedModel(_ => [Call("c1", AssistantTools.SendCommand, new { schema = "archive-project", data = new { } })]);
        var assistant = Assistant(model, best, a => a.TurnsPerDay = 1);

        var asked = await Run(assistant, new AssistantTurn { Say = "archive it" });
        var conversation = Items(asked).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();
        var refused = await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = "c1", Allow = true } });

        Assert.That(refused.Single().Name, Is.EqualTo("error"), "an answer to a question is a turn too: replaying one is not free");
        Assert.That(Data(refused[0])["message"]!.GetValue<string>(), Does.Contain("tomorrow"));
        Assert.That((model.Seen.Count, best.Posts.Count), Is.EqualTo((1, 0)), "past the allowance nothing reaches the model or the studio");
    }

    [Test]
    public async Task A_conversation_sent_back_with_nothing_new_is_not_a_turn()
    {
        var model = new ScriptedModel(_ => [Words("Hello.")]);
        var history = new List<AssistantItem> { new() { Kind = AssistantItem.Reply, Text = "Welcome back." } };

        var events = await Run(Assistant(model, new FakeBest()), new AssistantTurn { Items = history });

        Assert.That(events.Single().Name, Is.EqualTo("error"));
        Assert.That(model.Seen, Is.Empty, "no model call for nothing");
    }

    [Test]
    public async Task A_turn_stops_after_its_steps_and_says_how_to_go_on()
    {
        var model = new ScriptedModel();
        for (var i = 0; i < 5; i++) model.Then(_ => [Call($"c{Guid.NewGuid():N}", AssistantTools.GetCommandCatalogue, new { })]);
        var assistant = Assistant(model, new FakeBest { ["commands"] = new(200, Catalogue) }, a => a.MaxStepsPerTurn = 2);

        var events = await Run(assistant, new AssistantTurn { Say = "go" });

        Assert.That(events.Count(e => e.Name == "step"), Is.EqualTo(2));
        Assert.That(Items(events)[^1]["text"]!.GetValue<string>(), Does.Contain("go on"));
    }

    /// <summary>One wait that watches the asset (2026-10-16, Sudio.Docs#49): read here until it is made, one step and one model call instead of many.</summary>
    [Test]
    public async Task A_wait_on_an_asset_returns_as_soon_as_it_is_made_with_its_answer_in_one_step()
    {
        const string render = "asset://render/9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d";
        var reads = 0;
        var best = new FakeBest
        {
            Otherwise = path => path.StartsWith("queries/get-asset", StringComparison.Ordinal)
                ? (++reads < 3 ? new BestAnswer(reads == 1 ? 404 : 200, reads == 1 ? "{\"error\":{\"code\":\"ASSET_NOT_FOUND\"}}" : "{\"status\":\"pending\"}") : new BestAnswer(200, "{\"status\":\"ready\",\"durationSeconds\":16}"))
                : null
        };
        var paused = new List<TimeSpan>();
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.Wait, new { seconds = 120, assetId = render })],
            _ => [Words("Your video is ready.")]);
        var assistant = new StudioAssistant(model, new PageContextOver(best), new RealSchemaProvider(), new AppSettings(), NullLogger<StudioAssistant>.Instance,
            (span, _) => { paused.Add(span); return Task.CompletedTask; });

        var events = await Run(assistant, new AssistantTurn { Say = "render it" });

        Assert.That(ToolAnswer(model.Seen[^1], "c1"), Is.EqualTo("{\"status\":\"ready\",\"durationSeconds\":16}"), "the made asset, in the same step");
        Assert.That((reads, paused.Count), Is.EqualTo((3, 2)), "read until made: not yet there, pending, ready; two pauses, no model call between them");
        Assert.That(events.Where(e => e.Name == "step").Select(e => Data(e)["label"]!.GetValue<string>()), Is.EqualTo(new[] { "Waiting for it to be made (up to 120 s)" }));
        Assert.That(model.Seen, Has.Count.EqualTo(2), "two model calls in all");
    }

    [Test]
    public async Task The_director_waits_for_what_it_started_within_a_minute_and_the_page_sees_it_waiting()
    {
        var paused = new List<TimeSpan>();
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.Wait, new { seconds = 999 })],
            _ => [Call("c2", AssistantTools.Wait, new { seconds = 20 })],
            _ => [Words("The recording is ready.")]);
        var assistant = new StudioAssistant(model, new PageContextOver(new FakeBest()), new RealSchemaProvider(), new AppSettings(), NullLogger<StudioAssistant>.Instance,
            (span, _) => { paused.Add(span); return Task.CompletedTask; });

        var events = await Run(assistant, new AssistantTurn { Say = "record it" });

        Assert.That(paused, Is.EqualTo(new[] { TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(20) }), "never longer than a minute");
        Assert.That(events.Where(e => e.Name == "step").Select(e => Data(e)["label"]!.GetValue<string>()), Is.EqualTo(new[] { "Waiting 60 s", "Waiting 20 s" }));
        Assert.That(ToolAnswer(model.Seen[^1], "c2"), Is.EqualTo("Waited 20 seconds."));
        Assert.That(model.Options[0].Instructions, Does.Contain("wait and check again"));
    }

    [Test]
    public async Task A_question_with_choices_ends_the_turn_and_the_pick_comes_back_as_the_persons_words()
    {
        // Nir, 28 Sept 2026: a person should answer a known choice with a tap, not by writing a prompt. The page draws the
        // buttons from the step; the model is told the pick is the next message, so it says nothing more that turn.
        var choose = new { question = "Which look?", options = new[] { "Broadside", "Capsule", "Cartesian" } };
        var model = new ScriptedModel(_ => [Words("One thing to pick."), Call("c1", AssistantTools.OfferChoices, choose)]);
        var assistant = Assistant(model, new FakeBest());

        var asked = await Run(assistant, new AssistantTurn { Say = "make me a card" });

        Assert.That(asked.Select(e => e.Name), Is.EqualTo(new[] { "reply", "step", "answer", "items", "done" }), "the turn ends on the question");
        Assert.That(Data(asked[1])["label"]!.GetValue<string>(), Is.EqualTo("Asking you to choose"));
        Assert.That(Data(asked[2])["ok"]!.GetValue<bool>(), Is.True);
        var items = Items(asked).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();
        Assert.That(items[^1].Tool, Is.EqualTo(AssistantTools.OfferChoices));
        Assert.That(AssistantTools.Choices(items[^1].Args!), Is.EqualTo(new[] { "Broadside", "Capsule", "Cartesian" }), "the page draws the buttons from the step");
        Assert.That(items[^1].Answer, Does.Contain("next message"), "answered, so the next turn is not read as an approval");
        Assert.That(model.Options[0].Instructions, Does.Contain("offer_choices").And.Contain("ask only what is missing"));

        // The tap is the person's next words, as any message.
        model.Then(_ => [Words("Capsule it is.")]);
        var picked = await Run(assistant, new AssistantTurn { Items = items, Say = "Capsule" });
        Assert.That(picked.Select(e => e.Name), Is.EqualTo(new[] { "reply", "items", "done" }));
        Assert.That(model.Seen[^1].Last(m => m.Role == ChatRole.User).Text, Is.EqualTo("Capsule"));

        // One option, or none, is no choice: refused in words, the turn goes on.
        var one = new ScriptedModel(_ => [Call("c1", AssistantTools.OfferChoices, new { question = "Sure?", options = new[] { "yes" } })], _ => [Words("Fine.")]);
        var refused = await Run(Assistant(one, new FakeBest()), new AssistantTurn { Say = "go" });
        Assert.That(Data(refused[1])["ok"]!.GetValue<bool>(), Is.False);
        Assert.That(ToolAnswer(one.Seen[^1], "c1"), Does.Contain("two to six"));

        // The bounds the declaration promises hold at run time too (Copilot, 2026-09-28): a two-line or overlong question, or an
        // option past 80 characters, is refused; what is accepted is kept NORMALISED on the step, so the page draws exactly that.
        var messy = new { question = "  Which look?  ", options = new[] { " Broadside ", "Capsule", "Broadside", "", "Cartesian", "Spotlight", "Clean", "Warm", "Seventh" } };
        var scripted = new ScriptedModel(
            _ => [Call("c1", AssistantTools.OfferChoices, new { question = "Which?\nReally?", options = new[] { "a", "b" } })],
            _ => [Call("c2", AssistantTools.OfferChoices, new { question = "Which?", options = new[] { "a", new string('x', 81) } })],
            _ => [Call("c3", AssistantTools.OfferChoices, messy)]);
        var bounded = await Run(Assistant(scripted, new FakeBest()), new AssistantTurn { Say = "go" });
        var answers = bounded.Where(e => e.Name == "answer").Select(e => Data(e)["ok"]!.GetValue<bool>()).ToArray();
        Assert.That(answers, Is.EqualTo(new[] { false, false, true }));
        Assert.That(ToolAnswer(scripted.Seen[^1], "c1"), Does.Contain("one line"));
        Assert.That(ToolAnswer(scripted.Seen[^1], "c2"), Does.Contain("80 characters"));
        var kept = Items(bounded).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).Last(i => i.Kind == AssistantItem.Step);
        Assert.That(kept.Args!["question"]!.GetValue<string>(), Is.EqualTo("Which look?"));
        Assert.That(kept.Args!["options"]!.AsArray().Select(o => o!.GetValue<string>()), Is.EqualTo(new[] { "Broadside", "Capsule", "Cartesian", "Spotlight", "Clean", "Warm" }), "trimmed, distinct, six at most, in order");
    }

    [Test]
    public async Task The_page_hears_each_event_as_it_is_written_not_when_the_turn_ends()
    {
        // Held back until the end, a turn longer than the ingress's read timeout was a 504 on synion.io (2026-09-25).
        Assert.That(await HeardWhileRunning($"/api/synion/tenants/{Tenant}/assistant/turns"), Is.GreaterThan(0));
        Assert.That(await HeardWhileRunning($"/API/Synion/Tenants/{Tenant}/Assistant/Turns"), Is.GreaterThan(0), "routing ignores case");
        Assert.That(await HeardWhileRunning($"/api/synion/tenants/{Tenant}/assistant/turns/"), Is.GreaterThan(0), "and a trailing slash");
        // Everything else is still captured, so its failures keep their bodies in the log.
        Assert.That(await HeardWhileRunning($"/api/synion/tenants/{Tenant}/projects"), Is.Zero);
        Assert.That(await HeardWhileRunning($"/api/synion/tenants/{Tenant}/x/assistant/turns"), Is.Zero, "not the turn's route");
    }

    [Test]
    public async Task A_turn_refused_before_it_streams_still_logs_its_status()
    {
        var log = new Lines();

        await HeardWhileRunning($"/api/synion/tenants/{Tenant}/assistant/turns", log, StatusCodes.Status503ServiceUnavailable);

        Assert.That(log.Written, Has.Some.StartsWith($"Response 503 for POST /api/synion/tenants/{Tenant}/assistant/turns"));
    }

    /// <summary>What the page has heard when the endpoint behind the request log has written one event and not yet ended.</summary>
    private static async Task<long> HeardWhileRunning(string path, ILogger<RequestLoggingMiddleware>? log = null, int status = StatusCodes.Status200OK)
    {
        var page = new MemoryStream();
        var context = new DefaultHttpContext { Request = { Method = "POST", Path = path }, Response = { Body = page } };
        var heard = 0L;
        var middleware = new RequestLoggingMiddleware(async c =>
        {
            c.Response.StatusCode = status;
            await c.Response.WriteAsync("event: step\ndata: {}\n\n");
            heard = page.Length;
        }, log ?? NullLogger<RequestLoggingMiddleware>.Instance);
        await middleware.InvokeAsync(context);
        return heard;
    }

    private sealed class Lines : ILogger<RequestLoggingMiddleware>
    {
        public List<string> Written { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Written.Add(formatter(state, exception));
    }

    [Test]
    public async Task A_model_that_fails_ends_the_turn_with_words_for_the_person_not_a_broken_stream()
    {
        var model = new ScriptedModel(_ => throw new HttpRequestException("model down"));

        var events = await Run(Assistant(model, new FakeBest()), new AssistantTurn { Say = "hi" });

        Assert.That(events.Single().Name, Is.EqualTo("error"));
    }

    private static StudioAssistant Assistant(IChatClient model, IBestSurface best, Action<AssistantSettings>? tune = null)
    {
        var settings = new AppSettings();
        tune?.Invoke(settings.Assistant);
        return new StudioAssistant(model, new PageContextOver(best), new RealSchemaProvider(), settings, NullLogger<StudioAssistant>.Instance);
    }

    /// <summary>What the person said last, as the model reads it: the page's context comes after it as a tool's answer.</summary>
    private static string? Said(IList<ChatMessage> seen) => seen.Last(m => m.Role == ChatRole.User).Text;

    private static async Task<List<AssistantEvent>> Run(StudioAssistant assistant, AssistantTurn turn, CancellationToken ct = default)
    {
        var channel = Channel.CreateUnbounded<AssistantEvent>();
        await assistant.RunAsync(Tenant, Session, turn, channel.Writer, ct);
        var events = new List<AssistantEvent>();
        await foreach (var e in channel.Reader.ReadAllAsync()) events.Add(e);
        return events;
    }

    private static JsonObject Data(AssistantEvent e) => JsonSerializer.SerializeToNode(e.Data, JsonSerializerOptions.Web)!.AsObject();

    private static List<JsonObject> Items(IEnumerable<AssistantEvent> events) =>
        Data(events.Single(e => e.Name == "items"))["items"]!.AsArray().Select(n => n!.AsObject()).ToList();

    private static string ToolAnswer(IEnumerable<ChatMessage> messages, string callId) =>
        messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last(r => r.CallId == callId).Result?.ToString() ?? string.Empty;

    private static ChatResponseUpdate Words(string text) => new(ChatRole.Assistant, text);

    /// <summary>An answer of no words and no call that reports what it cost, as a real model's empty answer does.</summary>
    private static ChatResponseUpdate Spent() => new(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 0 })]);

    private static ChatResponseUpdate Call(string id, string tool, object args) =>
        new(ChatRole.Assistant, [new FunctionCallContent(id, tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)))]);

    /// <summary>A model that answers each call from the next script entry, and remembers what it was shown.</summary>
    private sealed class ScriptedModel(params Func<IReadOnlyList<ChatMessage>, IEnumerable<ChatResponseUpdate>>[] script) : IChatClient
    {
        private readonly Queue<Func<IReadOnlyList<ChatMessage>, IEnumerable<ChatResponseUpdate>>> _script = new(script);
        public List<List<ChatMessage>> Seen { get; } = [];
        public List<ChatOptions> Options { get; } = [];

        public void Then(Func<IReadOnlyList<ChatMessage>, IEnumerable<ChatResponseUpdate>> next) => _script.Enqueue(next);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var seen = messages.ToList();
            Seen.Add(seen);
            Options.Add(options ?? new ChatOptions());
            foreach (var update in _script.Dequeue()(seen))
            {
                await Task.Yield();
                yield return update;
            }
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("the assistant streams");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>
    /// A model that drips updates and then hangs: what a hung provider call looks like from here (2026-10-05, #56). <c>drips</c> words
    /// come <c>every</c> so often, then it says nothing more until it is cancelled; no drips = a call that never answers at all.
    /// </summary>
    private sealed class HangingModel(string[]? drips = null, TimeSpan? every = null, bool forever = false) : IChatClient
    {
        public int Calls { get; private set; }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            for (var i = 0; forever || i < (drips?.Length ?? 0); i++)
            {
                await Task.Delay(every ?? TimeSpan.FromMilliseconds(100), cancellationToken);
                yield return Words(drips![i % drips.Length]);
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException("the assistant streams");
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>A BEST surface that answers GETs by path and records every command it is sent.</summary>
    [Test]
    public async Task A_command_on_a_workspace_s_route_asks_as_THAT_route_s_catalogue_says_even_bypassed()
    {
        const string workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
        var best = new TwoRoutes(workspace);
        var handOver = new { schema = "hand-over-workspace", route = workspace, data = new { NewOwnerId = "6f2a1c4e-2222-4bbb-9ccc-000000000002" } };
        var model = new ScriptedModel(_ => [Call("c1", AssistantTools.SendCommand, handOver)]);

        var asked = await Run(Assistant(model, best), new AssistantTurn { Say = "hand it to Ben", Permissions = "bypass" });
        Assert.That(asked.Select(e => e.Name), Does.Contain("approve"), "the workspace's catalogue calls it irreversible: asked even bypassed");
        Assert.That(best.Posts, Is.Empty, "nothing is sent before the person answers");
    }

    [Test]
    public async Task An_invitation_allowed_for_one_address_is_not_allowed_for_another_nor_on_another_route()
    {
        const string workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
        var best = new TwoRoutes(workspace);
        var alice = new { schema = "invite-member", route = workspace, data = new { Email = "alice@example.com" } };
        var mallory = new { schema = "invite-member", route = workspace, data = new { Email = "mallory@example.com" } };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, alice)],
            _ => [Call("c2", AssistantTools.SendCommand, mallory)]);
        var assistant = Assistant(model, best);

        var first = await Run(assistant, new AssistantTurn { Say = "invite alice" });
        Assert.That(first.Select(e => e.Name), Does.Contain("approve"));
        Assert.That(Data(first.First(e => e.Name == "approve"))["route"]!.GetValue<string>(), Is.EqualTo(workspace), "the card says where it goes");
        var conversation = Items(first).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();
        var second = await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = "c1", Allow = true } });
        Assert.That(best.Posts, Has.Count.EqualTo(1));
        Assert.That(second.Select(e => e.Name), Does.Contain("approve"), "mallory is another invitation: asked again");
        Assert.That(best.Posts, Has.Count.EqualTo(1), "and not sent before the person answers");
    }

    [Test]
    public async Task A_route_written_as_its_path_is_the_same_route_and_the_same_flow()
    {
        const string workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
        var best = new TwoRoutes(workspace);
        var asPath = new { schema = "invite-member", route = $"tenants/{workspace}", data = new { Email = "alice@example.com" } };
        var asId = new { schema = "invite-member", route = workspace, data = new { Email = "alice@example.com" } };
        var model = new ScriptedModel(
            _ => [Call("c1", AssistantTools.SendCommand, asPath)],
            _ => [Call("c2", AssistantTools.SendCommand, asId)],
            _ => [Words("Invited.")]);
        var assistant = Assistant(model, best);

        var first = await Run(assistant, new AssistantTurn { Say = "invite alice" });
        Assert.That(Data(first.First(e => e.Name == "approve"))["route"]!.GetValue<string>(), Is.EqualTo(workspace), "tenants/{id} asks on the workspace's catalogue");
        var conversation = Items(first).Select(i => i.Deserialize<AssistantItem>(JsonSerializerOptions.Web)!).ToList();
        var second = await Run(assistant, new AssistantTurn { Items = conversation, Decision = new AssistantDecision { Id = "c1", Allow = true } });
        Assert.That(second.Select(e => e.Name), Does.Not.Contain("approve"), "the id alone is the flow the person allowed");
        Assert.That(best.Posts, Has.Count.EqualTo(2));
        Assert.That(best.Tenants, Is.All.EqualTo(workspace), "both sent on the workspace's route");
    }

    /// <summary>The person's own route lists nothing of a workspace's; the workspace's route lists the hand-over, irreversible.</summary>
    private sealed class TwoRoutes(string workspace) : IBestSurface
    {
        public List<JsonObject> Posts { get; } = [];
        public List<string> Tenants { get; } = [];

        public Task<BestAnswer> GetAsync(string tenantId, string path, AssistantCredential credential, CancellationToken ct) =>
            Task.FromResult(path == "commands"
                ? new BestAnswer(200, tenantId == workspace
                    ? """{"commands":[{"schema":"hand-over-workspace","version":"1.0","type":"HandOverWorkspace","impact":{"categories":["access","irreversible"],"confirmation":"required","warning":"Hands it over."}},{"schema":"invite-member","version":"1.0","type":"InviteMember","impact":{"categories":["access"],"confirmation":"recommended","warning":"Lets them in."}}]}"""
                    : """{"commands":[{"schema":"start-project","version":"1.0","type":"StartProject"}]}""")
                : new BestAnswer(404, """{"error":{"code":"NOT_FOUND"}}"""));

        public Task<BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, AssistantCredential credential, CancellationToken ct)
        {
            Posts.Add(cloudEvent);
            Tenants.Add(tenantId);
            return Task.FromResult(new BestAnswer(201, """{"id":"cmd-1"}"""));
        }
    }

    private sealed class FakeBest : Dictionary<string, BestAnswer>, IBestSurface
    {
        public List<(string Path, AssistantCredential Credential)> Gets { get; } = [];
        public List<JsonObject> Posts { get; } = [];
        /// <summary>The answer for a path no entry names (an id the test cannot know beforehand), or null for 404.</summary>
        public Func<string, BestAnswer?>? Otherwise { get; init; }
        /// <summary>The answer to a command, when not the plain 201 (a refusal the test wants the turn to hear).</summary>
        public Func<JsonObject, BestAnswer>? PostAnswer { get; init; }

        public Task<BestAnswer> GetAsync(string tenantId, string path, AssistantCredential credential, CancellationToken ct)
        {
            Assert.That(tenantId, Is.EqualTo(Tenant));
            if (path != "commands") Gets.Add((path, credential));
            return Task.FromResult(TryGetValue(path, out var answer) ? answer : Otherwise?.Invoke(path) ?? new BestAnswer(404, """{"error":{"code":"NOT_FOUND"}}"""));
        }

        public Task<BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, AssistantCredential credential, CancellationToken ct)
        {
            Assert.That((tenantId, credential), Is.EqualTo((Tenant, Session)));
            Posts.Add(cloudEvent);
            return Task.FromResult(PostAnswer?.Invoke(cloudEvent) ?? new BestAnswer(201, """{"id":"cmd-1"}"""));
        }
    }
}
