using System.Net;
using System.Net.Http.Headers;

namespace Windlet.Tests;

/// <summary>
/// Administrators signed in on a Hanko project of their own (<c>AdminJwtSettings</c>), apart from the people's: a session of it
/// opens the admin lane for a subject on <c>AdminSubjects</c> and nothing else, and a person's session never opens the admin lane.
/// </summary>
[TestFixture]
public class AdminProjectTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private const string AdminIssuer = "https://hanko-admin.test";
    private const string AdminAudience = "admin.windlet.test";
    private WindletServerFactory _factory = null!;
    private string _admin = null!;

    [SetUp]
    public void SetUp()
    {
        _admin = Guid.NewGuid().ToString();
        _factory = new WindletServerFactory();
        _factory.Settings["AdminSubjects"] = _admin;
        _factory.Settings["AdminJwtSettings:Issuer"] = AdminIssuer;
        _factory.Settings["AdminJwtSettings:Audience"] = AdminAudience;
        _factory.Settings["AdminJwtSettings:JwksEndpoint"] = "http://127.0.0.1:9/admin/.well-known/jwks.json";
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private HttpClient With(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string AdminSession(string subject, string audience = AdminAudience) => Testbed.Session(subject, issuer: AdminIssuer, audience: audience);

    [Test]
    public async Task An_administrators_session_from_their_own_project_opens_the_admin_lane_and_never_an_account()
    {
        using var admin = With(AdminSession(_admin));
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
    public async Task A_session_of_the_administrators_project_off_the_list_or_for_another_audience_opens_nothing()
    {
        using var stranger = With(AdminSession(Guid.NewGuid().ToString()));
        Assert.That((await stranger.GetAsync($"{Lane}/queries/get-administrators")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        using var misaddressed = With(AdminSession(_admin, WindletServerFactory.Audience));
        Assert.That((await misaddressed.GetAsync($"{Lane}/queries/get-administrators")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized),
            "the administrators' issuer with the people's audience is neither project's session");
        Assert.That((await misaddressed.GetAsync($"/api/best/tenants/{_admin}/commands")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }
}
