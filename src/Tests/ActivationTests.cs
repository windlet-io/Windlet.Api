using System.Net;
using System.Text;
using System.Text.Json;
using Contracts.Model;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// Wrong activation codes are throttled per signed-in person (2026-10-07, Synion.Docs#23). A code names someone else's pending
/// registration, so five wrong ones in fifteen minutes and the person's lookups and decisions wait. The code is never logged, and the
/// registration decisions are never sent on BEST, whatever the allow-list says.
/// </summary>
[TestFixture]
public class ActivationTests
{
    private const string Tenant = "6f2a1c4e-1111-4bbb-9ccc-0000000000c1";
    private const string Key = "sk-test-activation-key";
    private const string RegistrationId = "dddddddd-0000-4000-8000-0000000000d1";
    private const string Code = "CDFGHJKM";
    private static readonly string[] WrongOnes = ["CDFGHJKN", "CDFGHJKP", "nope", "CDFGHJKQ", "CDFGHJKR"];

    private static FakeDataReader Reader() => new()
    {
        FakeUserProfile = new UserProfile { Id = Tenant, LicenseName = "Beta", Email = "a@example.com", Hash = Api.Auth.AuthConstants.Sha256Hex(Key) },
        Registrations = [new RegistrationDto { Id = RegistrationId, UserCode = Code, Status = RegistrationStatus.Pending, AgentLabel = "An agent", ExpiresAt = DateTime.UtcNow.AddMinutes(15) }]
    };

    private static StringContent Command(string schema, string source, object data) => new(JsonSerializer.Serialize(new
    {
        specversion = "1.0", id = Guid.NewGuid().ToString(), source, type = string.Concat(schema.Split('-').Select(w => char.ToUpperInvariant(w[0]) + w[1..])),
        datacontenttype = "application/json", dataschema = $"{schema}/1.0", data
    }), Encoding.UTF8, "application/json");

    [Test]
    public async Task Five_wrong_codes_and_the_persons_next_lookup_waits_even_with_the_right_code()
    {
        using var factory = new ApiServerFactory(Reader());
        using var http = factory.CreateClient();
        Task<HttpResponseMessage> Lookup(string code)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/api/synion/tenants/{Tenant}/registrations/{code}");
            request.Headers.Add(Api.Auth.AuthConstants.ApiKeyHeaderName, Key);
            return http.SendAsync(request);
        }

        Assert.That((await Lookup(Code)).StatusCode, Is.EqualTo(HttpStatusCode.OK), "the right code resolves");
        foreach (var wrong in WrongOnes)
            Assert.That((await Lookup(wrong)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), wrong);

