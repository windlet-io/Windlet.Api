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

    /// <summary>
    /// An administrator's agent key, through the admin device flow to its end: the agent asks, the administrator approves in
    /// person with their session, the agent collects its key.
    /// </summary>
    public static async Task<string> AdminKeyFor(WindletServerFactory factory, string admin, string label = "Claude on the admin's laptop", string? email = null)
    {
        const string lane = "/api/best/tenants/platform-001";
        using var http = factory.CreateClient();
        var asked = await http.PostAsync("/api/best/admin/auth/device", Form(("client_id", "best-mcp"), ("agent_label", label)));
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.OK), await asked.Content.ReadAsStringAsync());
        var answer = await Json(asked);
        var deviceCode = answer.GetProperty("device_code").GetString()!;
        var userCode = answer.GetProperty("user_code").GetString()!;

        using var session = factory.WithAdminSession(admin, email: email);
        var shown = await Json(await session.GetAsync($"{lane}/queries/get-admin-registration?userCode={userCode}"));
        var approved = await session.PostAsync($"{lane}/commands", Envelope("approve-admin-registration", "ApproveAdminRegistration",
            new { CorrelationId = shown.GetProperty("registrationId").GetString(), UserCode = userCode }));
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.Created), await approved.Content.ReadAsStringAsync());

        var redeemed = await http.PostAsync("/api/best/auth/token", Form(("grant_type", "urn:ietf:params:oauth:grant-type:device_code"), ("device_code", deviceCode), ("client_id", "best-mcp")));
        Assert.That(redeemed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await redeemed.Content.ReadAsStringAsync());
        return (await Json(redeemed)).GetProperty("access_token").GetString()!;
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
