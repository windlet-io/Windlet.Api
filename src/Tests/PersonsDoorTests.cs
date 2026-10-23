using System.Net;
using System.Text;
using System.Text.Json;
using Contracts.Model;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Hosting;
using Services;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The person's door takes what a tenant may send (2026-10-06, Synion.Docs#73). <c>POST api/synion</c> on the Api host had no
/// scope gate: a signed-in person could send any command of the catalogue there for their own account, platform ones included
/// (completing a render with any file, a reply posted as support, keys and registrations). Now it takes the tenant-scope commands
/// and the one account command the UI's own server sends for the person, and refuses the rest as the BEST door does.
/// </summary>
[TestFixture]
public class PersonsDoorTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-000000000001";
    private const string Key = "a-tenant-key-of-the-test";

    private static List<SchemaInfo> Catalogue() => new RealSchemaProvider().GetAvailableSchemas().ToList();

    private static StringContent Command(string schema, string source, object data) => new(JsonSerializer.Serialize(new
    {
        specversion = "1.0", id = Guid.NewGuid().ToString(), source, type = string.Concat(schema.Split('-').Select(w => char.ToUpperInvariant(w[0]) + w[1..])),
        datacontenttype = "application/json", dataschema = $"{schema}/1.0", data
    }), Encoding.UTF8, "application/json");

    [Test]
    public void Every_platform_and_public_command_is_refused_and_every_tenant_command_passes()
    {
        var catalogue = Catalogue();
        var platform = catalogue.Where(s => s.IsPlatformOnly && !PersonsDoor.AccountCommands.Contains(s.Name)).ToList();
        Assert.That(platform.Select(s => s.Name), Is.SupersetOf(new[] { "complete-render", "fail-render", "make-poster", "purge-asset", "post-support-reply", "generate-api-key", "connect-youtube", "claim-registration", "check-storyboard-design", "abandon-storyboard-design" }),
            "the platform commands the door let through before");
        foreach (var s in platform)
            Assert.That(PersonsDoor.Refusal(s.Name, catalogue), Does.StartWith("OPERATION_NOT_ALLOWED").And.Contain(s.Name), s.Name);
        foreach (var s in catalogue.Where(s => s.IsPublic))
            Assert.That(PersonsDoor.Refusal(s.Name, catalogue), Does.Contain("public onboarding surface"), s.Name);
        foreach (var s in catalogue.Where(s => s.IsTenantScoped))
            Assert.That(PersonsDoor.Refusal(s.Name, catalogue), Is.Null, s.Name);
        Assert.That(PersonsDoor.Refusal("no-such-command", catalogue), Does.StartWith("OPERATION_NOT_ALLOWED"), "a command the catalogue does not hold fails closed");
        Assert.That(PersonsDoor.Refusal(null, catalogue), Does.StartWith("OPERATION_NOT_ALLOWED"), "and so does one without a dataschema");
    }

    [Test]
    public void Every_command_the_account_pages_send_still_passes()
    {
        // What Synion.Ui's server routes send through this door for a signed-in person (their dataschemas, 2026-10-06).
        var catalogue = Catalogue();
        foreach (var name in new[] { "clear-feature-setting", "clear-model-provider-key", "disconnect-youtube", "onboard-individual", "publish-to-youtube",
                     "revoke-share", "set-feature-setting", "set-model-provider-key", "set-youtube-defaults", "share-production", "share-project",
                     "share-storyboard", "send-share", "submit-feedback", "transcribe-asset", "approve-registration", "deny-registration" })
            Assert.That(PersonsDoor.Refusal(name, catalogue), Is.Null, name);
        Assert.That(catalogue.Single(s => s.Name == "onboard-individual").IsPlatformOnly, Is.True, "the one platform command it keeps, for the person's own first visit");
    }

    [Test]
    public async Task The_door_refuses_a_platform_command_before_anything_is_queued_and_lets_a_tenant_command_through()
    {
        using var factory = new AnyCallerFactory(new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com" } });
        using var http = factory.CreateClient();
        var before = InMemoryMessageSender.GetAllRequests().Count;

        foreach (var (schema, source) in new[] { ("complete-render", "renderer"), ("post-support-reply", "accounting"), ("generate-api-key", "accounting") })
        {
            var refused = await http.PostAsync("/api/synion", Command(schema, source, new { TenantId = Tenant, CorrelationId = Guid.NewGuid().ToString() }));
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), schema);
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("OPERATION_NOT_ALLOWED").And.Contain(schema));
        }
        Assert.That(InMemoryMessageSender.GetAllRequests().Count, Is.EqualTo(before), "nothing was queued");

        // A tenant command passes the door: whatever the edge says next, it is not the door's refusal.
        var passed = await http.PostAsync("/api/synion", Command("set-feature-setting", "accounting", new { TenantId = Tenant, Feature = "storyboards", Name = "maxPanels", Value = 10 }));
        Assert.That(passed.StatusCode, Is.Not.EqualTo(HttpStatusCode.Forbidden), await passed.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task A_tenant_dataschema_cannot_carry_a_platform_commands_type_or_source_past_the_gate()
    {
        // Copilot's review of #52: the type picks the handler and, here, the caller's source picked the queue. A set-feature-setting
        // with AbandonStoryboardDesign's type and the generator's source passed the gate as a tenant command and ran as the other.
        using var factory = new AnyCallerFactory(new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com" } });
        using var http = factory.CreateClient();
        var body = new StringContent(JsonSerializer.Serialize(new
        {
            specversion = "1.0", id = Guid.NewGuid().ToString(), source = "generator", type = "AbandonStoryboardDesign", datacontenttype = "application/json",
            dataschema = "set-feature-setting/1.0", data = new { TenantId = Tenant, Feature = "storyboards", Name = "maxPanels", Value = 10 }
        }), Encoding.UTF8, "application/json");

        var r = await http.PostAsync("/api/synion", body);

        Assert.That((int)r.StatusCode, Is.EqualTo(202), await r.Content.ReadAsStringAsync());
        var queued = InMemoryMessageSender.GetAllRequests().Last(q => q.DataSchema?.ToString() == "set-feature-setting/1.0");
        Assert.That((queued.Type, queued.Source?.ToString()), Is.EqualTo(("SetFeatureSetting", "accounting")), "routed and handled as the schema whose scope was checked");
    }

    [Test]
    public async Task On_best_a_tenant_dataschema_cannot_carry_a_platform_commands_type()
    {
        // The BEST door overwrote the source from the schema but trusted the type, which picks the handler within a component:
        // set-feature-setting with PostSupportReply's type reached Accounting as a reply from support (Copilot's review of #52).
        using var factory = new BaasServerFactory(new FakeDataReader { FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Hash = Api.Baas.Auth.AuthConstants.Sha256Hex(Key) } });
        using var http = factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/best/tenants/{Tenant}/commands")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                specversion = "1.0", id = Guid.NewGuid().ToString(), source = "urn:agent:test", type = "PostSupportReply", datacontenttype = "application/json",
                dataschema = "set-feature-setting/1.0", data = new { TenantId = Tenant, Feature = "storyboards", Name = "maxPanels", Value = 10 }
            }), Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Api.Baas.Auth.AuthConstants.ApiKeyHeaderName, Key);

        var r = await http.SendAsync(request);

        Assert.That((int)r.StatusCode, Is.EqualTo(201), await r.Content.ReadAsStringAsync());
        var queued = InMemoryMessageSender.GetAllRequests().Last(q => q.DataSchema?.ToString() == "set-feature-setting/1.0");
        Assert.That(queued.Type, Is.EqualTo("SetFeatureSetting"), "the command handled is the one whose scope was checked");
    }

    /// <summary>The Api host as the testbed runs it, where any caller gets in: what refuses then is the door's own gate.</summary>
    private sealed class AnyCallerFactory(FakeDataReader reader) : ApiServerFactory(reader)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseEnvironment("Development");
        }
    }
}
