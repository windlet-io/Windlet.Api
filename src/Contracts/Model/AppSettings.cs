namespace Windlet.Contracts.Model;

public class AppSettings
{
    public SchemaSettings Schema { get; set; } = new();

    /// <summary>The host allow-list (gate 1). Deny by default.</summary>
    public BestToolPolicy BestToolPolicy { get; set; } = new();

    public RateLimitSettings RateLimit { get; set; } = new();

    /// <summary>The platform's own credential: process managers, operators and the fake node's script. Empty = the lane is dark.</summary>
    public string PlatformApiKey { get; set; } = string.Empty;

    /// <summary>The reserved, privileged tenant id the platform's own catalogue answers under. Never a Hanko user id. Its route is the admin lane's.</summary>
    public string PlatformTenantId { get; set; } = "platform-001";

    /// <summary>
    /// The fleet's account: the reserved tenant the platform's own nodes are onboarded on (Windlet.Ui#29), held by no person. Its route
    /// opens to its nodes' keys alone; the admin lane onboards, opens, closes and retires them.
    /// </summary>
    public string FleetTenantId { get; set; } = "fleet-001";

    /// <summary>How long a node's onboarding token works: its machine claims the onboarding within it, or the administrator starts it again.</summary>
    public int NodeOnboardingMinutes { get; set; } = 60;

    /// <summary>
    /// Where Windlet.Node's builds are released, its <c>latest</c> naming the build every node is wanted on (Windlet.Ui#34), as the installer
    /// reads it. Empty: no build is wanted, and report-readings answers none.
    /// </summary>
    public string NodeReleasesUrl { get; set; } = "https://erske.upcloudobjects.com/windlet-releases/windlet-node";

    /// <summary>
    /// Where windlet-node's builds are released, its <c>latest</c> naming the build a member on contract 3 is wanted on, as windlet-node's
    /// <c>install-member.sh</c> reads it (Windlet.Ui#284). Empty: no build is wanted of a member.
    /// </summary>
    public string MemberReleasesUrl { get; set; } = "https://github.com/windlet-io/Windlet.Node/releases/latest/download";

    /// <summary>The people's Hanko project.</summary>
    public JwtSettings JwtSettings { get; set; } = new();

    /// <summary>
    /// The administrators' Hanko project. Who is an administrator is every person of it, which takes no sign-up: their session, and
    /// their agents' admin keys, open the admin lane on the platform tenant's route. In production it is a project of its own; on the
    /// local testbed it is the people's, so every local person is an administrator too. Empty = no admin lane.
    /// </summary>
    public JwtSettings AdminJwtSettings { get; set; } = new();

    public bool HasAdministrators => !string.IsNullOrWhiteSpace(AdminJwtSettings.Issuer);

    /// <summary>The site people use (the UI). The manifest's page for people points there.</summary>
    public string SiteUrl { get; set; } = "https://windlet.io";

    /// <summary>A documentation page for agents and people; empty = none advertised.</summary>
    public string DocumentationUrl { get; set; } = string.Empty;

    /// <summary>The broker Windlet.Accounting takes its commands from (amqp://...). Empty = no account command can be sent.</summary>
    public string BUS_LINK { get; set; } = string.Empty;
    /// <summary>Windlet.Accounting's queue.</summary>
    public string AccountingQueue { get; set; } = "sbq-windlet-accounting";
    /// <summary>Windlet.Market's queue: the orders and the nodes.</summary>
    public string MarketQueue { get; set; } = "sbq-windlet-market";
    /// <summary>Windlet.Memorising's queue (Windlet.Ui#277): a workspace's memories of the issues its agents work.</summary>
    public string MemorisingQueue { get; set; } = "sbq-windlet-memorising";

    /// <summary>The menu the platform sells from, a JSON file beside the host.</summary>
    public string MenuPath { get; set; } = "menu.json";
    /// <summary>The stacks the platform keeps in its registry (Windlet.Ui#53), a JSON file beside the host.</summary>
    public string StacksPath { get; set; } = "stacks.json";
    /// <summary>The spending cap get-usage shows for every account, in the menu's currency, until an account's own cap is a fact.</summary>
    public double SpendingCapAmount { get; set; } = 50;

