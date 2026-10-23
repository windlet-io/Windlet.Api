using Api.Baas.Auth;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Services;
using System.Net;
using System.Text.Json;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// A closed account takes no key and opens to none. Closing is for good - "a closed account must not keep spending" - so,
/// whatever the projection holds, no key check opens a closed account, the token endpoint mints none for one, and the
/// account page mints none. The Accounting component records no key after a close either.
/// </summary>
[TestFixture]
public class ClosedAccountTests
{
    private const string Tenant = "0b9d2f6e-7c1a-4e58-9a3b-5d4c3b2a1f00";
    private const string Key = "a-key-the-projection-still-holds";
    private const string Grant = "urn:ietf:params:oauth:grant-type:device_code";

    private BaasServerFactory _factory = null!;
    private HttpClient _http = null!;

    private UserProfile Profile => _factory.Reader.FakeUserProfile!;

    [SetUp]
    public void SetUp()
    {
        _factory = new BaasServerFactory(new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Hash = AuthConstants.Sha256Hex(Key) } });
        _http = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _factory.Dispose();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private Task<HttpResponseMessage> Get(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(AuthConstants.ApiKeyHeaderName, Key);
        return _http.SendAsync(request);
    }

    [Test]
    public void A_key_opens_an_account_only_while_it_is_the_current_key_of_an_open_account()
    {
        var hash = AuthConstants.Sha256Hex(Key);
        Assert.That(new UserProfile { Hash = hash }.OpensWith(hash), Is.True);
        Assert.That(new UserProfile { Hash = hash, ClosedAt = DateTime.UtcNow }.OpensWith(hash), Is.False, "closed: whatever the projection holds");
        Assert.That(new UserProfile { Hash = AuthConstants.Sha256Hex("another key") }.OpensWith(hash), Is.False, "replaced");
        Assert.That(new UserProfile().OpensWith(hash), Is.False, "no key at all");
    }

    [Test]
    public async Task A_closed_account_s_key_opens_neither_its_routes_nor_the_tenants_root()
    {
        // the same key, the account open: the control that makes the refusal mean something
        Assert.That((await Get($"/api/best/tenants/{Tenant}/queries/get-tenant-profile")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await Get("/api/best/tenants")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        Profile.ClosedAt = DateTime.UtcNow;   // closed, and the projection still holds the hash (a key recorded after the close)

        Assert.That((await Get($"/api/best/tenants/{Tenant}/queries/get-tenant-profile")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Get("/api/best/tenants")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task The_token_endpoint_mints_no_key_for_a_closed_account()
    {
        // an agent asks; the registration lands pending, as the projection would write it
        var before = InMemoryMessageSender.GetAllRequests().Count;
        var asked = _http.PostAsync("/api/best/auth/device", new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = "best-mcp" }));
        CloudEventRequest? sent = null;
        for (var i = 0; i < 100 && sent is null; i++)
        {
            await Task.Delay(50);
            sent = InMemoryMessageSender.GetAllRequests().Skip(before).LastOrDefault(m => m.Type == "RequestRegistration");
        }
        Assert.That(sent, Is.Not.Null);
        var registration = new RegistrationDto
        {
            Id = JsonDocument.Parse(sent!.Data!.ToString()!).RootElement.GetProperty("CorrelationId").GetString()!,
            Status = RegistrationStatus.Pending, UserCode = UserCode.Mint(), AgentLabel = "best-mcp",
            ExpiresAt = DateTime.UtcNow.AddMinutes(15), CreatedAt = DateTime.UtcNow
        };
        _factory.Reader.Registrations.Add(registration);
        var deviceCode = (await Json(await asked)).GetProperty("device_code").GetString()!;

        // the person approves it for their account - which is closed
        registration.Status = RegistrationStatus.Approved; registration.TenantId = Tenant; registration.ApprovedAt = DateTime.UtcNow;
        Profile.ClosedAt = DateTime.UtcNow;

        await Task.Delay(1100);   // the poll interval
        var claimsBefore = InMemoryMessageSender.GetAllRequests().Count;
        var answer = await _http.PostAsync("/api/best/auth/token",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = Grant, ["device_code"] = deviceCode, ["client_id"] = "best-mcp" }));

        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await answer.Content.ReadAsStringAsync());
        var body = await Json(answer);
        Assert.That(body.GetProperty("error").GetString(), Is.EqualTo("access_denied"), "RFC 8628's word for a refusal: the agent stops polling");
        Assert.That(body.GetProperty("error_description").GetString(), Does.Contain("closed"));
        Assert.That(body.TryGetProperty("access_token", out _), Is.False);
        Assert.That(InMemoryMessageSender.GetAllRequests().Skip(claimsBefore).Any(m => m.Type == "ClaimRegistration"), Is.False, "no key was minted, so none is claimed");
    }

    [Test]
    public async Task The_account_page_mints_no_key_for_a_closed_account()
    {
        var reader = new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", ClosedAt = DateTime.UtcNow } };
        var commands = new RecordingCommands();
        var page = new Api.Controllers.SynionController(reader, commands, null!, null!, new AppSettings(), new Services.CompositionExpectations(), null!, NullLogger<Api.Controllers.SynionController>.Instance);

        var refused = await page.GenerateApiKey(Tenant);

        Assert.That(refused, Is.TypeOf<ConflictObjectResult>());
        Assert.That(JsonSerializer.Serialize(((ConflictObjectResult)refused).Value), Does.Contain("closed"));
        Assert.That(commands.Sent, Is.Empty, "no key was minted, so none is recorded");

        // the control: the same page mints for an open account
        reader.FakeUserProfile.ClosedAt = null;
        Assert.That(await page.GenerateApiKey(Tenant), Is.TypeOf<ContentResult>());
        Assert.That(commands.Sent.Select(c => c.Type), Is.EqualTo(new[] { "GenerateApiKey" }));
    }

    private sealed class RecordingCommands : ICloudEventsHandler
    {
        public List<CloudEventRequest> Sent { get; } = [];
        public Task<string> Process(CloudEventRequest request, bool validate = true, CommandSender? sender = null)
        {
            Sent.Add(request);
            return Task.FromResult(string.Empty);
        }
    }
}
