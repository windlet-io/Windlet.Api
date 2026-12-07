using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Json.Schema;
using NUnit.Framework;
using Windlet.Api.Services;
using Windlet.Contracts;
using Windlet.Services;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

namespace Windlet.Tests;

/// <summary>The contract between the platform and the images an order runs (Windlet.Ui#219), served by get-contract as JSON Schemas.</summary>
[TestFixture]
public class ContractTests
{
    private WindletServerFactory _factory = null!;

    [SetUp]
    public void SetUp() => _factory = new WindletServerFactory();

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private async Task<JsonElement> Contract(string query = "")
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));
        var answer = await agent.GetAsync($"/api/best/tenants/{person}/queries/get-contract{query}");
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK), await answer.Content.ReadAsStringAsync());
        return await Testbed.Json(answer);
    }

    private static bool Valid(JsonElement schema, string instance) =>
        TemplateContract.Built(schema).Evaluate(JsonDocument.Parse(instance).RootElement).IsValid;

    [Test]
    public async Task A_signed_in_account_reads_the_contract_an_image_meets_by_its_version()
    {
        var contract = await Contract();

        Assert.That(contract.GetProperty("version").GetString(), Is.EqualTo("1.0"));
        Assert.That(contract.GetProperty("versions").EnumerateArray().Select(v => v.GetString()), Is.EqualTo(new[] { "1.0" }));
        var training = contract.GetProperty("training");
        Assert.That(training.GetProperty("line_prefix").GetString(), Is.EqualTo(BestWorkflowCatalogue.TrainingPrefix), "the prefix the workflows and the Training tab read");
        Assert.That(training.GetProperty("line_max_chars").GetInt32(), Is.EqualTo(4096));
        Assert.That(training.GetProperty("resume").GetProperty("placeholder").GetString(), Is.EqualTo("{dir}"));
        var serving = contract.GetProperty("serving");
        Assert.That(serving.GetProperty("path").GetString(), Is.EqualTo("/v1/chat/completions"));
        foreach (var schema in new[] { training.GetProperty("line"), serving.GetProperty("request"), serving.GetProperty("response") })
        {
            Assert.That(() => TemplateContract.Built(schema), Throws.Nothing, "each is a JSON Schema a template author can validate against");
            Assert.That(schema.GetProperty("$schema").GetString(), Is.EqualTo("https://json-schema.org/draft/2020-12/schema"));
            Assert.That(schema.GetProperty("$id").GetString(), Does.StartWith("https://windlet.io/contract/1.0/"));
        }
        Assert.That((await Contract("?version=1.0")).GetProperty("version").GetString(), Is.EqualTo("1.0"));
    }

    [Test]
    public async Task A_version_the_platform_does_not_know_is_refused_naming_the_ones_it_does()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var answer = await agent.GetAsync($"/api/best/tenants/{person}/queries/get-contract?version=2.0");

        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await answer.Content.ReadAsStringAsync(), Does.Contain("version").And.Contain("1.0"));
    }

    [Test]
    public async Task The_training_line_takes_couchs_own_line_and_refuses_one_with_no_step_or_no_measure()
    {
        var line = (await Contract()).GetProperty("training").GetProperty("line");

        Assert.That(Valid(line, """{"step": 100, "loss": 2.31, "val_loss": 2.4, "lr": 0.001, "sample": "ROMEO:\nWhat"}"""), Is.True, "a text sample is carried, not refused");
        Assert.That(Valid(line, """{"step": 0, "accuracy": 0.14}"""), Is.True, "any measure, not only a loss");
        Assert.That(Valid(line, """{"loss": 2.31}"""), Is.False, "no step");
        Assert.That(Valid(line, """{"step": -1, "loss": 2.31}"""), Is.False, "a step under 0");
        Assert.That(Valid(line, """{"step": 1.5, "loss": 2.31}"""), Is.False, "a step that is not whole");
        Assert.That(Valid(line, """{"step": 100}"""), Is.False, "nothing to chart");
        Assert.That(Valid(line, """{"step": 1, "sample": "hi"}"""), Is.False, "a sample alone charts nothing");
        Assert.That(Valid(line, """{"step": 1, "Loss": 2}"""), Is.False, "a name the chart does not take charts nothing");
        Assert.That(Valid(line, """{"step": 1, "loss": null, "val_loss": 2.1}"""), Is.True, "a member that is no number is carried, not refused, as the Training tab reads it");
        Assert.That(Valid(line, """{"step": 1e300, "loss": 1}"""), Is.False, "a step past what a page holds exactly");
        Assert.That(Valid(line, """{"step": 1, "loss\n": 2}"""), Is.False, "a name ending in a newline is no measure's");
        Assert.That(Valid(line, """{"step": 1, "loss": 1e999}"""), Is.False, "a number past a double's range charts nothing");
    }

    [Test]
    public async Task The_chat_shape_takes_what_the_playground_sends_and_what_a_server_answers()
    {
        var serving = (await Contract()).GetProperty("serving");
        var request = serving.GetProperty("request");
        var response = serving.GetProperty("response");

        Assert.That(Valid(request, """{"messages": [{"role": "user", "content": "ROMEO:"}], "max_tokens": 500, "temperature": 0.8, "top_k": 40}"""), Is.True);
        Assert.That(Valid(request, """{"messages": []}"""), Is.False);
        Assert.That(Valid(request, """{"messages": [{"role": "tool", "content": "x"}]}"""), Is.False);
        Assert.That(Valid(request, """{"messages": [{"role": "user", "content": "x"}], "temperature": 3}"""), Is.False);
        Assert.That(Valid(response, """{"choices": [{"message": {"role": "assistant", "content": "What light"}}]}"""), Is.True);
        Assert.That(Valid(response, """{"error": {"message": "max_tokens: 1 to 2000", "type": "invalid_request"}}"""), Is.True, "a refusal says why");
        Assert.That(Valid(response, """{"choices": []}"""), Is.False);
        Assert.That(Valid(response, """{"message": {"content": "x"}}"""), Is.False, "Ollama's /api/chat shape is not contract 1's");
    }

    [Test]
    public async Task Train_on_your_data_continues_a_run_by_the_templates_resume_and_names_no_template()
    {
        var person = Guid.NewGuid().ToString();
        using var agent = _factory.WithKey(await Testbed.KeyFor(_factory, person));

        var recipe = (await Testbed.Json(await agent.GetAsync($"/api/best/tenants/{person}/workflows/io.windlet.workflows.train-on-your-data"))).ToString();

        Assert.That(recipe, Does.Contain("resume is not null").And.Contain("holds its resume_file").And.Contain("{dir} replaced by /input/orders/<order id>").And.Contain("starts afresh"));
        Assert.That(recipe, Does.Contain("get-contract"));
        foreach (var name in StackCatalogue.Load(Testbed.StacksPath()).Templates.Select(t => t.Name))
            Assert.That(Regex.IsMatch(recipe, $@"(?<![\w-]){Regex.Escape(name)}(?![\w-])"), Is.False, $"led by the contract, never by a template's name: {name}");
    }

    [Test]
    public async Task The_contract_is_not_on_the_public_surface()
    {
        using var http = _factory.CreateClient();
        Assert.That((await http.GetAsync("/api/best/public/queries/get-contract")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public void The_contract_says_a_run_is_continued_only_from_an_output_that_holds_the_templates_resume_file()
    {
        var endpoint = new QueryEndpoint();
        ContractQueries.RegisterWith(endpoint, TemplateContract.LoadAll(Path.Combine(AppContext.BaseDirectory, TemplateContract.Folder)));
        var description = endpoint.GetCatalogue("tenant-1", "https://x", QueryLanes.Tenant).Single(q => q.Schema == "get-contract").Description;
        Assert.That(description, Does.Contain("resume_file"));
    }

    [Test]
    public void Every_version_the_catalogue_may_name_is_one_get_contract_serves()
    {
        Assert.That(TemplateContract.Versions, Is.EqualTo(new[] { TemplateContract.Latest }));
        foreach (var version in TemplateContract.Versions)
            Assert.That(TemplateContract.Load(Path.Combine(AppContext.BaseDirectory, TemplateContract.Folder), version), Is.Not.Null);
    }
}