    /// <summary>The Elasticsearch Windlet.Synchroniser folds the facts into, and the one index it keeps them in.</summary>
    public string ElasticSearch_Link { get; set; } = string.Empty;
    public string ElasticSearchUsername { get; set; } = string.Empty;
    public string ElasticSearchPassword { get; set; } = string.Empty;
    public string LogStore_Link { get; set; } = string.Empty;
    public string LogStoreUsername { get; set; } = string.Empty;
    public string LogStorePassword { get; set; } = string.Empty;
    public string LogStoreCaPath { get; set; } = string.Empty;
    public string LogStream { get; set; } = "logs-windlet";
    public string PlatformElasticSearchIndex { get; set; } = "windlet-platform";
    /// <summary>
    /// The telemetry store, apart from the read models: what Windlet.Telemetry keeps (each node's latest readings and its pulse,
    /// the readings history, the jobs' logs). Empty, the read models' store above is read for them, as before the two were split.
    /// </summary>
    public string TelemetryElastic_Link { get; set; } = string.Empty;
    public string TelemetryElasticUsername { get; set; } = string.Empty;
    public string TelemetryElasticPassword { get; set; } = string.Empty;
    /// <summary>Windlet.Telemetry's index: each node's latest readings, and its own pulse.</summary>
    public string TelemetryElasticSearchIndex { get; set; } = "windlet-telemetry";
    /// <summary>Windlet.Telemetry's data stream of each device's readings over time: get-job-stats reads it.</summary>
    public string ReadingsHistoryStream { get; set; } = "windlet-readings-history";
    /// <summary>Windlet.Telemetry's data stream of the jobs' logs: get-job-logs reads it.</summary>
    public string LogsStream { get; set; } = "windlet-logs";
    /// <summary>How long Windlet.Telemetry keeps a job's logs, in days (its LOGS_DAYS): get-job-logs says until when.</summary>
    public int LogsDays { get; set; } = 7;
    /// <summary>Windlet.Telemetry's data stream of the jobs' windlet-training/1 lines, kept past their logs: get-job-training reads it.</summary>
    public string TrainingStream { get; set; } = "windlet-training";
    /// <summary>The fan-out exchange a job's logs are published to, for Windlet.Telemetry to keep: apart from the readings.</summary>
    public string LogsExchange { get; set; } = "windlet-logs";
    /// <summary>The direct exchange the log collector publishes a copy of the platform's own log lines to, as OTLP JSON, beside the log
    /// store (Windlet.Ui#161): the API declares it, binds a queue of each host's own and tells the lines to the admin lane's streams. Empty = none read.</summary>
    public string PlatformLogsExchange { get; set; } = "windlet-platform-logs";
    /// <summary>The routing key the collector publishes the platform's lines under: its RabbitMQ exporter's own for logs.</summary>
    public string PlatformLogsRoutingKey { get; set; } = "otlp_logs";
    /// <summary>The fan-out exchange an agent key's use is published to, for Windlet.Telemetry to keep (its KEY_USES_EXCHANGE).</summary>
    public string KeyUsesExchange { get; set; } = "windlet-key-uses";
    /// <summary>Windlet.Telemetry's data stream of agent keys' uses: get-account reads it.</summary>
    public string KeyUsesStream { get; set; } = "windlet-key-uses";
    /// <summary>The most a key's use is told, once for a key in this many seconds: the lag get-account's last_used_at states.</summary>
    public int KeyUseSeconds { get; set; } = 60;
    /// <summary>The most get-account waits for its keys' last uses before it answers without them.</summary>
    public int KeyUsesReadSeconds { get; set; } = 2;
    /// <summary>The fan-out exchange a node's readings are published to, for Windlet.Telemetry (and any other reader) to consume.</summary>
    public string ReadingsExchange { get; set; } = "windlet-readings";
    /// <summary>How often this host's pulse goes on the readings exchange: a reader counts a node's silence only while it is fresh.</summary>
    public int EdgePulseSeconds { get; set; } = 10;

    /// <summary>
    /// How long a door waits for a command sent to Windlet.Accounting to show in the store before it answers: the registration
    /// a device code redeems, the key the token endpoint issues, the account a first sign-in opens. Past it, 503.
    /// </summary>
    public double SettleSeconds { get; set; } = 20;

    public BestAuthSettings BestAuth { get; set; } = new();
    public OnboardingSettings Onboarding { get; set; } = new();
    public RegistrySettings Registry { get; set; } = new();
    public GatewaySettings Gateway { get; set; } = new();
    public StorageSettings Storage { get; set; } = new();
    public PaymentsSettings Payments { get; set; } = new();
    public SiteAnalyticsSettings SiteAnalytics { get; set; } = new();
    public ConsoleSettings Console { get; set; } = new();
    public DirectorySignInSettings DirectorySignIn { get; set; } = new();
}

/// <summary>
/// Windlet's own app at Microsoft and client at Google (Windlet.Ui#41), one for every company: a provider with no client id or secret is not
/// offered. The sign-in comes back to <see cref="AppSettings.SiteUrl"/>'s <c>/signin/callback</c>, the one address registered at both.
/// </summary>
public class DirectorySignInSettings
{
    public DirectoryClientSettings Microsoft { get; set; } = new();
    public DirectoryClientSettings Google { get; set; } = new();
    /// <summary>How long a directory's session lasts: someone their company turned off is out of the workspace within it.</summary>
    public int SessionHours { get; set; } = 12;
}

