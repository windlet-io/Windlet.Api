using System.ClientModel;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenAI.Responses;
using Windlet.Api.Auth;
using Windlet.Api.Controllers;
using Windlet.Api.Filters;
using Windlet.Api.Middleware;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services;
using Windlet.Services.Console;
using Windlet.Services.Platform;
using Windlet.Services.Queries;

namespace Windlet.Api;

public class Program
{
    /// <summary>The values appsettings.Development.json ships: a dev host's own, refused as credentials anywhere else.</summary>
    public static readonly HashSet<string> DevelopmentPlaceholders = new(["dev-only-platform-key-windlet", "dev-only-best-token-signing-secret", "dev-only-storage-access-key", "dev-only-storage-secret-key"], StringComparer.Ordinal);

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
        builder.Logging.AddShippedLogs();

        var settings = builder.Configuration.Get<AppSettings>() ?? new AppSettings();
        settings.PlatformTenantId = builder.Configuration["PLATFORM_TENANT_ID"] ?? settings.PlatformTenantId;
        // The Development placeholders open the platform's lane and mint read tokens: on any other host they are no credential.
        if (!builder.Environment.IsDevelopment())
        {
            if (DevelopmentPlaceholders.Contains(settings.PlatformApiKey)) settings.PlatformApiKey = string.Empty;
            if (DevelopmentPlaceholders.Contains(settings.BestAuth.TokenSigningSecret)) settings.BestAuth.TokenSigningSecret = string.Empty;
            if (DevelopmentPlaceholders.Contains(settings.Storage.AccessKey)) settings.Storage.AccessKey = string.Empty;
            if (DevelopmentPlaceholders.Contains(settings.Storage.SecretKey)) settings.Storage.SecretKey = string.Empty;
        }
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(settings.RateLimit);
        // The payments: only with the provider's key, and never without what verifies its webhook. Without it the surface offers none of them.
        if (settings.Payments.Refusal(builder.Environment.IsDevelopment()) is { } wrongPayments) throw new InvalidOperationException(wrongPayments);
        if (settings.Payments.Enabled)
            builder.Services.AddSingleton<IPaymentProvider>(sp => new Windlet.Payments.StripePaymentProvider(new Stripe.StripeClient(settings.Payments.ApiKey), settings.Payments, sp.GetRequiredService<ILogger<Windlet.Payments.StripePaymentProvider>>()));
        else
            settings.BestToolPolicy.Commands.RemoveAll(PaymentCommands.Surface.Contains);
        if (string.IsNullOrWhiteSpace(settings.BestAuth.TokenSigningSecret))
            settings.BestToolPolicy.Commands.Remove(OrderTokenCommands.Schema);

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
        // And read back, every host its own queue, so the streams carry the readings and the menu live (Windlet.Ui#50, Windlet.Ui#57).
        builder.Services.AddSingleton<IReadingsFeed, Windlet.Bus.RabbitMq.RabbitMqReadingsFeed>();
        builder.Services.AddSingleton<ILogsBus, Windlet.Bus.RabbitMq.RabbitMqLogsBus>();
        // And read back, every host its own queue, so an order's page follows its new lines on the stream (Windlet.Ui#161).
        builder.Services.AddSingleton<ILogsFeed, Windlet.Bus.RabbitMq.RabbitMqLogsFeed>();
        builder.Services.AddSingleton<IKeyUseBus, Windlet.Bus.RabbitMq.RabbitMqKeyUseBus>();
        builder.Services.AddSingleton<IKeyUsesFeed, Windlet.Bus.RabbitMq.RabbitMqKeyUsesFeed>();
        builder.Services.AddSingleton<IPlatformLogsFeed, Windlet.Bus.RabbitMq.RabbitMqPlatformLogsFeed>();
        builder.Services.AddSingleton<Windlet.Services.Platform.KeyUses>();
        builder.Services.AddSingleton<ITelemetryReader, Windlet.DataReader.Elastic.ElasticTelemetryReader>();
        // The edge's pulse on the same exchange, so a reader of it tells an edge outage from a node gone silent.
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddHostedService<EdgePulse>();
        builder.Services.AddSingleton(_ => Menu.Load(Path.IsPathRooted(settings.MenuPath) ? settings.MenuPath : Path.Combine(AppContext.BaseDirectory, settings.MenuPath)));
        // The image contract (Windlet.Ui#219), read once as the host starts: a version without its schemas stops it here.
        var contracts = TemplateContract.LoadAll(Path.Combine(AppContext.BaseDirectory, TemplateContract.Folder));
        // The catalogue too, read as the host starts: one an order could not take as it is stops it here, naming every fault.
        builder.Services.AddSingleton(StackCatalogue.Load(Path.IsPathRooted(settings.StacksPath) ? settings.StacksPath : Path.Combine(AppContext.BaseDirectory, settings.StacksPath)));
        builder.Services.AddSingleton<IDataReader, PlatformReader>();
        builder.Services.AddSingleton<CommandAnswers>();
        // The Console (ARCHITECTURE.md, the edge's exceptions): one model seam, made here alone. Every tool call is an ordinary BEST
        // call on this host: a small read or a 201, so a minute is plenty.
        builder.Services.AddSingleton<IBestSurface>(_ => new BestSurface(new HttpClient { Timeout = TimeSpan.FromSeconds(60) }, settings));
        builder.Services.AddSingleton<IConsoleModels>(sp => new ConsoleModels(sp.GetRequiredService<IAccountStore>(), settings, ConsoleModel,
            error => error is ClientResultException { Status: 401 or 403 or 429 }, sp.GetRequiredService<ILogger<ConsoleModels>>()));
        builder.Services.AddSingleton(sp => new WindletConsole(
            sp.GetRequiredService<IConsoleModels>(), sp.GetRequiredService<IBestSurface>(), sp.GetRequiredService<ISchemaProvider>(), settings, sp.GetRequiredService<ILogger<WindletConsole>>()));
        builder.Services.AddSingleton<IStorageStore, Windlet.DataReader.Elastic.ElasticStorageStore>();
        builder.Services.AddSingleton<IObjectStore>(sp => new Windlet.Services.Storage.S3ObjectStore(settings.Storage, new HttpClient { Timeout = TimeSpan.FromSeconds(60) }, TimeProvider.System));
        builder.Services.AddSingleton<Windlet.Services.Storage.StorageCommands>();
        builder.Services.AddHostedService<Windlet.Services.Storage.UploadSweeper>();
        builder.Services.AddSingleton<NodeUpgradeModes>();
        builder.Services.AddSingleton<AccountingCommands>();
        builder.Services.AddSingleton<PaymentCommands>();
        builder.Services.AddSingleton<OrderTokenCommands>();
        builder.Services.AddSingleton<MemorisingCommands>();
        builder.Services.AddSingleton<IMemoryStore, Windlet.DataReader.Elastic.ElasticMemoryStore>();
        builder.Services.AddSingleton<PaymentWebhook>();
        builder.Services.AddSingleton<INodeReleases>(sp => new NodeReleases(settings, new HttpClient { Timeout = NodeReleases.Wait }, TimeProvider.System, sp.GetRequiredService<ILogger<NodeReleases>>()));
        builder.Services.AddSingleton<IImageSizes>(sp => new RegistryImageSizes(settings, sp.GetRequiredService<RegistryTokens>(), new HttpClient { Timeout = RegistryImageSizes.Wait }, sp.GetRequiredService<ILogger<RegistryImageSizes>>()));
        builder.Services.AddSingleton<MarketCommands>();
        builder.Services.AddSingleton<IMessageSenderFactory, PlatformRouter>();
        builder.Services.AddSingleton<ILogStoreReader, Windlet.DataReader.Elastic.ElasticLogStoreReader>();
        // windlet.io's visitor statistics (ARCHITECTURE.md, the edge's exceptions): read from GA4 on the admin lane, nothing appended.
        var analyticsToken = settings.SiteAnalytics.Enabled ? Windlet.Analytics.GoogleSiteAnalytics.TryTokenFrom(settings.SiteAnalytics.ServiceAccountJson) : null;
        if (analyticsToken is not null)
            builder.Services.AddSingleton<ISiteAnalytics>(sp => new Windlet.Analytics.GoogleSiteAnalytics(new HttpClient { Timeout = TimeSpan.FromSeconds(20) },
                settings.SiteAnalytics.PropertyId, analyticsToken, sp.GetRequiredService<ILogger<Windlet.Analytics.GoogleSiteAnalytics>>()));
        var logCollector = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        if (string.IsNullOrWhiteSpace(logCollector)) builder.Services.AddSingleton<INodeLogs, NoNodeLogs>();
        else builder.Services.AddSingleton<INodeLogs>(sp => new OtlpNodeLogs(new HttpClient { Timeout = TimeSpan.FromSeconds(5) }, logCollector, sp.GetRequiredService<ILogger<OtlpNodeLogs>>()));

