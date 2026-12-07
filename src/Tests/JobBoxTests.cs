using System.Net;

namespace Windlet.Tests;

/// <summary>
/// What a renter's agent reads before it orders (Windlet.Ui#51): run-job and the run workflows say what a job's box is (no network,
/// no inbound port, a read-only filesystem but /tmp, uid 65534) and how to run an image the same way where it costs nothing,
/// so an agent with nothing but the catalogue picks or builds an image that runs, and wastes no order finding out.
/// </summary>
[TestFixture]
public class JobBoxTests
{
    private const string LocalRun = "docker run --rm --network none --read-only --tmpfs /tmp --user 65534:65534 --gpus all";
    private WindletServerFactory _factory = null!;
    private HttpClient _agent = null!;
    private string _person = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _person = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _person));
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _factory.Dispose();
    }

    private async Task<string> Read(string path)
    {
        var response = await _agent.GetAsync($"/api/best/tenants/{_person}/{path}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), path);
        return (await Testbed.Json(response)).ToString();
    }

    [Test]
    public async Task Run_job_says_what_the_jobs_box_is_and_how_to_run_an_image_in_it_first()
    {
        var schema = await Read("commands/run-job/1.0");

        Assert.That(schema, Does.Contain("no network").And.Contain("no inbound port").And.Contain("read-only filesystem except /tmp").And.Contain("/work, scratch on the order").And.Contain("uid 65534"));
        Assert.That(schema, Does.Contain(LocalRun), "the agent can try the image as the node will run it, for nothing");
        Assert.That(schema, Does.Contain("get-stacks"), "and is pointed at the stacks when it would fetch a model at start");
        Assert.That(schema, Does.Contain("own cards").And.Contain("at no price"), "it runs on the account's own card, so nothing of it is billed");
        Assert.That(schema, Does.Contain("progress_pct").And.Contain("an hour or more").And.Contain("six hours"), "a first pull takes as long as the node's link needs, and is followed by its progress");
        Assert.That(schema, Does.Not.Contain("fetched by the job"), "a job has no network to fetch anything with");
    }

    [TestCase("io.windlet.workflows.run-a-job")]
    [TestCase("io.windlet.workflows.push-and-run-an-image")]
    public async Task The_run_workflows_say_a_first_pull_takes_what_the_nodes_link_needs_and_how_to_follow_it(string workflow)
    {
        var recipe = await Read($"workflows/{workflow}");

        Assert.That(recipe, Does.Contain("an hour or more").And.Contain("progress_pct").And.Contain("while it rises, wait").And.Contain("stops moving").And.Contain("six hours"));
        Assert.That(recipe, Does.Not.Contain("for minutes"), "a model image's first pull is no matter of minutes on a slow link");
    }

    [TestCase("io.windlet.workflows.run-a-job")]
    [TestCase("io.windlet.workflows.push-and-run-an-image")]
    public async Task The_run_workflows_say_the_box_and_the_local_run_before_the_order(string workflow)
    {
        var recipe = await Read($"workflows/{workflow}");

        Assert.That(recipe, Does.Contain("no network").And.Contain("no inbound port"));
        Assert.That(recipe, Does.Contain(LocalRun));
        Assert.That(recipe, Does.Contain("DeadlineSeconds always").Or.Contain("DeadlineSeconds (always"), "a deadline caps what a hung job costs");
        Assert.That(recipe, Does.Contain("stop-job"), "a run going wrong is stopped before it costs more");
    }

    [Test]
    public async Task An_argument_too_long_is_refused_without_advice_to_fetch_it()
    {
        var refused = await _agent.PostAsync($"/api/best/tenants/{_person}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = _person, Model = Testbed.OwnModel, Image = "busybox:1.36", Args = new[] { string.Concat(Enumerable.Repeat("é", 600)) } }));

        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var body = await refused.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("Args").And.Contain("in the image"));
        Assert.That(body, Does.Not.Contain("have the job fetch"));
    }
}