public class DirectoryClientSettings
{
    public string ClientId { get; set; } = string.Empty;
    /// <summary>From the environment or the host's user secrets, never a file.</summary>
    public string ClientSecret { get; set; } = string.Empty;
}

public class ConsoleSettings
{
    /// <summary>The model provider's key, from the environment or the host's user secrets, never a file. Empty = the Console runs only for a person with their own key.</summary>
    public string OpenAiApiKey { get; set; } = string.Empty;
    /// <summary>Reads a person's own key back (32 bytes, base64): Windlet.Accounting's ENCRYPTION_KEY. Empty = no such key is taken or read.</summary>
    public string EncryptionKey { get; set; } = string.Empty;
    /// <summary>The BEST root as this host reaches itself: every tool call is an ordinary call on it, as the person.</summary>
    public string BestBaseUrl { get; set; } = "http://localhost:8080/api/best";
    public int MaxStepsPerTurn { get; set; } = 20;
    /// <summary>The most of a tool's answer the model reads, and the most the page keeps for the next turn.</summary>
    public int MaxAnswerChars { get; set; } = 40_000;
    public int KeptAnswerChars { get; set; } = 8_000;
}

public class SchemaSettings
{
    public string File { get; set; } = "schema.json";
    public string PathRoot { get; set; } = "Schemas";
    public string References { get; set; } = "refs";
}

/// <summary>The BEST 0.9.8 token exchange: an account's key for a short-lived read-only token. Inert while the secret is empty.</summary>
public class BestAuthSettings
{
    public string TokenSigningSecret { get; set; } = string.Empty;
    public int TokenTtlSeconds { get; set; } = 600;
}

/// <summary>
/// The account's image registry (Windlet.Ui#44): an OCI registry an account pushes its images to under its own id, logging in with its
/// key. This host issues the registry's tokens (Docker token authentication). Inert while the signing key is empty.
/// </summary>
/// <summary>Windlet.Gateway, the relay that answers an order's port (Windlet.Ui#104): what the edge writes on an order that asks for one, and tells a node to tunnel to.</summary>
public class GatewaySettings
{
    /// <summary>The gateway's domain as a URL, such as https://run.synion.io. Empty: the platform serves no port, and an order that asks for one is refused.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Whether the platform serves a port at all.</summary>
    public bool Serves => Address is not null;

    /// <summary>The address the gateway answers an order at: its id as the first label of the gateway's domain.</summary>
    public string Endpoint(string order) => At(order);

    /// <summary>The address a node holds its tunnel to; null when the platform serves no port.</summary>
    public string? Tunnel => Serves ? At("tunnel") : null;

    private Uri? Address => Uri.TryCreate(Url, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" ? url : null;

    private string At(string label) => $"{Address!.Scheme}://{label}.{Address.Authority}";
}

public class RegistrySettings
{
    /// <summary>The registry's host, and the service its tokens are for.</summary>
    public string Host { get; set; } = "registry.windlet.io";
    /// <summary>The issuer the registry trusts (its <c>auth.token.issuer</c>).</summary>
    public string Issuer { get; set; } = "windlet.io";
    /// <summary>The file of the P-256 key the tokens are signed with (PEM, a sealed secret mounted on the cluster); the registry trusts its public half by its RFC 7638 thumbprint. Empty = no registry.</summary>
    public string SigningKeyFile { get; set; } = string.Empty;
    /// <summary>How long a token works; a client asks for another when it runs out.</summary>
    public int TokenSeconds { get; set; } = 900;
    /// <summary>How long a node's pull token works: as long as a node allows a pull to run by default (its WINDLET_PULL_LONGEST), since the engine asks the registry for each layer as it starts that layer and cannot ask for a new token, and a pull it gives up it starts again from nothing.</summary>
    public int NodePullTokenSeconds { get; set; } = 6 * 60 * 60;
    /// <summary>When the registry deletes the untagged images and the layers no tagged image uses, said to accounts as it reads.</summary>
    public string CleanUp { get; set; } = "every Sunday from 03:30 UTC, for a few minutes";

