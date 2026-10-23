using System.Net;
using System.Text.Json;

namespace Windlet.Tests;

/// <summary>Ways to an account's credentials over the real surface: the person mints a key on their account page; a node is registered by the person.</summary>
public static partial class Testbed
{
    /// <summary>The account's agent key, minted by the person on their account page (generate-api-key with their session). Creates the account on the way.</summary>
    public static async Task<string> KeyFor(WindletServerFactory factory, string account, string label = "tests")
    {
        using var person = factory.WithSession(account);
        var response = await person.PostAsync($"/api/best/tenants/{account}/commands",
            Envelope("generate-api-key", "GenerateApiKey", new { TenantId = account, Label = label }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        return body.GetProperty("answer").GetProperty("access_token").GetString()!;
    }

    /// <summary>A node's key, minted by the person with register-node. Answers the key, the node's name and the whole answer.</summary>
    public static async Task<(string Key, string Node, JsonElement Answer)> NodeKeyFor(WindletServerFactory factory, string account, string node)
    {
        using var person = factory.WithSession(account);
        var response = await person.PostAsync($"/api/best/tenants/{account}/commands",
            Envelope("register-node", "RegisterNode", new { CorrelationId = Guid.NewGuid().ToString(), TenantId = account, Name = node }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), await response.Content.ReadAsStringAsync());
        var answer = (await Json(response)).GetProperty("answer");
        return (answer.GetProperty("access_token").GetString()!, answer.GetProperty("node").GetString()!, answer);
    }
}