        var refused = await Lookup(Code);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "five wrong codes: the right one waits too");
        Assert.That(refused.Headers.RetryAfter?.Delta, Is.GreaterThan(TimeSpan.Zero), "and says when to try again");
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("Too many wrong codes"));
    }

    [Test]
    public async Task A_decision_whose_code_is_not_the_registrations_is_refused_and_counted()
    {
        using var factory = new AnyCallerFactory(Reader());
        using var http = factory.CreateClient();
        Task<HttpResponseMessage> Approve(string registration, string code) =>
            http.PostAsync("/api/synion", Command("approve-registration", "accounting", new { CorrelationId = registration, TenantId = Tenant, UserCode = code }));

        Assert.That((await Approve("dddddddd-0000-4000-8000-0000000000d2", Code)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "the code names another registration");
        Assert.That((await Approve(RegistrationId, WrongOnes[0])).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "a wrong code");
        var right = await Approve(RegistrationId, Code);
        Assert.That((int)right.StatusCode, Is.EqualTo(202), await right.Content.ReadAsStringAsync());

        var otherCase = await http.PostAsync("/api/synion", Command("Approve-Registration", "accounting", new { CorrelationId = RegistrationId, TenantId = Tenant, UserCode = WrongOnes[1] }));
        Assert.That(otherCase.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "the schema's name in other letters is the same decision, checked the same way");

        foreach (var wrong in WrongOnes[2..4]) await Approve(RegistrationId, wrong);
        Assert.That((await Approve(RegistrationId, Code)).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "five wrong decisions: the person waits");
    }

    [Test]
    public void A_wrong_code_stops_counting_a_window_after_it_was_made()
    {
        using var codes = new Services.WrongCodes(TimeSpan.FromSeconds(2));
        for (var i = 0; i < Services.WrongCodes.Limit; i++) codes.Miss(Tenant);
        Assert.That(codes.Wait(Tenant), Is.Not.Null, "five wrong codes: the person waits");
        Assert.That(codes.Wait("someone-else"), Is.Null, "counted per person");
        Assert.That(SpinWait.SpinUntil(() => codes.Wait(Tenant) is null, TimeSpan.FromSeconds(6)), Is.True, "and the window moves on without anyone asking");
    }

    [Test]
    public void The_request_log_never_holds_an_activation_code()
    {
        Assert.That(Api.Middleware.RequestLoggingMiddleware.Logged(new PathString($"/api/synion/tenants/{Tenant}/registrations/CDFG-HJKM")),
            Is.EqualTo($"/api/synion/tenants/{Tenant}/registrations/…"));
        Assert.That(Api.Middleware.RequestLoggingMiddleware.Logged(new PathString($"/api/synion/tenants/{Tenant}/projects")), Is.EqualTo($"/api/synion/tenants/{Tenant}/projects"));
    }

    [Test]
    public void No_list_puts_a_registration_decision_on_best()
    {
        var policy = new BestToolPolicy { Commands = ["approve-registration", "deny-registration", "claim-registration", "request-registration"] };
        Assert.That(BestToolPolicy.NeverOnBest.Where(policy.IsAllowed), Is.Empty);
        Assert.That(policy.IsAllowed("request-registration"), Is.True, "the agent's own request stays where it is");
    }

    [Test]
    public async Task On_best_the_registration_decisions_are_refused_even_when_listed_and_while_the_list_only_logs()
    {
        using var factory = new BaasServerFactory(Reader()).WithWebHostBuilder(b =>
        {
            b.UseSetting("BestToolPolicy:Mode", "LogOnly");
            b.UseSetting("BestToolPolicy:Commands:0", "approve-registration");
            b.UseSetting("BestToolPolicy:Commands:1", "deny-registration");
            b.UseSetting("BestToolPolicy:Commands:2", "claim-registration");
        });
        using var http = factory.CreateClient();
        foreach (var schema in BestToolPolicy.NeverOnBest)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/best/tenants/{Tenant}/commands")
            {
                Content = Command(schema, "urn:agent:test", new { CorrelationId = RegistrationId, TenantId = Tenant, UserCode = Code })
            };
            request.Headers.Add(Api.Baas.Auth.AuthConstants.ApiKeyHeaderName, Key);
            var r = await http.SendAsync(request);
            // A platform command reads to a tenant key as no command at all (Sudio.Docs#119): refused either way.
            Assert.That(r.StatusCode, Is.AnyOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound), schema);
            Assert.That(await r.Content.ReadAsStringAsync(), Does.Contain("OPERATION_NOT_ALLOWED").Or.Contain("SCHEMA_NOT_FOUND"), schema);
        }

        var catalogue = new HttpRequestMessage(HttpMethod.Get, $"/api/best/tenants/{Tenant}/commands");
        catalogue.Headers.Add(Api.Baas.Auth.AuthConstants.ApiKeyHeaderName, Key);
        var listed = await (await http.SendAsync(catalogue)).Content.ReadAsStringAsync();
        Assert.That(listed, Does.Contain("set-feature-setting"), "the catalogue is listed while the list only logs");
        foreach (var schema in BestToolPolicy.NeverOnBest)
            Assert.That(listed, Does.Not.Contain($"\"{schema}\""), $"and {schema} is not in it");
    }

    private sealed class AnyCallerFactory(FakeDataReader reader) : ApiServerFactory(reader)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseEnvironment("Development");
        }
    }
}
