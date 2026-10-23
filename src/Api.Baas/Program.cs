using Api.Baas.Auth;
using Api.Baas.Filters;
using Api.Baas.Middleware;
using Contracts;
using Contracts.Model;
using DataReader.Elastic;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Services;
using Services.Queries;
using System.Threading.RateLimiting;

namespace Api.Baas;

public class Program
{
    private const string ConnectorTenantItem = "connector-tenant";

    /// <summary>The routes a shared project's link reads: the BEST shared scope, and the per-share URL it replaced.</summary>
    private static bool IsGuestRoute(PathString path) =>
        path.StartsWithSegments("/" + Api.Baas.Controllers.BestSharedController.SharedPath) || path.StartsWithSegments("/api/best/shares");

    public static void Main(string[] args)
    {
        Console.Title = "Synion Baas Api";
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

        var settings = builder.Configuration.Get<AppSettings>() ?? new AppSettings();
        // PlatformTenantId comes from the shared, flat PLATFORM_TENANT_ID key (single source across platform apps).
        settings.PlatformTenantId = builder.Configuration["PLATFORM_TENANT_ID"] ?? settings.PlatformTenantId;
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(settings.RateLimit);

        builder.Services.AddSingleton<IDataReader>(sp =>
            new ElasticDataReader(sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<ILogger<ElasticDataReader>>()));

        builder.Services.AddSingleton<IIdGenerator, IdGenerator>();
        builder.Services.AddSingleton<IResourceLocator, FileLocator>();
        // The studio's voices are their own document so ONE ConfigMap can carry them here and to Synion.Generator; the features'
        // settings fill set/clear-feature-setting from theirs (2026-10-06), so the enum an agent validates against is the document's.
        builder.Services.AddSingleton<ISchemaProvider>(sp => new FeatureAwareSchemaProvider(new VoiceAwareSchemaProvider(
            new SchemaProvider(sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<IResourceLocator>()), sp.GetRequiredService<AppSettings>()), sp.GetRequiredService<AppSettings>()));
        builder.Services.AddSingleton<IBestEnvelopeNormalizer, BestEnvelopeNormalizer>();
        builder.Services.AddSingleton<IResourceElements, ResourceElements>();
        builder.Services.AddSingleton<IPayloadValidator, AltPayloadValidator>();
        builder.Services.AddSingleton<IMessageSenderFactory, MessageSenderFactory>();
        builder.Services.AddSingleton<ICloudEventsHandler, CloudEventsHandler>();
        builder.Services.AddSingleton<CompositionExpectations>();

        // The tenant query catalogue. Adding a query = one RegisterWith line here.
        // Signed GETs for ready assets: the read side of the studio's storage (no keys bound = no URLs).
        builder.Services.AddSingleton<IAssetUrlMinter>(sp => new S3AssetUrlMinter(sp.GetRequiredService<AppSettings>().ObjectStorage));
        // A stored document read back by the edge (2026-10-16, Sudio.Docs#30): a transcript's words for the writer, through a signed GET.
        builder.Services.AddSingleton<IStoredDocuments>(sp => new SignedStoredDocuments(sp.GetRequiredService<IAssetUrlMinter>(), new HttpClient { Timeout = TimeSpan.FromSeconds(20) }));

        builder.Services.AddSingleton<IQueryEndpoint>(sp =>
        {
            var reader = sp.GetRequiredService<IDataReader>();
            var endpoint = new QueryEndpoint();
            // Identity first: "who am I" without scraping tenant ids out of URLs.
            TenantProfileQueries.RegisterWith(endpoint, reader, sp.GetRequiredService<AppSettings>());
            // The welcome after a sign-in ends with get-sample's suggestion; tutorial-wizard is its guided start.
            WelcomeQueries.RegisterWith(endpoint, reader);
            // Sudio's music library (2026-10-16, Sudio.Docs#120): the tracks of the catalogue shipped with the host.
            MusicQueries.RegisterWith(endpoint, MusicQueries.Load(Path.Combine(AppContext.BaseDirectory, "music-library.json")));
            NarrationQueries.RegisterWith(endpoint, reader, sp.GetRequiredService<AppSettings>());
            // Where a render went (Synion.Publisher's projection).
            PublicationQueries.RegisterWith(endpoint, reader);
            // The studio's projects and assets (Synion.Composer's projection).
            ProjectQueries.RegisterWith(endpoint, reader, sp.GetRequiredService<IAssetUrlMinter>(), sp.GetRequiredService<AppSettings>().SiteUrl, sp.GetRequiredService<AppSettings>().Retention);
            // The productions (one video each) inside the projects.
            ProductionQueries.RegisterWith(endpoint, reader, sp.GetRequiredService<AppSettings>().SiteUrl);
            // The screenwriter's scripts (Synion.ScreenWriter's projection).
            ScriptQueries.RegisterWith(endpoint, reader);
            SessionQueries.RegisterWith(endpoint, reader, sp.GetRequiredService<AppSettings>().SiteUrl);
            // The account's own conversation with us (submit-feedback and what we answered).
            SupportQueries.RegisterWith(endpoint, reader);
            // The design systems an intro card can be set in, with a preview of each.
            LookQueries.RegisterWith(endpoint, reader, sp.GetRequiredService<IAssetUrlMinter>(), sp.GetRequiredService<AppSettings>().SiteUrl);
            // How a storyboard can be styled: the default, the presets by the names people use, samples, directions.
            StoryboardQueries.RegisterWith(endpoint);
            // The share links of the account's projects, with the link itself while live (the owner's capability; never on the platform catalogue).
            SharingQueries.RegisterWith(endpoint, reader, sp.GetRequiredService<AppSettings>());
            // Shared workspaces (Synion.Docs#94): a person's workspaces, a workspace's people, the invitations waiting for a person.
            WorkspaceQueries.RegisterWith(endpoint, reader);
            // Who did what (Synion.Docs#98): every command a person sent in the account, newest first.
            HistoryQueries.RegisterWith(endpoint, reader);
            // Who is here now (Synion.Docs#99): the people on the account's views, by page or by agent.
            PresenceQueries.RegisterWith(endpoint, reader, sp.GetRequiredService<IPresence>());
            // A page of the site in one read (2026-10-21): what it shows, the actions it offers now and the workflows that fit it, read
            // in-process from the queries above. Registered last: it reads them.
            var policy = sp.GetRequiredService<AppSettings>().BestToolPolicy;
            var schemas = sp.GetRequiredService<ISchemaProvider>();
            PageContextQueries.RegisterWith(endpoint, Api.Baas.Services.BestWorkflowCatalogue.Names(Api.Baas.Services.WorkflowSurface.Tenant, policy.Exposes), policy.Exposes,
                command => schemas.GetAvailableSchemas().FirstOrDefault(s => string.Equals(s.Name, command, StringComparison.OrdinalIgnoreCase))?.Workspace);
            return endpoint;
        });

        // The platform tenant's catalogue: cross-tenant reads for process managers and operators only.
        builder.Services.AddSingleton<IPlatformQueryEndpoint>(sp =>
        {
            var endpoint = new PlatformQueryEndpoint();
            // The janitor's work list (Synion.ProcessManagers): expired, unpurged assets of every tenant.
            PlatformQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>());
            // The support inbox (Synion.Ui.Admin): every account's feedback, with the context it came with.
            SupportQueries.RegisterPlatform(endpoint, sp.GetRequiredService<IDataReader>());
            // The administrators' own agents (Synion.Docs#93, slice 3): the requests waiting for a decision, who holds a key.
            AdminQueries.RegisterPlatform(endpoint, sp.GetRequiredService<IDataReader>());
            // One account in full for the admin site's account page (Synion.Docs#93, slice 2): get-tenant-profile's answer, named by account.
            TenantProfileQueries.RegisterPlatform(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<AppSettings>());
            // The invitations to email (Synion.Docs#96): the invitation process manager's work list.
            WorkspaceQueries.RegisterPlatform(endpoint, sp.GetRequiredService<IDataReader>());
            return endpoint;
        });

