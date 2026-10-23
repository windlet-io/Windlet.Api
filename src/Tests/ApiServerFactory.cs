using Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Services;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The user-facing Api host under test (2026-09-15): the real pipeline — the JWT / API-key policy scheme, the guest
/// scheme, the tenant filter, the rate limiter, SynionController and SharedController — with the store and the queue
/// replaced. Runs as environment "Test", NOT "Development": the dev host bypasses authorization wholesale, and a guest
/// surface proven against it would prove nothing.
/// </summary>
public class ApiServerFactory(FakeDataReader reader, string sharingSecret = ApiServerFactory.Secret) : WebApplicationFactory<Api.Program>
{
    public const string Secret = "test-share-token-signing-secret";
    public const string SiteUrl = "https://synion.test";

    public FakeDataReader Reader { get; } = reader;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Test");
        builder.UseSetting("Schema:PathRoot", RealSchemaProvider.SchemasDir());
        builder.UseSetting("SiteUrl", SiteUrl);
        builder.UseSetting("Sharing:TokenSigningSecret", sharingSecret);
        builder.UseSetting("JwtSettings:Issuer", "https://hanko.test");
        builder.UseSetting("JwtSettings:Audience", "synion.test");
        builder.UseSetting("JwtSettings:JwksEndpoint", "http://127.0.0.1:9/.well-known/jwks.json");
        // The routing table the host binds at startup; the sender is replaced below, so nothing is ever sent.
        builder.UseSetting("Finbuckle:MultiTenant:Stores:ConfigurationStore:Defaults:MessageBusLink", "amqp://guest:guest@localhost:5672/");
        builder.UseSetting("Finbuckle:MultiTenant:Stores:ConfigurationStore:Defaults:QueueNamePrefix", "sbq-");
        builder.UseSetting("Finbuckle:MultiTenant:Stores:ConfigurationStore:Tenants:0:Identifier", "accounting");
        builder.UseSetting("Finbuckle:MultiTenant:Stores:ConfigurationStore:Tenants:0:QueueName", "sbq-synion-accounting");
        builder.ConfigureServices(services =>
        {
            Replace<IMessageSenderFactory>(services, _ => new FakeMessageSenderFactory(new InMemoryMessageSender(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<InMemoryMessageSender>.Instance)));
            Replace<IDataReader>(services, _ => Reader);
        });
    }

    private static void Replace<T>(IServiceCollection services, Func<IServiceProvider, T> factory) where T : class
    {
        var existing = services.Where(d => d.ServiceType == typeof(T)).ToList();
        foreach (var d in existing) services.Remove(d);
        services.AddSingleton<T>(factory);
    }
}
