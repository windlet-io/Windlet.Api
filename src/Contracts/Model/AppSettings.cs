namespace Windlet.Contracts.Model;

public class AppSettings
{
    public SchemaSettings Schema { get; set; } = new();

    /// <summary>The host allow-list (gate 1). Deny by default.</summary>
    public BestToolPolicy BestToolPolicy { get; set; } = new();

    public RateLimitSettings RateLimit { get; set; } = new();

    /// <summary>The platform's own credential: process managers, operators and the fake node's script. Empty = the lane is dark.</summary>
    public string PlatformApiKey { get; set; } = string.Empty;

    /// <summary>The reserved, privileged tenant id the platform's own catalogue answers under. Never a Hanko user id.</summary>
    public string PlatformTenantId { get; set; } = "platform-001";

    /// <summary>The site people use (the UI). The manifest's page for people points there.</summary>
    public string SiteUrl { get; set; } = "https://windlet.io";

    /// <summary>A documentation page for agents and people; empty = none advertised.</summary>
    public string DocumentationUrl { get; set; } = string.Empty;

    /// <summary>The broker Windlet.Accounting takes its commands from (amqp://...). Empty = no account command can be sent.</summary>
    public string BUS_LINK { get; set; } = string.Empty;
    /// <summary>Windlet.Accounting's queue.</summary>
    public string AccountingQueue { get; set; } = "sbq-windlet-accounting";

    /// <summary>The Elasticsearch Windlet.Synchroniser folds the facts into, and the one index it keeps them in.</summary>
    public string ElasticSearch_Link { get; set; } = string.Empty;
    public string ElasticSearchUsername { get; set; } = string.Empty;
    public string ElasticSearchPassword { get; set; } = string.Empty;
    public string PlatformElasticSearchIndex { get; set; } = "windlet-platform";

    /// <summary>
    /// How long a door waits for a command sent to Windlet.Accounting to show in the store before it answers: the registration
    /// a device code redeems, the key the token endpoint issues, the account a first sign-in opens. Past it, 503.
    /// </summary>
    public double SettleSeconds { get; set; } = 20;

    public BestAuthSettings BestAuth { get; set; } = new();
    public OnboardingSettings Onboarding { get; set; } = new();
    public FakeSettings Fake { get; set; } = new();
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

/// <summary>Agent registration (RFC 8628): the page the person approves on, how long a code lives, how fast an agent may poll.</summary>
public class OnboardingSettings
{
    public string VerificationUri { get; set; } = "https://windlet.io/activate";
    public int RegistrationTtlMinutes { get; set; } = 15;
    public int PollIntervalSeconds { get; set; } = 5;
    public string TermsUrl { get; set; } = "https://windlet.io/terms";
    public string PrivacyUrl { get; set; } = "https://windlet.io/privacy";
}

/// <summary>The in-memory platform the spike serves from: how fast a simulated order advances, when a silent node is lost, the cap it shows.</summary>
public class FakeSettings
{
    /// <summary>The menu the platform sells from, a JSON file beside the host.</summary>
    public string MenuPath { get; set; } = "menu.json";
    /// <summary>How often the market looks at its orders and nodes.</summary>
    public int TickMilliseconds { get; set; } = 250;
    /// <summary>A queued order with no real node to take it is placed on the platform's simulated capacity after this long.</summary>
    public double PlaceAfterSeconds { get; set; } = 1;
    /// <summary>Each step of a simulated run (pulling, pulled, started) takes this long.</summary>
    public double StepSeconds { get; set; } = 2;
    /// <summary>A simulated job runs this long before it finishes (or its deadline, when shorter).</summary>
    public double JobSeconds { get; set; } = 15;
    /// <summary>A node whose readings are older than this is lost: its orders fail, and NodeStateChanged says so.</summary>
    public double NodeSilenceSeconds { get; set; } = 90;
    /// <summary>The spending cap get-usage shows for every account, in the menu's currency.</summary>
    public double CapAmount { get; set; } = 50;
}

public class RateLimitSettings
{
    public int GlobalPermitLimit { get; set; } = 120;
    public int GlobalWindowSeconds { get; set; } = 60;
    public int PlatformGlobalPermitLimit { get; set; } = 6000;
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