        // The anonymous public tenant's catalogue (agent self-onboarding) — a separate endpoint type so
        // nothing tenant-scoped can ever be registered on it by accident.
        builder.Services.AddSingleton(sp =>
        {
            var endpoint = new Api.Baas.Controllers.PublicQueryEndpoint();
            RegistrationQueries.RegisterWith(endpoint, sp.GetRequiredService<IDataReader>(), sp.GetRequiredService<AppSettings>());
            return endpoint;
        });
        builder.Services.AddSingleton<Api.Baas.Controllers.DeviceCodeTracker>();
        // BEST 0.9.11 agent registration: the device codes this service generated, by hash.
        builder.Services.AddSingleton<DeviceAuthorizations>();
        // The admin agent's own device codes (Synion.Docs#93, slice 3), and the wrong codes an administrator types, counted per administrator.
        builder.Services.AddSingleton<AdminDeviceAuthorizations>();
        builder.Services.AddSingleton(_ => new WrongCodes());
        // The hosted MCP endpoint's sign-in (authorization code + PKCE) and its door; inert while Connector.Upstream is empty.
        builder.Services.AddSingleton<ConnectorAuthorizations>();
        // A tool call may wait on a render or sample an event stream for two minutes: the proxy must outlast it.
        builder.Services.AddHttpClient("mcp", client => client.Timeout = TimeSpan.FromMinutes(5));