    public bool Enabled => !string.IsNullOrWhiteSpace(SigningKeyFile);
}

/// <summary>
/// The account's object storage (Windlet.Ui#49): an S3 bucket the API alone holds the credential of. The endpoint, the bucket and the
/// credential are this host's configuration, sealed in production, never a platform setting. Inert while the endpoint is empty.
/// </summary>
public class StorageSettings
{
    public string Endpoint { get; set; } = string.Empty;
    public string Bucket { get; set; } = string.Empty;
    public string Region { get; set; } = "us-east-1";
    public string AccessKey { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public bool PathStyle { get; set; } = true;
    public int AbortAfterHours { get; set; } = 24;
    public int SweepMinutes { get; set; } = 30;
    public bool CreateBucket { get; set; }

    public bool Enabled => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(Bucket);
}

/// <summary>
/// Buying cash (Windlet.Ui#96): the payment provider's restricted key and the secret its webhook is signed with, this host's alone and sealed in production, never a
/// platform setting. Inert while the key is empty: the payment commands leave the allow-list and the webhook's route answers nothing.
/// </summary>
public class PaymentsSettings
{
    /// <summary>Writes Checkout Sessions, the Customer Portal's sessions and Customers. Windlet.Accounting holds its own, for refunds.</summary>
    public string ApiKey { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;
    /// <summary>The provider adds tax on top at purchase; off only for an account the provider's tax is not set up on.</summary>
    public bool AutomaticTax { get; set; } = true;
    /// <summary>What the payment page and the invoice call what is bought.</summary>
    public string ProductName { get; set; } = "Windlet cash";

    public bool Enabled => !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>Why this host must not start: a key whose webhook could not be verified, or a live key on a development host. Null when it may.</summary>
    public string? Refusal(bool development)
    {
        if (!Enabled) return null;
        if (string.IsNullOrWhiteSpace(WebhookSecret)) return "Payments:ApiKey is set without Payments:WebhookSecret: every payment notification would go unverified.";
        return development && !ApiKey.Contains("_test_", StringComparison.Ordinal) ? "Payments:ApiKey: a development host takes a test-mode key alone." : null;
    }
}

/// <summary>
/// windlet.io's visitor statistics (Windlet.Ui#197): the GA4 property and a service account's key with Viewer on it, this host's alone and
/// sealed in production, never a platform setting. Inert while either is empty: get-site-analytics is then off the catalogue.
/// </summary>
public class SiteAnalyticsSettings
{
    public string PropertyId { get; set; } = string.Empty;
    public string ServiceAccountJson { get; set; } = string.Empty;

    public bool Enabled => !string.IsNullOrWhiteSpace(PropertyId) && !string.IsNullOrWhiteSpace(ServiceAccountJson);
}

/// <summary>Agent registration (RFC 8628): the page the person approves on, how long a code lives, how fast an agent may poll.</summary>
public class OnboardingSettings
{
    public string VerificationUri { get; set; } = "https://windlet.io/activate";
    /// <summary>Where an administrator approves their own agent: the admin app's activation page.</summary>
    public string AdminVerificationUri { get; set; } = "https://admin.windlet.io/activate";
    public int RegistrationTtlMinutes { get; set; } = 15;
    public int PollIntervalSeconds { get; set; } = 5;
    public string TermsUrl { get; set; } = "https://windlet.io/terms";
    public string PrivacyUrl { get; set; } = "https://windlet.io/privacy";
}

public class RateLimitSettings
{
    public int GlobalPermitLimit { get; set; } = 120;
    public int GlobalWindowSeconds { get; set; } = 60;
    public int PlatformGlobalPermitLimit { get; set; } = 6000;
    /// <summary>One node per global window, apart from its siblings and its account's people and agents: over five times what a node at its cadence sends (about 45 a minute).</summary>
    public int NodePermitLimit { get; set; } = 240;
    /// <summary>All of one account's nodes together per global window, on top of each node's own NodePermitLimit.</summary>
    public int AccountNodesPermitLimit { get; set; } = 2400;
    public int WritePermitLimit { get; set; } = 120;
    public int WriteWindowSeconds { get; set; } = 60;
    public int PlatformWritePermitLimit { get; set; } = 10000;
    public int AuthFailPermitLimit { get; set; } = 10;
    public int AuthFailWindowSeconds { get; set; } = 60;
    /// <summary>The anonymous surface's writes (registrations) per address per window: the strictest bucket on the host.</summary>
    public int PublicWritePermitLimit { get; set; } = 5;
    public int PublicWriteWindowSeconds { get; set; } = 3600;
    public int PublicReadPermitLimit { get; set; } = 60;
    public int PublicReadWindowSeconds { get; set; } = 60;
}

/// <summary>Hanko: the project that signs the people's sessions. Empty issuer = no sessions on this host.</summary>
public class JwtSettings
{
    public string Issuer { get; set; } = string.Empty;
    /// <summary>Every audience a session may carry, comma-separated.</summary>
    public string Audience { get; set; } = string.Empty;
    public string JwksEndpoint { get; set; } = string.Empty;
}
