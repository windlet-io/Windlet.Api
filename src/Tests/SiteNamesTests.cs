using System.Net;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The site answers on two names (2026-10-15, Synion.Docs#107): sudio.io, the name the product gives out, beside synion.io,
/// which keeps working. A browser on either name may call the Api host; any other origin is not answered as one of ours.
/// </summary>
[TestFixture]
public class SiteNamesTests
{
    private static async Task<HttpResponseMessage> Preflight(ApiServerFactory factory, string origin)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/synion");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        return await client.SendAsync(request);
    }

    [TestCase("https://sudio.io")]
    [TestCase("https://synion.io")]
    public async Task A_page_on_either_name_may_call_the_api(string origin)
    {
        using var factory = new ApiServerFactory(new FakeDataReader());
        var response = await Preflight(factory, origin);
        Assert.That(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowed) ? allowed.Single() : null, Is.EqualTo(origin));
        Assert.That(response.Headers.Contains("Access-Control-Allow-Credentials"), Is.True, "the page calls with the person's session");
    }

    [Test]
    public async Task Another_origin_is_not_allowed()
    {
        using var factory = new ApiServerFactory(new FakeDataReader());
        var response = await Preflight(factory, "https://sudio.example");
        Assert.That(response.Headers.Contains("Access-Control-Allow-Origin"), Is.False);
    }
}
