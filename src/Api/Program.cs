using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Windlet.Api.Auth;
using Windlet.Api.Controllers;
using Windlet.Api.Filters;
using Windlet.Api.Middleware;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

namespace Windlet.Api;

public class Program
{
    /// <summary>The values appsettings.Development.json ships: a dev host's own, refused as credentials anywhere else.</summary>
    public static readonly HashSet<string> DevelopmentPlaceholders = new(["dev-only-platform-key-windlet", "dev-only-best-token-signing-secret"], StringComparer.Ordinal);

    public static void Main(string[] args)
    {
        Console.Title = "Windlet Api";
        var builder = WebApplication.CreateBuilder(args);

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
        });

        var settings = builder.Configuration.Get<AppSettings>() ?? new AppSettings();
        settings.PlatformTenantId = builder.Configuration["PLATFORM_TENANT_ID"] ?? settings.PlatformTenantId;
        // The Development placeholders open the platform's lane and mint read tokens: on any other host they are no credential.
        if (!builder.Environment.IsDevelopment())
        {
            if (DevelopmentPlaceholders.Contains(settings.PlatformApiKey)) settings.PlatformApiKey = string.Empty;
            if (DevelopmentPlaceholders.Contains(settings.BestAuth.TokenSigningSecret)) settings.BestAuth.TokenSigningSecret = string.Empty;
        }
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(settings.RateLimit);

        // The schema catalogue, the validator and the one ingestion path.
        builder.Services.AddSingleton<IIdGenerator, IdGenerator>();
        builder.Services.AddSingleton<IResourceLocator, FileLocator>();
        builder.Services.AddSingleton<ISchemaProvider>(sp => new SchemaProvider(sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<IResourceLocator>()));
        builder.Services.AddSingleton<IBestEnvelopeNormalizer, BestEnvelopeNormalizer>();
        builder.Services.AddSingleton<IResourceElements, ResourceElements>();
        builder.Services.AddSingleton<IPayloadValidator, AltPayloadValidator>();
        builder.Services.AddSingleton<ICloudEventsHandler, CloudEventsHandler>();

        // The accounts, their keys and the registrations are Windlet.Accounting's, the orders and the nodes Windlet.Market's: their
        // commands go to their queues on RabbitMQ, and they are read where Windlet.Synchroniser folds their facts, in Elasticsearch;
        // the accounts' events are read off the Synchroniser's change stream. Behind seams, so the tests run on fakes.
        builder.Services.AddSingleton<ICommandBus, Windlet.Bus.RabbitMq.RabbitMqCommandBus>();
        builder.Services.AddSingleton<IAccountStore, Windlet.DataReader.Elastic.ElasticAccountStore>();
        builder.Services.AddSingleton<IMarketStore, Windlet.DataReader.Elastic.ElasticMarketStore>();
        builder.Services.AddSingleton<IEventFeed, Windlet.Bus.RabbitMq.StreamEventFeed>();
        // A node's readings are telemetry: published to the readings exchange for Windlet.Telemetry, never to a queue.
        builder.Services.AddSingleton<IReadingsBus, Windlet.Bus.RabbitMq.RabbitMqReadingsBus>();
        builder.Services.AddSingleton<ILogsBus, Windlet.Bus.RabbitMq.RabbitMqLogsBus>();
        builder.Services.AddSingleton<ITelemetryReader, Windlet.DataReader.Elastic.ElasticTelemetryReader>();
        // The edge's pulse on the same exchange, so a reader of it tells an edge outage from a node gone silent.
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddHostedService<EdgePulse>();
        builder.Services.AddSingleton(_ => Menu.Load(Path.IsPathRooted(settings.MenuPath) ? settings.MenuPath : Path.Combine(AppContext.BaseDirectory, settings.MenuPath)));
        builder.Services.AddSingleton<IDataReader, PlatformReader>();
        builder.Services.AddSingleton<CommandAnswers>();
        builder.Services.AddSingleton<AccountingCommands>();
        builder.Services.AddSingleton<MarketCommands>();
        builder.Services.AddSingleton<IMessageSenderFactory, PlatformRouter>();

        // The query catalogue. Adding a query = one RegisterWith line here.
        builder.Services.AddSingleton<IQueryEndpoint>(sp =>
        {
            var endpoint = new QueryEndpoint();
            var menu = sp.GetRequiredService<Menu>();
            var market = sp.GetRequiredService<IMarketStore>();
            MenuQueries.RegisterWith(endpoint, menu, market, settings);
            AccountQueries.RegisterWith(endpoint, market, menu, sp.GetRequiredService<IDataReader>(), settings);
            RegistrationQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<WrongCodes>(), settings);
            MarketBoardQueries.RegisterWith(endpoint, market);
            JobQueries.RegisterWith(endpoint, market, sp.GetRequiredService<ITelemetryReader>(), settings);
            return endpoint;
        });

        // Agent registration (RFC 8628): the device codes this host signs, and the poll pacing.
        builder.Services.AddSingleton<DeviceAuthorizations>();
        builder.Services.AddSingleton<DeviceCodeTracker>();
        builder.Services.AddSingleton(_ => new WrongCodes());
        builder.Services.AddSingleton<EventStreams>();
        builder.Services.AddHttpClient();
        builder.Services.AddHttpClient(HankoPeople.ClientName, client => client.Timeout = TimeSpan.FromSeconds(5));
        builder.Services.AddSingleton<IHankoPeople, HankoPeople>();

        builder.Services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = ApiKeyAuthenticationHandler.SchemeName;
            options.DefaultChallengeScheme = ApiKeyAuthenticationHandler.SchemeName;
        })
        .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null)
        .AddScheme<AuthenticationSchemeOptions, PlatformApiKeyAuthenticationHandler>(PlatformApiKeyAuthenticationHandler.SchemeName, null)
        .AddScheme<AuthenticationSchemeOptions, BestTokenAuthenticationHandler>(BestTokenAuthenticationHandler.SchemeName, null)
        // The signed-in person's own session (Hanko): the account's surface, with what only a person may do.
        .AddSession(builder.Configuration.GetSection("JwtSettings").Get<JwtSettings>() ?? new JwtSettings());

        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, KeyStoreUnavailableResultHandler>();
        builder.Services.AddHealthChecks();

        builder.Services.AddRateLimiter(options =>
        {
            var rl = settings.RateLimit;

            // Global: sliding window per CALLER (a node by its own key, else the account when the request proves one, else the address); the platform credential its own bucket.
            // A node talks every few seconds (readings every 5, logs every 2 while a job writes, its facts), so each node counts apart from its
            // siblings and from its account's people and agents, and all of an account's nodes together count again, so more nodes never mean an
            // unbounded account. The node's own bucket is asked first: a node refused there spends nothing of its account's.
            static string? NodeBucket(ClaimsPrincipal user) =>
                user.HasClaim("AuthType", AuthTypes.NodeKey) && user.FindFirst("NodeId")?.Value is { Length: > 0 } node ? $"node:{node}" : null;

            var perCaller = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            {
                if (ctx.User.HasClaim("AuthType", AuthTypes.PlatformApiKey))
                    return RateLimitPartition.GetSlidingWindowLimiter("platform",
                        _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PlatformGlobalPermitLimit, Window = TimeSpan.FromSeconds(rl.GlobalWindowSeconds), SegmentsPerWindow = 6 });
                if (NodeBucket(ctx.User) is { } node)
                    return RateLimitPartition.GetSlidingWindowLimiter(node,
                        _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.NodePermitLimit, Window = TimeSpan.FromSeconds(rl.GlobalWindowSeconds), SegmentsPerWindow = 6 });
                var account = ctx.User.FindFirst("TenantId")?.Value;
                return RateLimitPartition.GetSlidingWindowLimiter(account is { Length: > 0 } ? $"tenant:{account}" : ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.GlobalPermitLimit, Window = TimeSpan.FromSeconds(rl.GlobalWindowSeconds), SegmentsPerWindow = 6 });
            });
            var accountNodes = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                NodeBucket(ctx.User) is not null && ctx.User.FindFirst("TenantId")?.Value is { Length: > 0 } account
                    ? RateLimitPartition.GetSlidingWindowLimiter($"nodes:{account}",
                        _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.AccountNodesPermitLimit, Window = TimeSpan.FromSeconds(rl.GlobalWindowSeconds), SegmentsPerWindow = 6 })
                    : RateLimitPartition.GetNoLimiter("not-a-node"));
            options.GlobalLimiter = PartitionedRateLimiter.CreateChained(perCaller, accountNodes);

            // Writes per account; a node's are counted by its own buckets above, every request of it a write or a read of its stream.
            options.AddPolicy("write", httpContext =>
            {
                var user = httpContext.User;
                if (NodeBucket(user) is not null) return RateLimitPartition.GetNoLimiter("node");
                if (user.HasClaim("AuthType", AuthTypes.PlatformApiKey))
                    return RateLimitPartition.GetSlidingWindowLimiter("platform",
                        _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PlatformWritePermitLimit, Window = TimeSpan.FromSeconds(rl.WriteWindowSeconds), SegmentsPerWindow = 6 });
                var tenant = user.FindFirst("TenantId")?.Value;
                var key = !string.IsNullOrWhiteSpace(tenant) ? $"tenant:{tenant}" : $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
                return RateLimitPartition.GetSlidingWindowLimiter(key,
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.WritePermitLimit, Window = TimeSpan.FromSeconds(rl.WriteWindowSeconds), SegmentsPerWindow = 6 });
            });

            // The anonymous surface: per address, the strictest buckets on the host.
            options.AddPolicy("public-write", httpContext =>
                RateLimitPartition.GetSlidingWindowLimiter($"public-write:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PublicWritePermitLimit, Window = TimeSpan.FromSeconds(rl.PublicWriteWindowSeconds), SegmentsPerWindow = 6 }));
            options.AddPolicy("public-read", httpContext =>
                RateLimitPartition.GetSlidingWindowLimiter($"public-read:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PublicReadPermitLimit, Window = TimeSpan.FromSeconds(rl.PublicReadWindowSeconds), SegmentsPerWindow = 6 }));

            // A sliding window's refusal carries no RetryAfter: a permit comes back each segment (a sixth of the window), so that is the wait
            // told, the endpoint's policy's when it has one (the longer), never the whole window, which would keep a node silent past being marked lost.
            options.OnRejected = async (ctx, ct) =>
            {
                var window = ctx.HttpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName switch
                {
                    "write" => Math.Max(rl.WriteWindowSeconds, rl.GlobalWindowSeconds),
                    "public-write" => Math.Max(rl.PublicWriteWindowSeconds, rl.GlobalWindowSeconds),
                    "public-read" => Math.Max(rl.PublicReadWindowSeconds, rl.GlobalWindowSeconds),
                    _ => rl.GlobalWindowSeconds
                };
                ctx.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                ctx.HttpContext.Response.Headers.RetryAfter = ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                    ? ((int)retryAfter.TotalSeconds + 1).ToString()
                    : ((window + 5) / 6).ToString();
                await ctx.HttpContext.Response.WriteAsJsonAsync(BestError.From("RATE_LIMITED", "Too many requests. Please slow down."), ct);
            };
        });

        builder.Services.AddControllers(options =>
        {
            options.Filters.Add<TenantAuthorizationFilter>();
            options.Filters.Add<PersonsDoor>();
            options.Filters.Add<BestExceptionFilter>();
        });
        builder.Services.AddOpenApi();
        builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

        // TLS terminates at the ingress: honour X-Forwarded-Proto so the manifest advertises https:// endpoints, and X-Forwarded-For so per-IP limits see the real client.
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedFor;
            options.KnownNetworks.Clear();
            options.KnownProxies.Clear();
        });

        var app = builder.Build();

        if (app.Environment.IsDevelopment())
            app.MapOpenApi();

        app.UseForwardedHeaders();
        app.UseMiddleware<ExceptionHandlingMiddleware>();
        app.UseCors();
        app.UseMiddleware<RequestLoggingMiddleware>();
        app.UseRouting();
        // Before authentication: it counts the 401s the schemes answer, which end the pipeline before anything after authorization runs.
        app.UseMiddleware<AuthFailThrottleMiddleware>();
        app.UseAuthentication();
        // UseAuthentication runs only the DEFAULT scheme (the account key). Try the others explicitly so the rate limiter's partitions see their claims.
        app.Use(async (context, next) =>
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                if (await context.AuthenticateAsync(PlatformApiKeyAuthenticationHandler.SchemeName) is { Succeeded: true } platform)
                    context.User = platform.Principal;
                else if (await context.AuthenticateAsync(SessionAuthentication.SchemeName) is { Succeeded: true } session)
                    context.User = session.Principal;
                else if (await context.AuthenticateAsync(BestTokenAuthenticationHandler.SchemeName) is { Succeeded: true } token)
                    context.User = token.Principal;
            }
            await next();
        });
        app.UseRateLimiter();
        app.UseAuthorization();
        app.MapControllers();
        app.MapHealthChecks("/healthz");
        app.Run();
    }
}
