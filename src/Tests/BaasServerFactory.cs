using Contracts;
using Contracts.Model;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Services;
using Tests.Fakes;

namespace Tests;

/// <summary>
/// The BaaS host under test: the real pipeline (auth schemes, filters, rate limiter, BestController)
/// with the store and the queue replaced — a seeded <see cref="FakeDataReader"/> and an in-memory
/// sender — and the schema catalogue pointed at the real src/Api/Schemas files.
/// </summary>
public class BaasServerFactory(FakeDataReader reader) : WebApplicationFactory<Api.Baas.Program>
{
    public BaasServerFactory() : this(new FakeDataReader()) { }

    /// <summary>
    /// The secret this host ALREADY signs share links with in Development (appsettings), exposed so a test can mint a
    /// guest token it will accept. NOT overridden here: BestSurfaceTests asserts a minted link against this value.
    /// </summary>
    public const string SharingSecret = "dev-share-token-signing-secret-synion";

    public FakeDataReader Reader { get; } = reader;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // Never the testbed's hub: a test that needs presence gives its own (Synion.Docs#99).
        builder.UseSetting("SynchroniserUrl", "");
        builder.UseSetting("Schema:PathRoot", RealSchemaProvider.SchemasDir());
        // Onboarding tests exercise RFC 8628 pacing; a 1s interval keeps them fast without changing the rule.
        builder.UseSetting("Onboarding:PollIntervalSeconds", "1");
        // A render that would repeat the newest one waits for a change that may be landing (2026-09-25); a tenth of a second here.
        builder.UseSetting("Rendering:SettleMs", "100");
        builder.UseSetting("Rendering:SettlePollMs", "20");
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