        // The query catalogue. Adding a query = one RegisterWith line here.
        builder.Services.AddSingleton<IQueryEndpoint>(sp =>
        {
            var endpoint = new QueryEndpoint();
            var menu = sp.GetRequiredService<Menu>();
            var market = sp.GetRequiredService<IMarketStore>();
            MenuQueries.RegisterWith(endpoint, menu, market, sp.GetRequiredService<IAccountStore>(), settings);
            AccountQueries.RegisterWith(endpoint, market, menu, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<ITelemetryReader>(), sp.GetRequiredService<INodeReleases>(), settings);
            RegistrationQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<WrongCodes>(), settings);
            AdminQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<WrongCodes>());
            SettingsQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), settings);
            NodeSettingsQueries.RegisterWith(endpoint, market);
            CashQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), market, menu, settings);
            WorkspaceQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), market, schemas: () => sp.GetRequiredService<ISchemaProvider>().GetAvailableSchemas().Where(s => (settings.BestToolPolicy.Exposes ?? (_ => true))(s.Name)));
            SupportQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>());
            MarketBoardQueries.RegisterWith(endpoint, market, sp.GetRequiredService<IDataReader>());
            GatewayQueries.RegisterWith(endpoint, market, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<Windlet.Services.Platform.KeyUses>(), settings, sp.GetRequiredService<TimeProvider>());
            FleetQueries.RegisterWith(endpoint, market, settings);
            JobQueries.RegisterWith(endpoint, market, sp.GetRequiredService<ITelemetryReader>(), sp.GetRequiredService<IDataReader>(), settings);
            ScoreQueries.RegisterWith(endpoint, market, sp.GetRequiredService<ITelemetryReader>(), sp.GetRequiredService<StackCatalogue>());
            TrainingRunQueries.RegisterWith(endpoint, market, sp.GetRequiredService<ITelemetryReader>(), sp.GetRequiredService<StackCatalogue>(), sp.GetRequiredService<IDataReader>(), settings);
            RegistryQueries.RegisterWith(endpoint, settings, market, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<RegistryTokens>(), sp.GetRequiredService<StackCatalogue>());
            StorageQueries.RegisterWith(endpoint, settings, market, sp.GetRequiredService<IStorageStore>(), sp.GetRequiredService<IObjectStore>(), sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<StackCatalogue>());
            StackQueries.RegisterWith(endpoint, sp.GetRequiredService<StackCatalogue>(), settings, sp.GetRequiredService<IDataReader>());
            ContractQueries.RegisterWith(endpoint, contracts);
            MemoryQueries.RegisterWith(endpoint, sp.GetRequiredService<IMemoryStore>(), sp.GetRequiredService<IDataReader>());
            if (!string.IsNullOrWhiteSpace(settings.LogStore_Link))
                LogQueries.RegisterPlatform(endpoint, sp.GetRequiredService<ILogStoreReader>(), TimeProvider.System);
            if (analyticsToken is not null)
                SiteAnalyticsQueries.RegisterPlatform(endpoint, sp.GetRequiredService<ISiteAnalytics>());
            // Last: a page lists the recipes an account's caller can drive, read from the queries registered above.
            var commands = sp.GetRequiredService<ISchemaProvider>().GetAvailableSchemas().ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
            var exposed = settings.BestToolPolicy.Exposes ?? (_ => true);
            PageContextQueries.RegisterWith(endpoint,
                Windlet.Api.Services.BestWorkflowCatalogue.Names((kind, schema) => kind == "command"
                    ? exposed(schema) && commands.TryGetValue(schema, out var command) && (command.IsTenantScoped || command.IsPublic)
                    : endpoint.GetSchema(schema, "1.0", QueryLanes.Tenant) is not null && sp.GetRequiredService<StackCatalogue>().Leads(schema)),
                exposed,
                command => commands.GetValueOrDefault(command)?.Workspace,
                command => commands.GetValueOrDefault(command)?.Permission);
            return endpoint;
        });

        // Agent registration (RFC 8628): the device codes this host signs, and the poll pacing.
        builder.Services.AddSingleton<DeviceAuthorizations>();
        builder.Services.AddSingleton<AdminDeviceAuthorizations>();
        builder.Services.AddSingleton<DeviceCodeTracker>();
        builder.Services.AddSingleton<RegistryTokens>();
        builder.Services.AddSingleton(_ => new WrongCodes());
        builder.Services.AddSingleton<EventStreams>();
        builder.Services.AddSingleton<LiveTelemetry>();
        builder.Services.AddHostedService<LiveTelemetryFeeder>();
        builder.Services.AddHttpClient();
        builder.Services.AddHttpClient(HankoPeople.ClientName, client => client.Timeout = TimeSpan.FromSeconds(5));
        builder.Services.AddSingleton<IHankoPeople, HankoPeople>();

        // Signing in by a company's directory (Windlet.Ui#41): the sessions this host issues itself.
        var directoryKeys = new DirectoryKeys(settings.BestAuth.TokenSigningSecret);
        builder.Services.AddSingleton(directoryKeys);
        builder.Services.AddHttpClient(DirectoryProviders.ClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
        builder.Services.AddSingleton<DirectoryProviders>();

        builder.Services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = ApiKeyAuthenticationHandler.SchemeName;
            options.DefaultChallengeScheme = ApiKeyAuthenticationHandler.SchemeName;
        })
        .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null)
        .AddScheme<AuthenticationSchemeOptions, PlatformApiKeyAuthenticationHandler>(PlatformApiKeyAuthenticationHandler.SchemeName, null)
        .AddScheme<AuthenticationSchemeOptions, BestTokenAuthenticationHandler>(BestTokenAuthenticationHandler.SchemeName, null)
        // An administrator's agent key: the admin lane on the platform tenant's route, and nothing anywhere else.
        .AddScheme<AuthenticationSchemeOptions, AdminKeyAuthenticationHandler>(AdminKeyAuthenticationHandler.SchemeName, null)
        // The signed-in person's own session (Hanko): the account's surface, with what only a person may do.
        .AddSession(builder.Configuration.GetSection("JwtSettings").Get<JwtSettings>() ?? new JwtSettings(),
            builder.Configuration.GetSection("AdminJwtSettings").Get<JwtSettings>() ?? new JwtSettings(), directoryKeys);

        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, KeyStoreUnavailableResultHandler>();
        builder.Services.AddHealthChecks();

        var globalLimiter = new NodeAwareRateLimiter(settings.RateLimit);
        builder.Services.AddSingleton(globalLimiter);
        builder.Services.AddRateLimiter(options =>
        {
            var rl = settings.RateLimit;

            // Global: per CALLER, a node by its own key and its account's nodes together (NodeAwareRateLimiter).
            options.GlobalLimiter = globalLimiter;

            // Writes per account; a node's are counted by its buckets in the global limiter, every request of it a write or a read of its stream.
            options.AddPolicy("write", httpContext =>
            {
                var user = httpContext.User;
                if (NodeAwareRateLimiter.NodeOf(user) is not null) return RateLimitPartition.GetNoLimiter("node");
                if (user.HasClaim("AuthType", AuthTypes.PlatformApiKey))
                    return RateLimitPartition.GetSlidingWindowLimiter("platform",
                        _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PlatformWritePermitLimit, Window = TimeSpan.FromSeconds(rl.WriteWindowSeconds), SegmentsPerWindow = 6 });
                var tenant = user.FindFirst("TenantId")?.Value;
                var admin = AdminLane.IsAdmin(user) ? AdminLane.AdminIdOf(user) : null;
                var key = !string.IsNullOrWhiteSpace(tenant) ? $"tenant:{tenant}/{NodeAwareRateLimiter.CallerOf(user)}" : admin is not null ? $"admin:{admin}" : $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
                return RateLimitPartition.GetSlidingWindowLimiter(key,
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.WritePermitLimit, Window = TimeSpan.FromSeconds(rl.WriteWindowSeconds), SegmentsPerWindow = 6 });
            });

            // The anonymous surface: per address, the strictest buckets on the host.
            options.AddPolicy("public-write", httpContext =>
                RateLimitPartition.GetSlidingWindowLimiter($"public-write:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PublicWritePermitLimit, Window = TimeSpan.FromSeconds(rl.PublicWriteWindowSeconds), SegmentsPerWindow = 6 }));
            // A machine claiming its onboarding: per address, at the anonymous reads' pace (a token is 128 random bits).
            options.AddPolicy("onboarding", httpContext =>
                RateLimitPartition.GetSlidingWindowLimiter($"onboarding:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PublicReadPermitLimit, Window = TimeSpan.FromSeconds(rl.PublicReadWindowSeconds), SegmentsPerWindow = 6 }));
            options.AddPolicy("public-read", httpContext =>
                RateLimitPartition.GetSlidingWindowLimiter($"public-read:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PublicReadPermitLimit, Window = TimeSpan.FromSeconds(rl.PublicReadWindowSeconds), SegmentsPerWindow = 6 }));

            options.OnRejected = async (ctx, ct) =>
            {
                ctx.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                var wait = ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                    ? (int)retryAfter.TotalSeconds + 1
                    : settings.RateLimit.GlobalWindowSeconds;
                ctx.HttpContext.Response.Headers.RetryAfter = wait.ToString();
                await ctx.HttpContext.Response.WriteAsJsonAsync(BestError.From("RATE_LIMITED", $"Too many requests from {NodeAwareRateLimiter.BudgetOf(ctx.HttpContext.User)}, which have a budget of their own. Wait {wait} seconds, then ask again, and pace what follows (a batch rather than one ask an item, where a query takes one; an order followed on the event stream filtered to its id, never read again on a timer)."), ct);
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
        if (settings.SiteAnalytics.Enabled && analyticsToken is null)
            app.Logger.LogError("SiteAnalytics__ServiceAccountJson is not a Google service account's key; get-site-analytics is off until it is");
        // The registry's signing key is read at the start: a key file that is missing stops the host, never a token request later.
        app.Services.GetRequiredService<RegistryTokens>();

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
                else if (await context.AuthenticateAsync(AdminKeyAuthenticationHandler.SchemeName) is { Succeeded: true } adminKey)
                    context.User = adminKey.Principal;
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

#pragma warning disable OPENAI001
    /// <summary>The Console's model on OpenAI's Responses API, where its models take function tools with a reasoning effort.</summary>
    public static IChatClient ConsoleModel(string key, string model) =>
        new PrivateTurns(new ResponsesClient(new ApiKeyCredential(key)).AsIChatClient(model));

    /// <summary>
    /// What every request asks of the provider, whatever options the turn passes, since a turn carries the account's reads and the
    /// person's words. Store false: the Responses API keeps a response by default. Its reasoning comes back encrypted, because with
    /// nothing stored the next step of a turn has to send it back itself. And the person only by the turn's pseudonym, so the provider's
    /// safety checks can tell one person from another and stop one, not the whole key, without learning who they are.
    /// </summary>
    public static ChatOptions PrivateTurn(ChatOptions? options)
    {
        var turn = options?.Clone() ?? new ChatOptions();
        object? person = null;
        turn.AdditionalProperties?.Remove(ConsoleModels.SafetyIdentifier, out person);
        turn.RawRepresentationFactory = _ =>
        {
            var request = new CreateResponseOptions { StoredOutputEnabled = false, SafetyIdentifier = person as string };
            request.IncludedProperties.Add(IncludedResponseProperty.ReasoningEncryptedContent);
            return request;
        };
        return turn;
    }

    private sealed class PrivateTurns(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            base.GetResponseAsync(messages, PrivateTurn(options), cancellationToken);

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            base.GetStreamingResponseAsync(messages, PrivateTurn(options), cancellationToken);
    }
#pragma warning restore OPENAI001
}