        builder.Services.AddMultiTenant<SynionTenantInfo>().WithConfigurationStore();
        builder.Services.AddHttpClient();
        // Who is on which view (Synion.Docs#99): an agent's calls are told to the Synchroniser's hub, and list-presence asks it.
        // Two seconds: the hub is in the cluster, and the director's page context waits on it every turn.
        builder.Services.AddHttpClient(HttpPresence.ClientName, client => client.Timeout = TimeSpan.FromSeconds(2));
        builder.Services.AddSingleton<IPresence, HttpPresence>();
        // The BEST events stream (Synion.Docs#100): the account's changes from the Synchroniser's change stream, a few per person.
        builder.Services.AddSingleton<IEventFeed, Api.Baas.Services.StreamEventFeed>();
        // A running job's readings (Sudio.Docs#144): followed on the Api's live hub while an account's events stream is open.
        builder.Services.AddSingleton<ILiveReadings>(sp => string.IsNullOrWhiteSpace(settings.LiveHubUrl) || string.IsNullOrWhiteSpace(settings.PlatformApiKey)
            ? new NoLiveReadings()
            : new Api.Baas.Services.LiveReadingsBridge(settings, sp.GetRequiredService<ILogger<Api.Baas.Services.LiveReadingsBridge>>()));
        builder.Services.AddSingleton<Api.Baas.Controllers.EventStreams>();

