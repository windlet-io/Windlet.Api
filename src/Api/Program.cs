using Api.Auth;
using Api.Middleware;
using Contracts;
using Contracts.Model;
using DataReader.Elastic;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Services;
using Services.Queries;
using Services.Assistant;
using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;
using OpenAI.Responses;
using System.Threading.RateLimiting;

namespace Api;

public class Program
{
    public static void Main(string[] args)
    {
        Console.Title = "Synion Api";
        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddJsonFile("voices.json", optional: true, reloadOnChange: false);
        builder.Configuration.AddJsonFile("features.json", optional: true, reloadOnChange: false);
        // The retention policy: ONE document, shared with the janitor that acts on it.
        builder.Configuration.AddJsonFile("retention.json", optional: true, reloadOnChange: false);

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
        });

        ConfigureServices(builder);

        var app = builder.Build();

        // The viewer's address (2026-10-01): the ingress appends it for a direct call, the site's server sets it on the reads it
        // makes for a viewer of a video link. The per-IP buckets then see the viewer, not the UI pod (the BaaS does the same).
        app.UseForwardedHeaders();
        app.UseSwagger();
        app.UseSwaggerUI();
        app.UseMiddleware<RequestLoggingMiddleware>();
        app.UseMiddleware<ExceptionMiddleware>();
        app.UseRouting();
        app.UseCors("AllowWebClient");
        app.UseAuthentication();
        // UseAuthentication runs the DEFAULT scheme only. On the guest surface, try the guest scheme here so the
        // rate limiter's partition can see the share id (the BaaS does the same for its platform scheme).
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api/synion/shared") && context.User.Identity?.IsAuthenticated != true)
            {
                var guest = await context.AuthenticateAsync(GuestTokenAuthenticationHandler.SchemeName);
                if (guest.Succeeded) context.User = guest.Principal;
            }
            await next();
        });
        // Refused guest tokens, counted per address (Synion.Docs#4): before the limiter and authorization, so it sees the 401
        // the guest scheme's challenge writes, and a blocked address spends no permit.
        app.UseMiddleware<GuestAuthFailThrottleMiddleware>();
        app.UseRateLimiter();
        app.UseAuthorization();
        app.MapControllers();
        // What is live but never stored (Sudio.Docs#144): a running job's readings, to the account's pages and its agents' stream.
        app.MapHub<Api.Hubs.LiveHub>(Api.Hubs.LiveHub.Path).RequireCors("AllowWebClient");
        app.MapHealthChecks("/healthz");
        app.Run();
    }

    private static void ConfigureServices(WebApplicationBuilder builder)
    {
        var settings = builder.Configuration.Get<AppSettings>() ?? new AppSettings();
        settings.PlatformTenantId = builder.Configuration["PLATFORM_TENANT_ID"] ?? settings.PlatformTenantId;
        builder.Services.AddSingleton(settings);

        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo { Title = "Sudio API", Version = "v1" });
            c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Description = "JWT Authorization header using the Bearer scheme.",
                Name = "Authorization",
                In = ParameterLocation.Header,
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT"
            });
            c.AddSecurityRequirement(_ => new OpenApiSecurityRequirement { { new OpenApiSecuritySchemeReference("Bearer"), new List<string>() } });
        });

        var jwt = builder.Configuration.GetSection("JwtSettings").Get<JwtSettings>() ?? new JwtSettings();

        builder.Services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "JwtOrApiKey";
                options.DefaultChallengeScheme = "JwtOrApiKey";
            })
            .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                // No options.Audience: the handler would copy the setting's whole text in as one more audience.
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Issuer,
                    ValidateAudience = true,
                    // The setting lists every audience Hanko's sessions may carry, comma-separated (synion.io and sudio.io, Synion.Docs#110).
                    ValidAudiences = jwt.Audience.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true
                    // Hanko publishes its signing keys at /.well-known/jwks.json: kept by HankoKeys, below, never read per request.
                };
                // The live hub (Sudio.Docs#144): a browser's WebSocket cannot send a header, so SignalR puts the session on the query,
                // and the site's own pages bring it as the hanko cookie, as on the Synchroniser's hub. Only on the hub's path.
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        if (!context.Request.Path.StartsWithSegments(Api.Hubs.LiveHub.Path)) return Task.CompletedTask;
                        var token = context.Request.Query["access_token"].FirstOrDefault();
                        if (string.IsNullOrWhiteSpace(token) && string.IsNullOrWhiteSpace(context.Request.Headers.Authorization)) token = context.Request.Cookies["hanko"];
                        if (!string.IsNullOrWhiteSpace(token)) context.Token = token;
                        return Task.CompletedTask;
                    }
                };
            })
            // The studio's own components on the live hub (Sudio.Docs#144), by the internal credential.
            .AddScheme<AuthenticationSchemeOptions, Api.Auth.InternalSecretAuthenticationHandler>(Api.Auth.InternalSecretAuthenticationHandler.SchemeName, null)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>("ApiKey", null)
            // The guest of a shared project (2026-09-15): its OWN scheme, named only by SharedController — the account's
            // policy scheme below never forwards to it, so a guest token on an account endpoint stays a stranger.
            .AddScheme<AuthenticationSchemeOptions, GuestTokenAuthenticationHandler>(GuestTokenAuthenticationHandler.SchemeName, null)
            .AddPolicyScheme("JwtOrApiKey", "JWT or API Key", options =>
            {
                options.ForwardDefaultSelector = context =>
                    context.Request.Headers.ContainsKey(Api.Auth.InternalSecretAuthenticationHandler.HeaderName) ? Api.Auth.InternalSecretAuthenticationHandler.SchemeName
                    : context.Request.Headers.ContainsKey(AuthConstants.ApiKeyHeaderName) ? "ApiKey" : JwtBearerDefaults.AuthenticationScheme;
            });

        // Hanko's signing keys, read once and kept (2026-10-07, Synion.Docs#5): every signed-in request used to fetch them, blocking a
        // thread on Hanko. A slow Hanko must never hold a request: the key set is read in the background, bounded by this client.
        builder.Services.AddSingleton(jwt);
        builder.Services.AddHttpClient(Api.Auth.HankoKeys.ClientName, client => client.Timeout = TimeSpan.FromSeconds(5));
        builder.Services.AddSingleton<Api.Auth.HankoKeys>();
        // The email Hanko verified for a session: onboarding takes it, never the payload's (Synion.Docs#94).
        builder.Services.AddHttpClient(Api.Auth.HankoPeople.ClientName, client => client.Timeout = TimeSpan.FromSeconds(5));
        builder.Services.AddSingleton<Api.Auth.IHankoPeople, Api.Auth.HankoPeople>();
        // Wrong activation codes, counted per signed-in person (Synion.Docs#23).
        builder.Services.AddSingleton(_ => new Services.WrongCodes());
        builder.Services.AddHostedService(sp => new Api.Auth.HankoKeysAtStart(sp.GetRequiredService<Api.Auth.HankoKeys>()));
        builder.Services.AddOptions<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<Api.Auth.HankoKeys>((options, keys) =>
            options.TokenValidationParameters.IssuerSigningKeyResolver = (_, _, kid, _) => keys.Get(kid));

        // X-Forwarded-For only (the scheme is the host's own): the last hop is the ingress's, or the site's server for a viewer it reads for.
        builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor;
            options.KnownNetworks.Clear();
            options.KnownProxies.Clear();
        });

        // The Api host's rate limiter (the BaaS has the others). A guest's reads: one window per link AND viewer address, so a
        // noisy viewer spends neither another viewer's allowance on the same link nor anyone's on another link; a token that
        // proves no share is counted per address (a link that looks guessable invites probing). The account's paths are unaffected.
        builder.Services.AddRateLimiter(options =>
        {
            var rl = settings.RateLimit;
            options.AddPolicy("guest-read", httpContext =>
            {
                var share = httpContext.User.FindFirst("ShareId")?.Value;
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var key = !string.IsNullOrWhiteSpace(share) ? $"share:{share}|ip:{ip}" : $"ip:{ip}";
                return RateLimitPartition.GetSlidingWindowLimiter(key,
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.GuestReadPermitLimit, Window = TimeSpan.FromSeconds(rl.GuestReadWindowSeconds), SegmentsPerWindow = 6 });
            });
            // A video link's public reads (2026-10-01): per viewer address only — a popular embed is many viewers, never one link's bucket.
            options.AddPolicy("public-video", httpContext =>
                RateLimitPartition.GetSlidingWindowLimiter($"video:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PublicVideoPermitLimit, Window = TimeSpan.FromSeconds(rl.PublicVideoWindowSeconds), SegmentsPerWindow = 6 }));
            // A storyboard link's public reads (2026-10-04): the video link's rule in a bucket of its own, so one kind of link never spends the other's.
            options.AddPolicy("public-storyboard", httpContext =>
                RateLimitPartition.GetSlidingWindowLimiter($"storyboard:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PublicStoryboardPermitLimit, Window = TimeSpan.FromSeconds(rl.PublicStoryboardWindowSeconds), SegmentsPerWindow = 6 }));
            // The studio's public status (2026-10-21, Sudio.Docs#132): the video link's rule in a bucket of its own.
            options.AddPolicy("public-status", httpContext =>
                RateLimitPartition.GetSlidingWindowLimiter($"status:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PublicVideoPermitLimit, Window = TimeSpan.FromSeconds(rl.PublicVideoWindowSeconds), SegmentsPerWindow = 6 }));
            options.OnRejected = async (ctx, ct) =>
            {
                ctx.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                ctx.HttpContext.Response.Headers.RetryAfter = ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                    ? ((int)retryAfter.TotalSeconds + 1).ToString()
                    : rl.GuestReadWindowSeconds.ToString();
                await ctx.HttpContext.Response.WriteAsJsonAsync(new { error = "Too many requests. Please slow down." }, ct);
            };
        });

        builder.Services.AddAuthorization(options =>
        {
            // Local development bypasses authentication so the UI can be driven without a Hanko session.
            if (builder.Environment.IsDevelopment())
            {
                var alwaysAllow = new AuthorizationPolicyBuilder().RequireAssertion(_ => true).Build();
                options.DefaultPolicy = alwaysAllow;
                options.FallbackPolicy = alwaysAllow;
            }
        });

        builder.Services.AddSingleton<IDataReader>(sp =>
            new ElasticDataReader(sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<ILogger<ElasticDataReader>>()));
        builder.Services.AddSingleton<ICloudEventsHandler, CloudEventsHandler>();
        // The person's door routes by the schema, never by the caller's envelope (Synion.Docs#73): the BaaS's own normaliser.
        builder.Services.AddSingleton<IBestEnvelopeNormalizer, BestEnvelopeNormalizer>();
        builder.Services.AddSingleton<CompositionExpectations>();
        builder.Services.AddSingleton(sp => new YouTubeConnector(sp.GetRequiredService<AppSettings>().YouTube));
        builder.Services.AddSingleton<IIdGenerator, IdGenerator>();
        builder.Services.AddSingleton<IResourceLocator, FileLocator>();
        // The studio's voices are their own document so ONE ConfigMap can carry them here and to Synion.Generator; the features'
        // settings fill set/clear-feature-setting from theirs (2026-10-06), so the enum an agent validates against is the document's.
        builder.Services.AddSingleton<ISchemaProvider>(sp => new FeatureAwareSchemaProvider(new VoiceAwareSchemaProvider(
            new SchemaProvider(sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<IResourceLocator>()), sp.GetRequiredService<AppSettings>()), sp.GetRequiredService<AppSettings>()));
        builder.Services.AddSingleton<IResourceElements, ResourceElements>();
        builder.Services.AddSingleton<IPayloadValidator, AltPayloadValidator>();
        builder.Services.AddMultiTenant<SynionTenantInfo>().WithConfigurationStore();
        builder.Services.AddSingleton<IMessageSenderFactory, MessageSenderFactory>();

        // The same query implementations the BEST surface serves — one answer for the browser and the agent.
        // Signed GETs for ready assets: the read side of the studio's storage (no keys bound = no URLs).
        builder.Services.AddSingleton<IAssetUrlMinter>(sp => new S3AssetUrlMinter(sp.GetRequiredService<AppSettings>().ObjectStorage));
        // A stored document read back by the edge (2026-10-16, Sudio.Docs#30): a transcript's words for the writer, through a signed GET.
        builder.Services.AddSingleton<IStoredDocuments>(sp => new SignedStoredDocuments(sp.GetRequiredService<IAssetUrlMinter>(), new HttpClient { Timeout = TimeSpan.FromSeconds(20) }));

        builder.Services.AddSingleton<IQueryEndpoint>(sp =>
        {
            var endpoint = new QueryEndpoint();
            TenantProfileQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<AppSettings>());
            NarrationQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<AppSettings>());
            PublicationQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>());
            ProjectQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<IAssetUrlMinter>(), sp.GetRequiredService<AppSettings>().SiteUrl, sp.GetRequiredService<AppSettings>().Retention);
            ProductionQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<AppSettings>().SiteUrl);
            ScriptQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>());
            SessionQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<AppSettings>().SiteUrl);
            SupportQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>());
            // The design systems an intro card can be set in, with a preview of each.
            LookQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<IAssetUrlMinter>(), sp.GetRequiredService<AppSettings>().SiteUrl);
            // The project's share links, with the link itself while live — the owner's share card reads it here.
            SharingQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<AppSettings>());
            // Shared workspaces (Synion.Docs#94): the switcher and the members page read them here.
            WorkspaceQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>());
            // Who did what (Synion.Docs#98): the History action reads it here.
            HistoryQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>());
            // Who is here now (Synion.Docs#99): the presence strip reads it here.
            PresenceQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<IPresence>());
            return endpoint;
        });

        // The studio assistant on the page (2026-09-25). Its model is the ONE provider file: OpenAI here, with the key and the model
        // from Assistant; another provider is another registration of IChatClient. No key = no model = the panel says it is off.
        // The model is the features document's director entry, else Assistant:Model; neither = no model, the panel says it is off.
        var directorModel = FeatureCatalogue.Find(settings, FeatureModels.Director)?.DefaultModel ?? settings.Assistant.Model;
        if (!string.IsNullOrWhiteSpace(settings.Assistant.OpenAiApiKey) && !string.IsNullOrWhiteSpace(directorModel))
            builder.Services.AddSingleton(_ => DirectorClient(settings.Assistant.OpenAiApiKey, directorModel));
        // Every tool call is an ordinary BEST call through the BaaS: a tool answer is a small read or a 201, so a minute is plenty.
        builder.Services.AddHttpClient(BestSurface.ClientName, client => client.Timeout = TimeSpan.FromSeconds(60));
        // Who is on which view (Synion.Docs#99): leases held by the Synchroniser's hub, asked on its internal endpoint.
        // Two seconds: the hub is in the cluster, and the director's page context waits on it every turn.
        builder.Services.AddHttpClient(HttpPresence.ClientName, client => client.Timeout = TimeSpan.FromSeconds(2));
        builder.Services.AddSingleton<IPresence, HttpPresence>();
        builder.Services.AddSingleton<IBestSurface, BestSurface>();
        // The director's model per turn (2026-10-06, Synion.Docs#1): the account's choice on its own OpenAI key, else the platform's.
        builder.Services.AddSingleton<IAssistantModels>(sp => new AssistantModels(sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<IDataReader>(),
            sp.GetRequiredService<ILogger<AssistantModels>>(), DirectorClient));
        builder.Services.AddSingleton(sp => new StudioAssistant(sp.GetService<IChatClient>(), sp.GetRequiredService<IBestSurface>(),
            sp.GetRequiredService<ISchemaProvider>(), sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<ILogger<StudioAssistant>>(),
            models: sp.GetRequiredService<IAssistantModels>()));

        builder.Services.AddRouting(options => options.LowercaseUrls = true);
        builder.Services.AddSignalR();
        builder.Services.AddControllers(options => options.Filters.Add<TenantAuthorizationFilter>())
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
                options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
                options.JsonSerializerOptions.DictionaryKeyPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
            });
        builder.Services.AddHealthChecks();
        builder.Services.AddCors(options =>
        {
            options.AddPolicy("AllowWebClient", policy => policy
                .WithOrigins("https://synion.io", "https://sudio.io", "http://localhost:5197", "https://localhost:5197", "http://localhost:5173", "https://localhost:5173")
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials());
        });
    }

    /// <summary>
    /// The director's model on OpenAI's Responses API (2026-10-21, Sudio.Docs#135): gpt-5.6-luna takes function tools with a reasoning
    /// effort only there; on Chat Completions it answered every director turn 400. The one provider file: key and model in, a client out.
    /// The SDK still marks the Responses client as evaluation (OPENAI001); it is the API OpenAI points tool-using reasoning models at.
    /// Nothing is stored at OpenAI (store false on every request, sudio-review): the Responses API keeps a response by default,
    /// Chat Completions never did, and a turn carries the account's page, its reads and the person's words.
    /// </summary>
#pragma warning disable OPENAI001
    public static IChatClient DirectorClient(string key, string model) => DirectorClient(key, model, null);

    /// <summary>The same, with the SDK's options (a test reads the request it sends).</summary>
    public static IChatClient DirectorClient(string key, string model, ResponsesClientOptions? options) =>
        new NotStored(new ResponsesClient(new ApiKeyCredential(key), options ?? new ResponsesClientOptions()).AsIChatClient(model));

    /// <summary>Every request with store false, whatever options the turn passes.</summary>
    private sealed class NotStored(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            base.GetResponseAsync(messages, Unstored(options), cancellationToken);

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            base.GetStreamingResponseAsync(messages, Unstored(options), cancellationToken);

        private static ChatOptions Unstored(ChatOptions? options)
        {
            var unstored = options?.Clone() ?? new ChatOptions();
            unstored.RawRepresentationFactory = _ => new CreateResponseOptions { StoredOutputEnabled = false };
            return unstored;
        }
    }
#pragma warning restore OPENAI001
}
