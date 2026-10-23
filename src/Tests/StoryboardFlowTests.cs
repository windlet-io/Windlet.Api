using System.Text.Json;
using System.Text.Json.Nodes;
using CloudEventData;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts.Model.Composing;
using Services;
using Services.Queries;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// A production's storyboard drawn from a rehearsal (2026-10-22, Sudio.Docs#51): the storyboard lane of the flow lanes, on the pattern the video
/// lane set (#140). One rehearse-walkthrough with ProductionId and Board; the edge refuses up front what the board will be refused for; once the
/// walk is rehearsed the lane writes every panel from its step and production-pm sends the design, which the design's own edge takes as it is.
/// </summary>
[TestFixture]
public class StoryboardFlowTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Project = "3f7a2c19-6b0e-4d3a-9c1f-2e8b7a6d5c4f";
    private const string Production = "5d1b4e9a-8f3c-4b7d-9e0a-4c9f6a3b2d8e";
    private const string Walk = "6a1d8b3f-0c2e-4d5a-9b7c-8e9f0a1b2c3d";
    private const string Rehearsal = "asset://rehearsal/" + Walk;
    private static string Frame(int step) => $"asset://image/cccccccc-1111-4000-8000-00000000000{step}";

    private static AppSettings On => new() { SiteUrl = ApiServerFactory.SiteUrl };

    private static UserProfile Account(bool openai = true) => new()
    {
        Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Features = ["Storyboards"],
        ModelProviderKeysJson = openai ? "{\"openai\":{\"Ciphertext\":\"cipher-openai\",\"Hint\":\"WXYZ\",\"SetAt\":\"2026-10-04T10:00:00Z\"}}" : null
    };

    /// <summary>The board the agent wrote with the steps: the checkout's page, the pay button, the confirmation.</summary>
    private static readonly object BoardAsked = new
    {
        Title = "Pay in one tap",
        Panels = new object[]
        {
            new { Step = 1, Words = "Your cart, ready to pay." },
            new { Step = 2, Words = "One tap pays." },
            new { Step = 4, Words = "Confirmed, and done.", Camera = "close-up" }
        }
    };

    private static readonly object[] Steps =
    [
        new { Kind = "navigate", Url = "https://ledgerline.example/checkout" },
        new { Kind = "click", Text = "Pay now" },
        new { Kind = "type", Label = "Card number", Text = "4242" },
        new { Kind = "click", Text = "Confirm" }
    ];

    /// <summary>A production with its brief, and the rehearsal asked for its board as the Synchroniser folds it: pending, not walked yet.</summary>
    private static FakeDataReader Seed(DateTime? asked = null)
    {
        var reader = new FakeDataReader { FakeUserProfile = Account() };
        reader.Projects.Add(new ProjectDto { Id = Project, TenantId = Tenant, Name = "Ledgerline", Status = "active" });
        reader.Productions.Add(new ProductionDto { Id = Production, TenantId = Tenant, ProjectId = Project, Name = "Pay in one tap", Status = "draft", Language = "en", Brief = new BriefDto { Request = "A board of paying.", Summary = "The checkout, as a board." } });
        reader.Assets.Add(new AssetDto
        {
            Id = Rehearsal, CorrelationId = Walk, TenantId = Tenant, ProjectId = Project, ForProductionId = Production, Kind = "rehearsal", Source = "capturer", Status = "pending",
            CreatedAt = asked ?? DateTime.UtcNow.AddMinutes(-2), SenderKind = "page", SenderId = "person-1", BoardJson = JsonSerializer.Serialize(BoardAsked),
            StepsJson = JsonSerializer.Serialize(Steps.Select((s, i) => new { Index = i, Kind = ((dynamic)s).Kind }))
        });
        return reader;
    }

    /// <summary>The walk rehearsed: each step's page, and its still as an image asset of the project.</summary>
    private static void Rehearsed(FakeDataReader reader, int stillsKept = 4)
    {
        var walk = reader.Assets.Single(a => a.Id == Rehearsal);
        (walk.Status, walk.ReadyAt) = ("ready", DateTime.UtcNow.AddMinutes(-1));
        walk.Steps = null;
        walk.StepsJson = JsonSerializer.Serialize(new object[]
        {
            new { Index = 0, Kind = "navigate", Url = "https://ledgerline.example/checkout", PageTitle = "Ledgerline: checkout", Headings = new[] { "Your cart", "Order summary" }, Clickable = new[] { "Pay now" }, FrameAssetId = Frame(0) },
            new { Index = 1, Kind = "click", Text = "Pay now", PageTitle = "Ledgerline: card", Headings = new[] { "Card details" }, FrameAssetId = Frame(1) },
            new { Index = 2, Kind = "type", Label = "Card number", Text = "4242", PageTitle = "Ledgerline: card", FrameAssetId = stillsKept > 2 ? Frame(2) : null },
            new { Index = 3, Kind = "click", Text = "Confirm", PageTitle = "Ledgerline: paid", Headings = new[] { "Thank you" }, FrameAssetId = stillsKept > 3 ? Frame(3) : null }
        });
        for (var i = 0; i < stillsKept; i++)
            reader.Assets.Add(new AssetDto { Id = Frame(i), CorrelationId = Walk, TenantId = Tenant, ProjectId = Project, Kind = "image", Source = "capturer", Status = "ready", ContentType = "image/png", StorageKey = $"{Tenant}/{Project}/capture/{Walk}/frame-{i}.png", Width = 1280, Height = 720, CreatedAt = DateTime.UtcNow, ReadyAt = DateTime.UtcNow });
    }

    private static ProductionDto Of(FakeDataReader r) => r.Productions.Single(p => p.Id == Production);

    private static async Task<FlowDecision> Next(FakeDataReader reader)
    {
        var (ok, decision, _) = await StoryboardFlows.Lane.DecideAsync(reader, Tenant, Of(reader));
        Assert.That(ok && decision is not null, Is.True, "a rehearsal was asked for this production's board within the day");
        return decision!;
    }

    private static AssetDto Ours(string status) => new()
    {
        Id = $"asset://storyboard/{StoryboardFlows.BoardIdOf(Production, Rehearsal)}", CorrelationId = StoryboardFlows.BoardIdOf(Production, Rehearsal), TenantId = Tenant, ProjectId = Project,
        ProductionId = Production, Kind = "storyboard", Source = "generator", Status = status, CreatedAt = DateTime.UtcNow
    };

    [Test]
    public async Task From_the_rehearsal_to_its_board_and_the_design_s_own_edge_takes_the_panels_as_the_lane_writes_them()
    {
        var reader = Seed();
        var walking = await Next(reader);
        Assert.That((walking.Lane, walking.Next, walking.Moving, walking.Stage), Is.EqualTo(("storyboard", (FlowStep?)null, true, "rehearsal")));

        Rehearsed(reader);
        var decided = await Next(reader);
        var step = decided.Next!;
        Assert.That((decided.Stage, step.Schema, step.Source, step.Type, step.CorrelationId), Is.EqualTo(("board", "design-storyboard", "generator", "DesignStoryboard", StoryboardFlows.BoardIdOf(Production, Rehearsal))));
        var data = JsonSerializer.SerializeToNode(step.Data)!.AsObject();
        var panels = data["Panels"]!.AsArray();
        Assert.That(panels.Select(p => p!["FrameAssetId"]!.GetValue<string>()), Is.EqualTo(new[] { Frame(0), Frame(0), Frame(2), Frame(3) }),
            "a click's panel shows the page the click is on, and a board ending on a click closes on the page it opened");
        Assert.That(panels[0]!["Shows"]!.GetValue<string>(), Does.Contain("Ledgerline: checkout").And.Contain("Your cart").And.Contain("Next: \"Pay now\""), "the page as it is, and the click it leads into");
        Assert.That(panels[1]!["Shows"]!.GetValue<string>(), Does.StartWith("On the \"Ledgerline: checkout\" page, \"Pay now\" is clicked"));
        Assert.That((panels[2]!["Words"]!.GetValue<string>(), panels[2]!["Camera"]!.GetValue<string>(), panels[2]!["Timing"]!.GetValue<string>()), Is.EqualTo(("Confirmed, and done.", "close-up", "3 s")),
            "the agent's words and camera, held as long as the words take");
        Assert.That((panels[3]!["Shows"]!.GetValue<string>(), panels[3]!["Words"]), Is.EqualTo(("\"Confirm\" opens the \"Ledgerline: paid\" page: Thank you.", (JsonNode?)null)));
        // Sudio.Docs#128: each panel is the step done, in the module of its step; the closing page shares its click's module, so they move as one.
        Assert.That(panels.Select(p => (p!["Role"]!.GetValue<string>(), p["Module"]!.GetValue<string>())), Is.EqualTo(new[] { ("act", "step-1"), ("act", "step-2"), ("act", "step-4"), ("act", "step-4") }));

        // The design production-pm sends goes through design-storyboard's own edge as it is: frames, labels, the walk's end, the timing.
        var ce = new CloudEventRequest { Data = data };
        Assert.That(await CompositionEnricher.EnrichAsync("design-storyboard", ce, Tenant, reader, On), Is.Null);
        Assert.That(await FlowLanes.UnderWayAsync("design-storyboard", data, Tenant, reader), Is.Null, "the lane's own step is not refused as anyone's");

        reader.Assets.Add(Ours("pending"));
        var drawing = await Next(reader);
        Assert.That((drawing.Next, drawing.Moving, drawing.Stage), Is.EqualTo(((FlowStep?)null, true, "board")));
        reader.Assets.Single(a => a.Kind == "storyboard").Status = "ready";
        var made = await Next(reader);
        Assert.That((made.Moving, made.Stage, made.Why, made.Result), Is.EqualTo((false, "made", StoryboardFlows.Made, Ours("ready").Id)), "the board the console shows the card of");
    }

    [Test]
    public async Task It_stops_saying_why_when_the_walk_fails_a_still_is_missing_or_another_board_was_drawn()
    {
        var reader = Seed();
        var walk = reader.Assets.Single(a => a.Id == Rehearsal);
        (walk.Status, walk.LastError) = ("failed", "STEP_3: no field labelled Card number. The page shows Pay.");
        var failed = await Next(reader);
        Assert.That((failed.Moving, failed.Stage, failed.Why), Is.EqualTo((false, "stopped", "the rehearsal stopped before its end (STEP_3: no field labelled Card number)")));

        reader = Seed();
        Rehearsed(reader, stillsKept: 3);
        Assert.That((await Next(reader)).Why, Is.EqualTo("step 4 of the rehearsal kept no picture"));

        reader = Seed();
        Rehearsed(reader);
        reader.Assets.Add(new AssetDto { Id = "asset://storyboard/aa", CorrelationId = "aa", TenantId = Tenant, ProjectId = Project, ProductionId = Production, Kind = "storyboard", Status = "pending", CreatedAt = DateTime.UtcNow });
        Assert.That((await Next(reader)).Why, Is.EqualTo("another storyboard was drawn after the rehearsal"), "the person's own board is never drawn over");

        // Ours failed, and the director drew one after it (seen on the testbed): the page shows that board, never "could not be drawn".
        reader = Seed();
        Rehearsed(reader);
        var failedOurs = Ours("failed");
        failedOurs.CreatedAt = DateTime.UtcNow.AddMinutes(-1);
        reader.Assets.Add(failedOurs);
        Assert.That((await Next(reader)).Why, Is.EqualTo("the storyboard could not be drawn"));
        reader.Assets.Add(new AssetDto { Id = "asset://storyboard/cc", CorrelationId = "cc", TenantId = Tenant, ProjectId = Project, ProductionId = Production, Kind = "storyboard", Status = "ready", CreatedAt = DateTime.UtcNow });
        Assert.That((await Next(reader)).Why, Is.EqualTo("another storyboard was drawn after the rehearsal"));

        reader = Seed(asked: DateTime.UtcNow.AddMinutes(-20));
        Rehearsed(reader);
        reader.Assets.Single(a => a.Id == Rehearsal).ReadyAt = DateTime.UtcNow.AddMinutes(-15);
        Assert.That((await Next(reader)).Why, Is.EqualTo("a step Sudio sent did not go through (design-storyboard)"), "a design that never landed frees the board");

        reader = Seed(asked: DateTime.UtcNow - StoryboardFlows.RehearsalTooLong - TimeSpan.FromMinutes(1));
        var lost = await Next(reader);
        Assert.That((lost.Moving, lost.Why), Is.EqualTo((false, "the rehearsal never finished")), "a walk the recorder lost frees the board's steps, never for a day");

        reader = Seed(asked: DateTime.UtcNow.AddDays(-1).AddMinutes(-1));
        var (_, none, _) = await StoryboardFlows.Lane.DecideAsync(reader, Tenant, Of(reader));
        Assert.That(none, Is.Null, "past the day the person goes on");
    }

    private static CloudEventRequest Rehearse(Action<JsonObject>? edit = null)
    {
        var data = new JsonObject
        {
            ["CorrelationId"] = Guid.NewGuid().ToString(), ["TenantId"] = Tenant, ["ProjectId"] = Project, ["StartUrl"] = "https://ledgerline.example/checkout",
            ["Steps"] = JsonSerializer.SerializeToNode(Steps), ["ProductionId"] = Production, ["Board"] = JsonSerializer.SerializeToNode(BoardAsked)
        };
        edit?.Invoke(data);
        return new CloudEventRequest { Data = data };
    }

    [Test]
    public async Task A_rehearsal_for_a_board_is_refused_up_front_for_what_the_board_would_be_refused_for()
    {
        var reader = new FakeDataReader { FakeUserProfile = Account() };
        reader.Projects.Add(new ProjectDto { Id = Project, TenantId = Tenant, Name = "Ledgerline", Status = "active" });
        reader.Productions.Add(new ProductionDto { Id = Production, TenantId = Tenant, ProjectId = Project, Name = "Pay", Status = "draft", Brief = new BriefDto { Request = "r", Summary = "s" } });
        async Task<string?> Refusal(Action<JsonObject>? edit = null) => await CompositionEnricher.EnrichAsync("rehearse-walkthrough", Rehearse(edit), Tenant, reader, On);

        Assert.That(await Refusal(), Is.Null);
        Assert.That(await Refusal(d => d.Remove("ProductionId")), Does.StartWith("Board draws a production's storyboard"));
        Assert.That(await Refusal(d => d.Remove("Board")), Does.StartWith("A rehearsal names ProductionId only to draw"));
        Assert.That(await Refusal(d => { d.Remove("Board"); d.Remove("ProductionId"); }), Is.Null, "a rehearsal that only looks at pages, as before");
        Assert.That(await Refusal(d => d["Board"]!["Panels"]![2]!["Step"] = 5), Does.Contain("the walk has 4 steps"));
        Assert.That(await Refusal(d => d["Board"]!["Panels"]![2]!["Step"] = 2), Does.Contain("another panel shows already"));
        Assert.That(await Refusal(d => d["Board"]!["Panels"]!.AsArray().RemoveAt(2)), Does.StartWith("BOARD_STOPS_SHORT"));
        Assert.That(await Refusal(d => d["Board"]!["Style"] = new JsonObject { ["Preset"] = "realistic" }), Does.StartWith("REALISTIC_NEEDS_IMAGINED"));

        reader.FakeUserProfile = Account(openai: false);
        Assert.That(await Refusal(), Does.StartWith("PROVIDER_KEY_MISSING"));
        reader.FakeUserProfile = Account();
        reader.Assets.Add(new AssetDto { Id = "asset://storyboard/bb", CorrelationId = "bb", TenantId = Tenant, ProjectId = Project, ProductionId = Production, Kind = "storyboard", Status = "ready", CreatedAt = DateTime.UtcNow.AddDays(-2) });
        Assert.That(await Refusal(), Does.StartWith("REQUEST_REQUIRED"));
        Assert.That(await Refusal(d => d["Board"]!["Request"] = "Show the card step too."), Is.Null);
        Of(reader).Brief = null;
        Assert.That(await Refusal(), Does.StartWith("BRIEF_REQUIRED"));
    }

    [Test]
    public async Task While_the_board_is_coming_its_design_and_another_board_rehearsal_are_Sudio_s()
    {
        var reader = Seed();
        Assert.That(await CompositionEnricher.EnrichAsync("design-storyboard", new CloudEventRequest { Data = new JsonObject { ["CorrelationId"] = Guid.NewGuid().ToString(), ["TenantId"] = Tenant, ["ProductionId"] = Production, ["Title"] = "x", ["Panels"] = new JsonArray() } }, Tenant, reader, On),
            Does.StartWith("FLOW_UNDER_WAY"), "a director that did not wait would draw it twice");
        Assert.That(await CompositionEnricher.EnrichAsync("rehearse-walkthrough", Rehearse(), Tenant, reader, On), Does.StartWith("FLOW_UNDER_WAY"));
        Assert.That(await CompositionEnricher.EnrichAsync("rehearse-walkthrough", Rehearse(d => { d.Remove("Board"); d.Remove("ProductionId"); }), Tenant, reader, On), Is.Null, "a look at pages is anyone's");
    }

    private static async Task<JsonElement> Query(FakeDataReader reader, string name, Dictionary<string, string?> parameters, bool platform)
    {
        var endpoint = new QueryEndpoint();
        if (platform) PlatformQueries.RegisterWith(endpoint, reader); else ProductionQueries.RegisterWith(endpoint, reader, ApiServerFactory.SiteUrl);
        return JsonSerializer.SerializeToElement((await endpoint.ExecuteAsync(Tenant, name, parameters)).Data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    [Test]
    public async Task The_process_manager_and_the_page_read_the_lane_by_its_name()
    {
        var reader = Seed();
        Rehearsed(reader);
        var row = (await Query(reader, "list-productions-in-flow", [], platform: true)).GetProperty("productions").EnumerateArray().Single();
        Assert.That((row.GetProperty("lane").GetString(), row.GetProperty("originId").GetString(), row.GetProperty("captureId").ValueKind, row.GetProperty("sender").GetString()),
            Is.EqualTo(("storyboard", Rehearsal, JsonValueKind.Null, "page:person-1")), "drawn on behalf of who asked for the rehearsal");
        Assert.That(row.GetProperty("next").GetProperty("dataschema").GetString(), Is.EqualTo("design-storyboard/1.0"));

        var flow = (await Query(reader, "get-production", new() { ["productionId"] = Production }, platform: false)).GetProperty("flow");
        Assert.That((flow.GetProperty("lane").GetString(), flow.GetProperty("rehearsal").GetString(), flow.GetProperty("recording").ValueKind, flow.GetProperty("stage").GetString(), flow.GetProperty("next").GetString()),
            Is.EqualTo(("storyboard", Rehearsal, JsonValueKind.Null, "board", "design-storyboard")));
    }

    [Test]
    public void A_panel_holds_as_long_as_its_words_take()
    {
        Assert.That((StoryboardFlows.SecondsFor(null), StoryboardFlows.SecondsFor("One tap pays."), StoryboardFlows.SecondsFor(string.Join(' ', Enumerable.Repeat("word", 300)))), Is.EqualTo((3d, 3d, 60d)));
    }
}
