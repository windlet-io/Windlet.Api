using System.Text.Json;
using System.Text.Json.Nodes;
using CloudEventData;
using Contracts.Model.Accounting;
using Contracts.Model.Composing;
using Contracts.Model.Writing;
using Services;
using Services.Queries;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// A production carried on from a recording (2026-10-22, Sudio.Docs#140): ONE decision (ProductionFlows) read three ways. production-pm sends
/// list-productions-in-flow's next; get-production says how it stands and offers no render meanwhile; render-production refuses a render that
/// would cut the footage before its script and voice. From the recording to its video, one step at a time, each under an id made from what it
/// is for; it waits for the person only for a voice, and never undoes their choices.
/// </summary>
[TestFixture]
public class ProductionFlowTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
    private const string Production = "7e1d2c3b-4a5f-4e6d-9c8b-7a6f5e4d3c2b";
    private const string Old = "asset://capture/1a1a1a1a-2b2b-4c3c-8d4d-5e5e5e5e5e5e";
    private const string New = "asset://capture/2b2b2b2b-3c3c-4d4d-8e5e-6f6f6f6f6f6f";
    private const string OldScript = "3c3c3c3c-4d4d-4e5e-8f6f-7a7a7a7a7a7a";
    private const string Brief = "How an employee asks for a holiday in Remundo, for new staff.";

    /// <summary>Nir's Holiday production the moment its new recording is ready: the old footage, the old script with its spoken take, no voice of its own.</summary>
    private static (FakeDataReader Reader, DateTime Ready) Holiday()
    {
        var ready = DateTime.UtcNow.AddMinutes(-5);
        var reader = new FakeDataReader();
        reader.Projects.Add(new ProjectDto { Id = Project, TenantId = Tenant, Name = "Remundo", Status = "active" });
        reader.Productions.Add(new ProductionDto
        {
            Id = Production, TenantId = Tenant, ProjectId = Project, Name = "Holiday", Status = "draft", Language = "en", ScriptId = OldScript, NarrationId = "old-take",
            FootageAssetId = Old, FootageChosenAt = ready.AddHours(-2), Brief = new BriefDto { Request = "Holiday", Summary = Brief }
        });
        reader.Assets.Add(new AssetDto { Id = Old, TenantId = Tenant, ProjectId = Project, ForProductionId = Production, Kind = "capture", Status = "ready", ReadyAt = ready.AddHours(-3), CreatedAt = ready.AddHours(-3) });
        reader.Assets.Add(new AssetDto { Id = New, TenantId = Tenant, ProjectId = Project, ForProductionId = Production, Kind = "capture", Status = "ready", ReadyAt = ready, CreatedAt = ready.AddMinutes(-1), SenderKind = "page", SenderId = "person-1" });
        reader.Scripts.Add(new ScriptDto { Id = OldScript, TenantId = Tenant, ProjectId = Project, CaptureId = Old["asset://capture/".Length..], Status = "ready", Tone = "warm", CreatedAt = ready.AddHours(-3), TakeId = "old-take", TakeHandlingJson = """{"status":"completed"}""" });
        return (reader, ready);
    }

    private static ProductionDto Of(FakeDataReader r) => r.Productions.Single(p => p.Id == Production);

    private static async Task<FlowDecision> Next(FakeDataReader reader)
    {
        var (ok, facts) = await ProductionFlows.ReadAsync(reader, Tenant, Of(reader));
        Assert.That(ok && facts is not null, Is.True, "a recording was asked for this production within the day");
        return ProductionFlows.Next(facts!);
    }

    private static JsonElement Data(FlowStep step) => JsonSerializer.SerializeToElement(step.Data);

    private static ScriptDto Written(string id, string status, DateTime at) =>
        new() { Id = id, TenantId = Tenant, ProjectId = Project, CaptureId = New, Status = status, CreatedAt = at };

    [Test]
    public async Task From_the_recording_to_its_video_one_step_at_a_time()
    {
        var (reader, ready) = Holiday();

        var step = (await Next(reader)).Next!;
        Assert.That((step.Schema, step.Source, step.Type, step.CorrelationId), Is.EqualTo(("choose-footage", "composer", "ChooseFootage", Production)));
        Assert.That(Data(step).GetProperty("CaptureId").GetString(), Is.EqualTo(New));

        Of(reader).FootageAssetId = New;
        step = (await Next(reader)).Next!;
        Assert.That((step.Schema, step.Source, step.CorrelationId), Is.EqualTo(("draft-script", "screenwriter", ProductionFlows.ScriptIdOf(Production, New))),
            "the old script was cut from the old recording's marks: it cannot be reused");
        Assert.That((Data(step).GetProperty("CaptureId").GetString(), Data(step).GetProperty("Intent").GetString(), Data(step).GetProperty("Language").GetString(), Data(step).GetProperty("Tone").GetString()),
            Is.EqualTo((New, Brief, "en", "warm")), "the brief, in the language and tone of the script it replaces");

        reader.Scripts.Add(Written("s1", "pending", ready.AddMinutes(1)));
        Assert.That((await Next(reader)).Why, Is.EqualTo("the script is being written"), "never a second draft: it would fail the first");
        reader.Scripts.Single(s => s.Id == "s1").Status = "ready";
        step = (await Next(reader)).Next!;
        Assert.That((step.Schema, Data(step).GetProperty("ScriptId").GetString()), Is.EqualTo(("choose-script", "s1")));

        (Of(reader).ScriptId, Of(reader).NarrationId) = ("s1", null);
        var waiting = await Next(reader);
        Assert.That((waiting.Next, waiting.WaitingFor), Is.EqualTo(((FlowStep?)null, "voice")), "the one thing it waits for");
        reader.FakeUserProfile = new UserProfile { LicenseName = "Beta", DefaultVoice = "warm" };
        step = (await Next(reader)).Next!;
        Assert.That((step.Schema, step.CorrelationId, Data(step).GetProperty("ProductionId").GetString()), Is.EqualTo(("narrate-script", ProductionFlows.TakeIdOf(Production, "s1"), Production)),
            "the account's default voice is a voice the person chose");

        var take = reader.Scripts.Single(s => s.Id == "s1");
        (take.TakeId, take.TakeHandlingJson) = ("t1", """{"status":"running"}""");
        Assert.That((await Next(reader)).Why, Is.EqualTo("the take is being spoken"));
        (take.TakeHandling, take.TakeHandlingJson) = (null, """{"status":"completed"}""");
        step = (await Next(reader)).Next!;
        Assert.That((step.Schema, Data(step).GetProperty("NarrationId").GetString()), Is.EqualTo(("choose-narration", "t1")));

        Of(reader).NarrationId = "t1";
        step = (await Next(reader)).Next!;
        Assert.That((step.Schema, step.Source, step.CorrelationId), Is.EqualTo(("render-production", "renderer", ProductionFlows.RenderIdOf(Production, New, "s1", "t1"))));

        reader.Assets.Add(new AssetDto { Id = $"asset://render/{step.CorrelationId}", TenantId = Tenant, ProjectId = Project, ProductionId = Production, Kind = "render", Status = "pending", ScriptId = "s1", CreatedAt = ready.AddMinutes(9) });
        var cutting = await Next(reader);
        Assert.That((cutting.Next, cutting.Moving, cutting.Stage), Is.EqualTo(((FlowStep?)null, true, "render")), "being cut is not made: nothing plays yet");
        reader.Assets.Single(a => a.Kind == "render").Status = "ready";
        var made = await Next(reader);
        Assert.That((made.Next, made.Moving, made.Stage, made.Why), Is.EqualTo(((FlowStep?)null, false, "made", "the video of the recording is made")));
    }

    [Test]
    public async Task It_never_undoes_the_person_and_a_render_of_the_footage_alone_does_not_end_it()
    {
        var (reader, ready) = Holiday();
        Of(reader).FootageChosenAt = ready.AddMinutes(1);
        var moved = await Next(reader);
        Assert.That((moved.Next, moved.Why), Is.EqualTo(((FlowStep?)null, "other footage was chosen after the recording")));

        (reader, ready) = Holiday();
        Of(reader).FootageAssetId = New;
        reader.Assets.Add(new AssetDto { Id = "asset://render/aa", TenantId = Tenant, ProjectId = Project, ProductionId = Production, Kind = "render", Status = "ready", ScriptId = OldScript, CreatedAt = ready.AddMinutes(1) });
        Assert.That((await Next(reader)).Next!.Schema, Is.EqualTo("draft-script"), "a director's early render cut the old script: the flow goes on");

        reader.Scripts.Add(Written("s1", "failed", ready.AddMinutes(1)));
        Assert.That((await Next(reader)).Next, Is.Null, "a failed script stops it: the person hears why");
        reader.Scripts.RemoveAll(s => s.Id == "s1");
        Of(reader).Brief = new BriefDto { Request = "Holiday", Summary = "Holiday." };
        Assert.That((await Next(reader)).Why, Is.EqualTo("the brief is too short to write a script from"));
    }

    [Test]
    public void Ids_are_made_from_what_they_are_for_in_any_case_and_each_is_its_own()
    {
        var script = ProductionFlows.ScriptIdOf(Production, New);
        Assert.That(script[14], Is.EqualTo('5'), "a name-based UUID, version 5 shape");
        Assert.That(ProductionFlows.ScriptIdOf(Production.ToUpperInvariant(), New["asset://capture/".Length..].ToUpperInvariant()), Is.EqualTo(script));
        Assert.That(ProductionFlows.ScriptIdOf(Production, Old), Is.Not.EqualTo(script));
        Assert.That(new[] { script, ProductionFlows.TakeIdOf(Production, script), ProductionFlows.RenderIdOf(Production, New, script, "t1") }.Distinct().Count(), Is.EqualTo(3));
    }

    private static async Task<JsonElement> Query(FakeDataReader reader, string name, Dictionary<string, string?> parameters, bool platform)
    {
        var endpoint = new QueryEndpoint();
        if (platform) PlatformQueries.RegisterWith(endpoint, reader); else ProductionQueries.RegisterWith(endpoint, reader, ApiServerFactory.SiteUrl);
        return JsonSerializer.SerializeToElement((await endpoint.ExecuteAsync(Tenant, name, parameters)).Data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    [Test]
    public async Task The_process_manager_is_handed_the_next_command_as_it_goes_on_the_wire()
    {
        var (reader, _) = Holiday();
        var row = (await Query(reader, "list-productions-in-flow", [], platform: true)).GetProperty("productions").EnumerateArray().Single();
        Assert.That((row.GetProperty("productionId").GetString(), row.GetProperty("captureId").GetString(), row.GetProperty("sender").GetString()), Is.EqualTo((Production, New, "page:person-1")),
            "one row per production, from its newest recording");
        var next = row.GetProperty("next");
        Assert.That((next.GetProperty("dataschema").GetString(), next.GetProperty("source").GetString(), next.GetProperty("type").GetString(), next.GetProperty("correlationId").GetString()),
            Is.EqualTo(("choose-footage/1.0", "composer", "ChooseFootage", Production)));
        Assert.That(next.GetProperty("data").GetProperty("CaptureId").GetString(), Is.EqualTo(New), "the payload's members as its schema spells them");

        var (archived, _) = Holiday();
        archived.Productions.Single().Status = "archived";
        Assert.That((await Query(archived, "list-productions-in-flow", [], platform: true)).GetProperty("productions").GetArrayLength(), Is.Zero);
        var (late, _) = Holiday();
        late.Assets.Single(a => a.Id == New).ReadyAt = DateTime.UtcNow.AddDays(-1).AddMinutes(-1);
        late.Assets.RemoveAll(a => a.Id == Old);
        Assert.That((await Query(late, "list-productions-in-flow", [], platform: true)).GetProperty("productions").GetArrayLength(), Is.Zero, "past the day the person goes on");
    }

    [Test]
    public async Task The_page_says_how_the_video_stands_and_offers_no_render_while_Sudio_makes_it()
    {
        var (reader, _) = Holiday();
        Of(reader).FootageAssetId = New;
        var production = await Query(reader, "get-production", new() { ["productionId"] = Production }, platform: false);
        var flow = production.GetProperty("flow");
        Assert.That((flow.GetProperty("recording").GetString(), flow.GetProperty("next").GetString(), flow.GetProperty("stands").GetString()), Is.EqualTo((New, "draft-script", "the footage has no script of its own")));
        Assert.That(production.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("command").GetString()), Does.Not.Contain("render-production"), "the director follows the page's actions: none to render early");

        // A board rehearsal asked after the recording (Sudio.Docs#51) is the newest lane the page shows, and the video is still being made:
        // no render is offered all the same.
        reader.Assets.Add(new AssetDto { Id = "asset://rehearsal/5e5e5e5e-6f6f-4a7a-8b8b-9c9c9c9c9c9c", TenantId = Tenant, ProjectId = Project, ForProductionId = Production, Kind = "rehearsal",
            Status = "pending", CreatedAt = DateTime.UtcNow, BoardJson = """{"Title":"Holiday","Panels":[{"Step":1}]}""" });
        var both = await Query(reader, "get-production", new() { ["productionId"] = Production }, platform: false);
        Assert.That(both.GetProperty("flow").GetProperty("lane").GetString(), Is.EqualTo("storyboard"));
        Assert.That(both.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("command").GetString()), Does.Not.Contain("render-production"), "the video lane still holds the render");
        reader.Assets.RemoveAll(a => a.Kind == "rehearsal");

        reader.Assets.RemoveAll(a => a.Kind == "capture");
        var plain = await Query(reader, "get-production", new() { ["productionId"] = Production }, platform: false);
        Assert.That(plain.GetProperty("flow").ValueKind, Is.EqualTo(JsonValueKind.Null), "no recording asked for it: no flow");
        Assert.That(plain.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("command").GetString()), Does.Contain("render-production"));
    }

    [Test]
    public async Task While_Sudio_makes_the_video_its_steps_are_its_own_and_free_again_once_it_waits_on_the_person()
    {
        var (reader, ready) = Holiday();
        Of(reader).FootageAssetId = New;
        async Task<bool> Refused(string schema, object data) =>
            (await CompositionEnricher.EnrichAsync(schema, new CloudEventRequest { Data = JsonSerializer.SerializeToNode(data)!.AsObject() }, Tenant, reader) ?? string.Empty).StartsWith("FLOW_UNDER_WAY");
        object Render(string id) => new { CorrelationId = id, TenantId = Tenant, ProjectId = Project, ProductionId = Production };

        // The flow is about to write the recording's script: what a director that did not wait sent on 2026-10-22 is refused.
        Assert.That(await Refused("render-production", Render(Guid.NewGuid().ToString())), Is.True, "the footage alone, before its script and voice");
        Assert.That(await Refused("draft-script", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = Project, CaptureId = New, Intent = Brief }), Is.True, "a second script, paid twice");
        Assert.That(await Refused("choose-footage", new { CorrelationId = Production, TenantId = Tenant, CaptureId = Old }), Is.True);
        var own = (await Next(reader)).Next!;
        Assert.That(await Refused("draft-script", own.Data), Is.False, "the flow's own step");
        Assert.That(await Refused("draft-script", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = Project, CaptureId = Old, Intent = Brief }), Is.False, "another recording is not the flow's");

        // While its script is written, a take is refused too.
        reader.Scripts.Add(Written("s1", "pending", ready.AddMinutes(1)));
        Assert.That(await Refused("narrate-script", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = Project, ScriptId = "s1" }), Is.True, "found through the script's recording");

        // At the flow's last step, its own render goes ahead and another is still refused.
        var s1 = reader.Scripts.Single(s => s.Id == "s1");
        (s1.Status, s1.TakeId, s1.TakeHandlingJson) = ("ready", "t1", """{"status":"completed"}""");
        (Of(reader).ScriptId, Of(reader).NarrationId) = ("s1", "t1");
        Assert.That(await Refused("render-production", Render(ProductionFlows.RenderIdOf(Production, New, "s1", "t1"))), Is.False);
        Assert.That(await Refused("render-production", Render(Guid.NewGuid().ToString())), Is.True);

        // Waiting for a voice, the person decides: a video without one goes ahead; a take in a voice nobody chose does not, choose-voice is
        // the way (on sudio.io the director, told the video waits for a voice, picked one itself and narrated).
        (reader, _) = Holiday();
        (Of(reader).FootageAssetId, Of(reader).ScriptId, Of(reader).NarrationId) = (New, "s1", null);
        reader.Scripts.Add(Written("s1", "ready", DateTime.UtcNow));
        Assert.That(await Refused("render-production", Render(Guid.NewGuid().ToString())), Is.False);
        var take = await CompositionEnricher.EnrichAsync("narrate-script", new CloudEventRequest { Data = JsonSerializer.SerializeToNode(new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = Project, ScriptId = "s1", Voice = "warm" })!.AsObject() }, Tenant, reader);
        Assert.That(take, Does.StartWith("VOICE_NOT_CHOSEN").And.Contain("choose-voice"));
        Assert.That(await CompositionEnricher.EnrichAsync("choose-voice", new CloudEventRequest { Data = JsonSerializer.SerializeToNode(new { CorrelationId = Production, TenantId = Tenant, Voice = "warm" })!.AsObject() }, Tenant, reader) ?? string.Empty,
            Does.Not.StartWith("VOICE_NOT_CHOSEN").And.Not.StartWith("FLOW_UNDER_WAY"), "choosing the voice is the way on");
        Assert.That(await CompositionEnricher.EnrichAsync("narrate-script", new CloudEventRequest { Data = JsonSerializer.SerializeToNode(new { CorrelationId = Guid.NewGuid().ToString(), TenantId = Tenant, ProjectId = Project, ScriptId = "not-a-script", ProductionId = Production })!.AsObject() }, Tenant, reader) ?? string.Empty,
            Does.Not.StartWith("VOICE_NOT_CHOSEN"), "a script nobody can read is the edge's own refusal, not this one");

        // A script whose every scene says its voice is a voice chosen: the flow speaks it.
        var voiced = reader.Scripts.Single(s => s.Id == "s1");
        voiced.ScenesJson = """[{"index":0,"title":"A","inMs":0,"outMs":1000,"narration":"Hi.","voice":"warm"}]""";
        voiced.Scenes = null!;
        Assert.That((await Next(reader)).Next!.Schema, Is.EqualTo("narrate-script"));
    }

    [Test]
    public async Task A_brief_draft_script_cannot_take_is_never_cut_the_request_stands_in_or_the_flow_stops()
    {
        var (reader, _) = Holiday();
        Of(reader).FootageAssetId = New;
        var request = "Show a new employee how to ask for a day of holiday in Remundo.";
        Of(reader).Brief = new BriefDto { Request = request, Summary = new string('x', 1500) };
        Assert.That(Data((await Next(reader)).Next!).GetProperty("Intent").GetString(), Is.EqualTo(request), "the summary is over draft-script's 1000: the request is written from");
        Of(reader).Brief = new BriefDto { Request = new string('y', 1200), Summary = new string('x', 1500) };
        var stopped = await Next(reader);
        Assert.That((stopped.Next, stopped.Moving, stopped.Why), Is.EqualTo(((FlowStep?)null, false, "the brief is too long to write a script from")),
            "a step the edge would refuse every time is never sent: the steps are the person's");
    }

    [Test]
    public async Task The_flow_follows_the_newest_ready_recording_as_the_process_manager_does()
    {
        var (reader, ready) = Holiday();
        const string later = "asset://capture/4d4d4d4d-5e5e-4f6f-8a7a-8b8b8b8b8b8b";
        // Asked first, ready last: the one the process manager follows (list-productions-in-flow reads newest ready first).
        reader.Assets.Add(new AssetDto { Id = later, TenantId = Tenant, ProjectId = Project, ForProductionId = Production, Kind = "capture", Status = "ready", ReadyAt = ready.AddMinutes(2), CreatedAt = ready.AddMinutes(-10) });
        var (_, facts) = await ProductionFlows.ReadAsync(reader, Tenant, Of(reader));
        Assert.That(facts!.Capture.Id, Is.EqualTo(later));
    }

    [Test]
    public async Task A_take_asked_with_the_script_id_in_capitals_is_still_the_flow_s()
    {
        var (reader, ready) = Holiday();
        Of(reader).FootageAssetId = New;
        reader.Scripts.Add(Written("4d4d4d4d-5e5e-4f6f-8a7a-8b8b8b8b8b8b", "pending", ready.AddMinutes(1)));
        var refusal = await CompositionEnricher.EnrichAsync("narrate-script", new CloudEventRequest { Data = new JsonObject
            { ["CorrelationId"] = Guid.NewGuid().ToString(), ["TenantId"] = Tenant, ["ProjectId"] = Project, ["ScriptId"] = "4D4D4D4D-5E5E-4F6F-8A7A-8B8B8B8B8B8B" } }, Tenant, reader);
        Assert.That(refusal, Does.StartWith("FLOW_UNDER_WAY"), "narrate-script's edge lower-cases it: so does the guard");
    }

    [Test]
    public async Task A_failed_render_stops_the_flow_and_says_so()
    {
        var (reader, ready) = Holiday();
        (Of(reader).FootageAssetId, Of(reader).ScriptId, Of(reader).NarrationId) = (New, "s1", "t1");
        reader.Scripts.Add(Written("s1", "ready", ready.AddMinutes(1)));
        reader.Assets.Add(new AssetDto { Id = "asset://render/ff", TenantId = Tenant, ProjectId = Project, ProductionId = Production, Kind = "render", Status = "failed", ScriptId = "s1", CreatedAt = ready.AddMinutes(3) });
        var failed = await Next(reader);
        Assert.That((failed.Next, failed.Moving, failed.Why), Is.EqualTo(((FlowStep?)null, false, "the render failed")), "never read as the video made");
    }

    [Test]
    public async Task A_step_that_never_lands_stops_the_flow_and_frees_the_steps()
    {
        var (reader, _) = Holiday();
        reader.Assets.Single(a => a.Id == New).ReadyAt = DateTime.UtcNow.AddMinutes(-15);
        var stalled = await Next(reader);
        Assert.That((stalled.Next, stalled.Moving, stalled.Why), Is.EqualTo(((FlowStep?)null, false, "a step Sudio sent did not go through (choose-footage)")),
            "refused by the edge, or taken and dropped: not a day of FLOW_UNDER_WAY");
        Assert.That(await CompositionEnricher.EnrichAsync("choose-footage", new CloudEventRequest { Data = new JsonObject { ["CorrelationId"] = Production, ["TenantId"] = Tenant, ["CaptureId"] = New } }, Tenant, reader),
            Does.Not.StartWith("FLOW_UNDER_WAY"));
    }

    [Test]
    public async Task The_page_says_the_flow_moves_while_a_step_is_under_way_with_nothing_to_send()
    {
        var (reader, ready) = Holiday();
        Of(reader).FootageAssetId = New;
        reader.Scripts.Add(Written("s1", "pending", ready.AddMinutes(1)));
        var flow = (await Query(reader, "get-production", new() { ["productionId"] = Production }, platform: false)).GetProperty("flow");
        Assert.That((flow.GetProperty("moving").GetBoolean(), flow.GetProperty("next").ValueKind, flow.GetProperty("stands").GetString(), flow.GetProperty("stage").GetString()),
            Is.EqualTo((true, JsonValueKind.Null, "the script is being written", "script")));
    }
}