        builder.Services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = "ApiKey";
            options.DefaultChallengeScheme = "ApiKey";
        })
        .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>("ApiKey", null)
        .AddScheme<AuthenticationSchemeOptions, PlatformApiKeyAuthenticationHandler>("PlatformApiKey", null)
        // An administrator's agent key (Synion.Docs#93, slice 3): the platform tenant's route, the admin lane.
        .AddScheme<AuthenticationSchemeOptions, AdminKeyAuthenticationHandler>(AdminKeyAuthenticationHandler.SchemeName, null)
        // BEST 0.9.8 token exchange: inert until BestAuth.TokenSigningSecret is set.
        .AddScheme<AuthenticationSchemeOptions, BestTokenAuthenticationHandler>("BestToken", null)
        // A share link is a scope of its own (2026-09-17): /api/best/shares/{shareId} authenticates here and nowhere else.
        .AddScheme<AuthenticationSchemeOptions, GuestTokenAuthenticationHandler>(GuestTokenAuthenticationHandler.SchemeName, null)
        // The signed-in person's own session, for the studio assistant on the page (2026-09-25): the tenant surface only.
        .AddSession(builder.Configuration.GetSection("JwtSettings").Get<JwtSettings>() ?? new JwtSettings())
        // The admin lane (2026-10-11, Synion.Docs#93): an administrator's own session from the admin Hanko project, the platform
        // tenant's route only, the queries declared for the admin only. Inert on a host without AdminJwtSettings.
        .AddAdminSession(builder.Configuration.GetSection("AdminJwtSettings").Get<JwtSettings>() ?? new JwtSettings());

        builder.Services.AddAuthorization();
        builder.Services.AddHealthChecks();

        builder.Services.AddRateLimiter(options =>
        {
            var rl = settings.RateLimit;

            // Global: sliding window per CALLER, except the platform credential which gets its own bucket. The caller is the
            // account when the request proves one, else the IP. It was the IP alone until the hosted MCP endpoint
            // (2026-09-20): every connector user reaches /mcp from their assistant vendor's few addresses, and every call
            // best-mcp then makes here comes from ONE pod — per IP, all of them would share a single allowance.
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            {
                if (ctx.User.HasClaim("AuthType", "PlatformApiKey"))
                    return RateLimitPartition.GetSlidingWindowLimiter("platform",
                        _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PlatformGlobalPermitLimit, Window = TimeSpan.FromSeconds(rl.GlobalWindowSeconds), SegmentsPerWindow = 6 });
                // A guest's token names the account that shared the project: the guest is counted by its address, never on
                // that account's allowance.
                var account = ctx.User.HasClaim("AuthType", GuestTokenAuthenticationHandler.AuthType)
                    ? null
                    : ctx.User.FindFirst("TenantId")?.Value ?? ctx.Items[ConnectorTenantItem] as string;
                // An administrator's session (Synion.Docs#93) owns no account: its partition is the admin, never the admin site's one address.
                var admin = ctx.User.FindFirst("AdminId")?.Value;
                return RateLimitPartition.GetSlidingWindowLimiter(account is { Length: > 0 } ? $"tenant:{account}" : admin is { Length: > 0 } ? $"admin:{admin}" : ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.GlobalPermitLimit, Window = TimeSpan.FromSeconds(rl.GlobalWindowSeconds), SegmentsPerWindow = 6 });
            });

            // Write: partitioned BY CALLER (tenant claim, else IP) so one tenant cannot 429 everybody else.
            // A share is read by whoever holds the link: the partition is the SHARE and the reader's address, not a tenant, so
            // neither one noisy link nor one noisy reader of it spends another's allowance (the Api host has the same policy for
            // its /shared proxy); a token that proves no share is counted per address.
            options.AddPolicy("guest-read", httpContext =>
            {
                var share = httpContext.User.FindFirst("ShareId")?.Value;
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var key = !string.IsNullOrWhiteSpace(share) ? $"share:{share}|ip:{ip}" : $"ip:{ip}";
                return RateLimitPartition.GetSlidingWindowLimiter(key,
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.GuestReadPermitLimit, Window = TimeSpan.FromSeconds(rl.GuestReadWindowSeconds), SegmentsPerWindow = 6 });
            });
            options.AddPolicy("write", httpContext =>
            {
                var user = httpContext.User;
                if (user.HasClaim("AuthType", "PlatformApiKey"))
                    return RateLimitPartition.GetSlidingWindowLimiter("platform",
                        _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PlatformWritePermitLimit, Window = TimeSpan.FromSeconds(rl.WriteWindowSeconds), SegmentsPerWindow = 6 });
                var tenant = user.FindFirst("TenantId")?.Value ?? (user.FindFirst("AdminId")?.Value is { Length: > 0 } admin ? $"admin:{admin}" : null);
                var key = !string.IsNullOrWhiteSpace(tenant) ? $"tenant:{tenant}" : $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
                return RateLimitPartition.GetSlidingWindowLimiter(key,
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.WritePermitLimit, Window = TimeSpan.FromSeconds(rl.WriteWindowSeconds), SegmentsPerWindow = 6 });
            });

            // The anonymous public surface: per-IP, the strictest buckets on the host. Registrations are
            // cheap to us but must not be free to abuse; polling is bounded to the advertised interval.
            options.AddPolicy("public-write", httpContext =>
                RateLimitPartition.GetSlidingWindowLimiter($"public-write:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PublicWritePermitLimit, Window = TimeSpan.FromSeconds(rl.PublicWriteWindowSeconds), SegmentsPerWindow = 6 }));
            options.AddPolicy("public-read", httpContext =>
                RateLimitPartition.GetSlidingWindowLimiter($"public-read:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PublicReadPermitLimit, Window = TimeSpan.FromSeconds(rl.PublicReadWindowSeconds), SegmentsPerWindow = 6 }));

            options.OnRejected = async (ctx, ct) =>
            {
                ctx.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                ctx.HttpContext.Response.Headers.RetryAfter = ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                    ? ((int)retryAfter.TotalSeconds + 1).ToString()
                    : settings.RateLimit.GlobalWindowSeconds.ToString();
                await ctx.HttpContext.Response.WriteAsJsonAsync(BestError.From("RATE_LIMITED", "Too many requests. Please slow down."), ct);
            };
        });

        builder.Services.AddControllers(options =>
        {
            options.Filters.Add<TenantAuthorizationFilter>();
            options.Filters.Add<BestExceptionFilter>();
        });
        builder.Services.AddOpenApi();
        builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

        // TLS terminates at the ingress: honour X-Forwarded-Proto so the manifest advertises https://
        // endpoints, and X-Forwarded-For so per-IP limits see the real client.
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
        app.UseAuthentication();
        // UseAuthentication runs only the DEFAULT scheme (the tenant key). Try the platform scheme
        // explicitly so the rate-limiter partitions can see its claim.
        app.Use(async (context, next) =>
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                var platformAuth = await context.AuthenticateAsync("PlatformApiKey");
                if (platformAuth.Succeeded)
                    context.User = platformAuth.Principal;
                // The signed-in person's session (the studio assistant, 2026-09-25): every one of its calls comes from the Api
                // host's one address, so its partition must be the session's account, never the address.
                else if (await context.AuthenticateAsync(SessionAuthentication.SchemeName) is { Succeeded: true } session)
                    context.User = session.Principal;
                // An administrator's session (Synion.Docs#93): its partition is the admin, as the person's is their account.
                else if (await context.AuthenticateAsync(AdminSessionAuthentication.SchemeName) is { Succeeded: true } admin)
                    context.User = admin.Principal;
                else if (await context.AuthenticateAsync(AdminKeyAuthenticationHandler.SchemeName) is { Succeeded: true } adminKey)
                    context.User = adminKey.Principal;
                // A shared project's link (the BEST shared scope): its token, on the guest routes only, so guest-read's
                // partition sees the share (Synion.Docs#4). The handler checks the share once per request either way.
                else if (IsGuestRoute(context.Request.Path)
                         && await context.AuthenticateAsync(GuestTokenAuthenticationHandler.SchemeName) is { Succeeded: true } guest)
                    context.User = guest.Principal;
            }
            await next();
        });
        // A connector's Bearer names its account, and an account's own key (X-Api-Key, the credential block's mcp entry)
        // names it by the key's hash. Neither is verified here (the door does that, and a wrong one is a 401 the failure
        // throttle counts): it only decides whose allowance the call spends, so callers behind one egress never share one.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.Equals(Api.Baas.Controllers.ConnectorAuthController.McpPath, StringComparison.OrdinalIgnoreCase))
            {
                if (context.Request.Headers[AuthConstants.ApiKeyHeaderName].ToString() is { Length: > 0 } presentedKey)
                    context.Items[ConnectorTenantItem] = "key:" + AuthConstants.Sha256Hex(presentedKey)[..16];
                else if (context.Request.Headers.Authorization.ToString() is { Length: > 7 } header
                         && ConnectorAccessToken.TryParse(header[7..].Trim(), out var tenant, out _))
                    context.Items[ConnectorTenantItem] = tenant;
            }
            await next();
        });
        // AFTER routing and authentication: endpoint-scoped policies need the endpoint resolved, and
        // the partition key reads the caller's TenantId claim.
        app.UseRateLimiter();
        app.UseAuthorization();
        app.UseMiddleware<AuthFailThrottleMiddleware>();
        app.MapControllers();
        app.MapHealthChecks("/healthz");
        app.Run();
    }
}
