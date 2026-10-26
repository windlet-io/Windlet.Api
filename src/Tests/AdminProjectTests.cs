using System.Net;
using System.Net.Http.Headers;

namespace Windlet.Tests;

/// <summary>
/// Administrators signed in on a Hanko project of their own (<c>AdminJwtSettings</c>), apart from the people's: every person of it
/// is an administrator, whose session and whose agents' keys open the admin lane and nothing else, and a person's session never
/// opens the admin lane.
/// </summary>
[TestFixture]
public class AdminProjectTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private WindletServerFactory _factory = null!;
    private string _admin = null!;

    [SetUp]
    public void SetUp()
    {
        _admin = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    [Test]
    public async Task An_administrators_session_from_their_own_project_opens_the_admin_lane_and_never_an_account()
    {
        using var admin = _factory.WithAdminSession(_admin);
        var administrators = await admin.GetAsync($"{Lane}/queries/get-administrators");
        Assert.That(administrators.StatusCode, Is.EqualTo(HttpStatusCode.OK), await administrators.Content.ReadAsStringAsync());
        Assert.That((await admin.GetAsync($"{Lane}/queries/get-fleet")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        Assert.That((await admin.GetAsync($"/api/best/tenants/{_admin}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "its own subject as an account");
        Assert.That((await admin.GetAsync($"/api/best/tenants/{Guid.NewGuid()}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task A_persons_session_never_opens_the_admin_lane_once_administrators_sign_in_on_a_project_of_their_own()
    {
        using var person = _factory.WithSession(_admin);
        Assert.That((await person.GetAsync($"{Lane}/queries/get-administrators")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK),
            "the same subject on the people's project is a person");
        Assert.That((await person.GetAsync($"/api/best/tenants/{_admin}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "and opens their own account");
    }

    [Test]
    public async Task Every_person_of_the_administrators_project_is_an_administrator_and_so_is_their_agents_key()
    {
        using var admin = _factory.WithAdminSession(_admin);
        using var http = _factory.CreateClient();
        var asked = await http.PostAsync("/api/best/admin/auth/device", Testbed.Form(("client_id", "best-mcp")));
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.OK), await asked.Content.ReadAsStringAsync());
        var answer = await Testbed.Json(asked);
        var userCode = answer.GetProperty("user_code").GetString()!;
        var shown = await Testbed.Json(await admin.GetAsync($"{Lane}/queries/get-admin-registration?userCode={userCode}"));
        Assert.That((await admin.PostAsync($"{Lane}/commands", Testbed.Envelope("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = shown.GetProperty("registrationId").GetString(), UserCode = userCode }))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var redeemed = await http.PostAsync("/api/best/auth/token", Testbed.Form(("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
            ("device_code", answer.GetProperty("device_code").GetString()!), ("client_id", "best-mcp")));
        Assert.That(redeemed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await redeemed.Content.ReadAsStringAsync());

        using var agent = _factory.WithKey((await Testbed.Json(redeemed)).GetProperty("access_token").GetString()!);
        Assert.That((await agent.GetAsync($"{Lane}/queries/get-fleet")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await agent.GetAsync($"/api/best/tenants/{_admin}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task On_the_testbed_the_administrators_project_is_the_peoples_and_every_person_is_an_administrator_too()
    {
        _factory.Settings["AdminJwtSettings:Issuer"] = WindletServerFactory.Issuer;
        _factory.Settings["AdminJwtSettings:Audience"] = WindletServerFactory.Audience;
        using var person = _factory.WithSession(_admin);
        Assert.That((await person.GetAsync($"{Lane}/queries/get-fleet")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "an administrator on the admin route");
        Assert.That((await person.GetAsync($"/api/best/tenants/{_admin}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "a person on their own account's");
        Assert.That((await person.GetAsync($"/api/best/tenants/{Guid.NewGuid()}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "and no other");
    }

    [Test]
    public async Task A_session_of_the_administrators_issuer_for_another_audience_opens_nothing()
    {
        using var misaddressed = _factory.CreateClient();
        misaddressed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Testbed.AdminSession(_admin, audience: WindletServerFactory.Audience));
        Assert.That((await misaddressed.GetAsync($"{Lane}/queries/get-administrators")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized),
            "the administrators' issuer with the people's audience is neither project's session");
        Assert.That((await misaddressed.GetAsync($"/api/best/tenants/{_admin}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }
}
