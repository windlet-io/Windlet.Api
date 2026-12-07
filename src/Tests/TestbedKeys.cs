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

    /// <summary>The card an own node brings up unless a test names another: what run-job's Model orders by (Windlet.Ui#234).</summary>
    public const string OwnModel = "NVIDIA A100 80GB PCIe";

    /// <summary>An own node and the model an order by it names: its key, its name and the card's model.</summary>
    public sealed record OwnCard(string Key, string Node, string Model);

    /// <summary>
    /// A node registered on the account with one card, its readings reported and, unless <paramref name="up"/> is false, up (Windlet.Ui#234, the private
    /// fleet): what an order of the account names by Model. By default its free disk and host memory hold market.own_disk_bytes and
    /// market.own_job_memory_bytes many times over; a test names what it varies, the node's image bound and what it offers its jobs among them.
    /// </summary>
    public static async Task<OwnCard> OwnCardFor(WindletServerFactory factory, string account, string name = "own-node", string model = OwnModel,
        long memoryBytes = 80L * 1024 * 1024 * 1024, long? freeDiskBytes = 400L * 1024 * 1024 * 1024, long? hostMemoryBytes = 200L * 1024 * 1024 * 1024,
        long? imageBoundBytes = null, long? imageRoomBytes = null, bool? network = null, bool? port = null, bool? land = null, bool up = true, string deviceId = "GPU-own-0")
    {
        var (key, node, _) = await NodeKeyFor(factory, account, name);
        using var client = factory.WithKey(key);
        var card = new
        {
            id = deviceId, vendor = "nvidia", name = model, memory = new { total_bytes = memoryBytes, free_bytes = memoryBytes },
            compute = new[] { new { api = "cuda", version = "13.0" } }, availability = new { state = "free" }
        };
        var sent = await client.PostAsync($"/api/best/tenants/{account}/commands", Envelope("report-readings", "ReportReadings", new
        {
            TenantId = account, Node = node, Driver = "580.95", Contract = 2, Devices = new[] { card }, HostMemoryBytes = hostMemoryBytes, FreeDiskBytes = freeDiskBytes,
            ImageBoundBytes = imageBoundBytes, ImageRoomBytes = imageRoomBytes ?? imageBoundBytes, JobNetwork = network, JobPort = port, JobLand = land
        }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        if (up) factory.Market.Up(account, node);
        return new OwnCard(key, node, model);
    }
}
