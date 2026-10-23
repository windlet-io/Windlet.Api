namespace Contracts.Model;

public class AppSettings
{
    public Schema Schema { get; set; } = new()
    {
        File = "schema.json",
        PathRoot = "Schemas",
        References = "refs"
    };

    /// <summary>
    /// How long the studio keeps what nothing points at, from retention.json — ONE document, shared with the janitor
    /// that acts on it, so the date a person is shown is the date that happens.
    /// </summary>
    public Composing.RetentionPolicy Retention { get; set; } = new();

    /// <summary>
    /// The studio's voices, from voices.json — ONE document, shared with Synion.Generator by a single ConfigMap in
    /// production. The edge publishes these into the narrate-script schema and refuses anything else; it never keeps
    /// a list of its own, so the enum an agent reads cannot drift from what the component can actually speak.
    /// </summary>
    public List<VoiceEntry> Voices { get; set; } = [];

    /// <summary>
    /// The studio's features, from features.json (2026-10-06): ONE document, a single ConfigMap in production mounted into both
    /// hosts. What each feature does, its commands, its provider and model, the key that pays for it and the account's settings
    /// for it. Read through Services.FeatureCatalogue, which falls back to the shipped copy when a host bound none.
    /// </summary>
    public List<FeatureEntry> Features { get; set; } = [];

    /// <summary>The model providers an account can bring its own key for: the same document's ModelProviders (2026-10-06).</summary>
    public List<ModelProviderEntry> ModelProviders { get; set; } = [];

    /// <summary>
    /// Command allow-list for the BEST surface (Api.Baas). Deny-by-default when Enforce (the code
    /// default) — hosts that don't bind the section (Api) simply never consult it.
    /// </summary>
    public BestToolPolicy BestToolPolicy { get; set; } = new();

    /// <summary>
    /// THE read model: one index per tenant ({tenantId}-{index}) holding every entity of the studio — Project, Asset, Script,
    /// Session, UserProfile — told apart by docType (the Synchroniser's multi-entity pattern). Registrations (no tenant until
    /// approved) live in the platform tenant's partition ({PlatformTenantId}-{index}). Written ONLY by Synion.Synchroniser.
    /// </summary>
    public string PlatformElasticSearchIndex { get; set; } = "platform-dev";

    public string ElasticSearch_Link { get; set; } = string.Empty;
    public string ElasticSearchUsername { get; set; } = string.Empty;
    public string ElasticSearchPassword { get; set; } = string.Empty;

    /// <summary>
    /// The studio's object storage, READ side only: the API mints short-lived signed GET URLs for ready
    /// assets at query time (the upload rule in reverse). No keys bound = no download URLs, never an error.
    /// </summary>
    public ObjectStorageSettings ObjectStorage { get; set; } = new();

    /// <summary>Shared with Synion.Renderer: a provider callback carries token = HMAC-SHA256(RenderSecret, "tenant:render").</summary>
    public WebhookSettings Webhooks { get; set; } = new();

    public RateLimitSettings RateLimit { get; set; } = new();
    public string PlatformApiKey { get; set; } = string.Empty;

    /// <summary>The Synchroniser inside the cluster (Synion.Docs#99): who is on which view is read there and an agent's calls are
    /// told there, with <see cref="PlatformApiKey"/>. Unset = nobody is shown present.</summary>
    public string SynchroniserUrl { get; set; } = string.Empty;

    /// <summary>The Api's live hub inside the cluster (Sudio.Docs#144): the BaaS follows an account's readings there, with
    /// <see cref="PlatformApiKey"/>, for its agents' events stream. Unset = the stream carries the stored changes alone.</summary>
    public string LiveHubUrl { get; set; } = string.Empty;

    /// <summary>The broker holding the Synchroniser's change stream (synion-changes), read by the BEST events stream (Synion.Docs#100).
    /// Unset = the events stream answers 503.</summary>
    public string BusLink { get; set; } = string.Empty;

    /// <summary>
    /// Reserved, privileged tenant ID representing the platform's own administrative context.
    /// Requests to /api/best/tenants/{this} are served the platform-owned / cross-tenant query
    /// catalogue. Per the BEST discovery spec the platform is just one more tenant — distinguished
    /// only by its (privileged) capability surface. Sourced from the shared, flat PLATFORM_TENANT_ID
    /// key, read in Program.cs (Contracts stays free of a config-binding dependency).
    /// </summary>
    public string PlatformTenantId { get; set; } = "platform-001";

    /// <summary>
    /// Optional URL to human-readable docs telling a caller how to obtain an API key + their tenant
    /// id. When set, it is emitted as <c>authentication.docs</c> in BOTH discovery manifests.
    /// </summary>
    public string AuthenticationDocsUrl { get; set; } = string.Empty;
    /// <summary>The human-and-agent documentation of the studio (the site's /docs: HTML for a browser, Markdown for an agent's fetch); advertised on every manifest when set.</summary>
    public string DocumentationUrl { get; set; } = string.Empty;

    /// <summary>
    /// The human's site (the reporting UI). Queries mint links into it — get-project's pageUrl — so an
    /// agent can hand the person it works for "here is the project page". Dev: the UI on :5173.
    /// </summary>
    public string SiteUrl { get; set; } = "https://sudio.io";

    public BestAuthSettings BestAuth { get; set; } = new();
    public OnboardingSettings Onboarding { get; set; } = new();
    public ConnectorSettings Connector { get; set; } = new();
    /// <summary>Sharing a project with a guest by link (2026-09-15): the guest token's secret and the bounds a share keeps.</summary>
    public SharingSettings Sharing { get; set; } = new();
    /// <summary>Transcribing an asset (2026-09-16): the bounds that keep the per-minute bill sane. Defaults in code; no ConfigMap entry needed.</summary>
    public TranscribingSettings Transcribing { get; set; } = new();
    /// <summary>Rendering (2026-09-25): how long a render waits for a change just sent to reach its production. Defaults in code; no ConfigMap entry needed.</summary>
    public RenderingSettings Rendering { get; set; } = new();

    /// <summary>The studio assistant on the page (2026-09-25): the model it thinks with and the BEST surface it acts through.</summary>
    public AssistantSettings Assistant { get; set; } = new();

    /// <summary>The secret guest links are signed with: the sharing lane's own, else the BEST exchange's. Both hosts must hold the same value — the BaaS mints links, the Api validates them.</summary>
    public string SharingSigningSecret => !string.IsNullOrWhiteSpace(Sharing.TokenSigningSecret) ? Sharing.TokenSigningSecret : BestAuth.TokenSigningSecret;
    /// <summary>No secret = the lane is off everywhere: share-project is refused at the edge, list-shares mints no link, a guest token never validates.</summary>
    public bool SharingEnabled => !string.IsNullOrWhiteSpace(SharingSigningSecret);
    /// <summary>Publishing renders to YouTube (2026-09-10): the Google OAuth client the person consents to. No ClientId = the lane is off everywhere (commands hidden, profile says nothing, edge refuses).</summary>
    public YouTubeSettings YouTube { get; set; } = new();
}

/// <summary>
/// The Google OAuth client for YouTube publishing (design: docs/youtube-publishing-design.md). The Api host holds the secret and completes
/// the consent; the BaaS host needs only the id (to know the lane is on) and the defaults. Synion.Publisher holds the same pair to refresh.
/// </summary>
public class YouTubeSettings
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    /// <summary>Signs the consent round trip's state (falls back to the client secret).</summary>
    public string StateSecret { get; set; } = string.Empty;
    /// <summary>The site's callback page, registered on the Google client EXACTLY (prod: https://sudio.io/integrations/youtube/callback).</summary>
    public string RedirectUri { get; set; } = "https://sudio.io/integrations/youtube/callback";
    public string Scopes { get; set; } = "https://www.googleapis.com/auth/youtube.upload https://www.googleapis.com/auth/youtube.readonly";
    public string AuthEndpoint { get; set; } = "https://accounts.google.com/o/oauth2/v2/auth";
    public string TokenEndpoint { get; set; } = "https://oauth2.googleapis.com/token";
    public string ChannelsEndpoint { get; set; } = "https://www.googleapis.com/youtube/v3/channels";
    /// <summary>What a publication uses before the account set its own defaults: the cautious pair.</summary>
    public string DefaultPrivacy { get; set; } = "private";
    public string DefaultCategoryId { get; set; } = "28";
    public bool Enabled => !string.IsNullOrWhiteSpace(ClientId);
    public bool CanExchange => Enabled && !string.IsNullOrWhiteSpace(ClientSecret);
}

/// <summary>
/// The BEST 0.9.8 token exchange (RFC 6749 client_credentials) for header-constrained clients.
/// A caller that cannot set headers POSTs its long-lived tenant API key as form credentials and
/// receives a short-lived, READ-ONLY token it may carry as an access_token query parameter
/// (RFC 6750 §2.3). Ships dark: an empty TokenSigningSecret disables the exchange endpoint and
/// omits authentication.tokenUrl from the discovery manifests.
/// </summary>
public class BestAuthSettings
{
    /// <summary>HMAC-SHA256 signing secret for issued tokens. Stateless validation, so every
    /// replica must share the value. Empty → the whole exchange lane is off.</summary>
    public string TokenSigningSecret { get; set; } = string.Empty;

    /// <summary>Lifetime of an issued token. Short by design.</summary>
    public int TokenTtlSeconds { get; set; } = 600;
}

/// <summary>
/// The hosted MCP endpoint (https://synion.io/mcp): a person pastes ONE url into their assistant's connector settings and
/// signs in with the browser - no Node, no JSON file, no key to copy. The edge is the OAuth front (authorization code +
/// PKCE over the same registration the device flow uses) and proxies an authorised call to a generic best-mcp running
/// beside it. Empty <see cref="Upstream"/> = the whole lane is off and none of its routes exist.
/// </summary>
public class ConnectorSettings
{
    /// <summary>The best-mcp HTTP endpoint inside the cluster, e.g. http://synion-mcp:3000/mcp. Never routed from outside.</summary>
    public string Upstream { get; set; } = string.Empty;
    /// <summary>How long an authorization code lives between the redirect and the token exchange.</summary>
    public int CodeTtlSeconds { get; set; } = 300;
    public bool Enabled => !string.IsNullOrWhiteSpace(Upstream);
}

/// <summary>
/// Agent self-onboarding: the device-authorization flow on the anonymous
/// public tenant. The human side is the web UI's /activate page; these are the facts the API tells
/// agents and the bounds it enforces.
/// </summary>
public class OnboardingSettings
{
    /// <summary>Where the human approves the agent (the web UI's activation page).</summary>
    public string VerificationUri { get; set; } = "https://sudio.io/activate";
    /// <summary>Where an ADMINISTRATOR approves their own agent (the admin site's agents page, Synion.Docs#93).</summary>
    public string AdminVerificationUri { get; set; } = "https://admin.sudio.io/dashboard/agents";
    public int RegistrationTtlMinutes { get; set; } = 15;
    /// <summary>Minimum seconds between an agent's polls (RFC 8628 interval).</summary>
    public int PollIntervalSeconds { get; set; } = 5;
    public string TermsUrl { get; set; } = "https://sudio.io/terms-of-service";
    public string PrivacyUrl { get; set; } = "https://sudio.io/privacy-notice";
    /// <summary>The licence a self-onboarded account starts on (what get-onboarding-info quotes).</summary>
    public string DefaultLicense { get; set; } = "Beta";
}

/// <summary>
/// Sharing a project read-only with a guest (2026-09-15). The guest credential is a STATELESS signed token minted at
/// read time for the owner only (list-shares.link) — nothing is stored — and validated on the Api host against the
/// Share document (live, unexpired, the same project). Ships dark like the token exchange: an empty secret (and no
/// BestAuth fallback) turns the lane off.
/// </summary>
public class SharingSettings
{
    /// <summary>HMAC-SHA256 secret for guest tokens; falls back to BestAuth.TokenSigningSecret when empty.</summary>
    public string TokenSigningSecret { get; set; } = string.Empty;
    /// <summary>How long a share lives when the caller says nothing.</summary>
    public int DefaultTtlDays { get; set; } = 30;
    /// <summary>The longest a share may live; a longer TtlDays is refused at the edge.</summary>
    public int MaxTtlDays { get; set; } = 365;
    /// <summary>Share links one account may create in a rolling 24 hours (revoked ones do not count).</summary>
    public int MaxSharesPerDay { get; set; } = 20;
    /// <summary>The most emails an account sends share links with in a day (send-share, Sudio.Docs#8): each one is an email from Sudio's own address to any address the person names.</summary>
    public int MaxSendsPerDay { get; set; } = 20;
    /// <summary>
    /// How long the signed file, poster and subtitle URLs behind a video link live (2026-10-01). A page already playing keeps
    /// its file this long after the link is stopped; the players ask the stable URL again when it lapses mid-play. A storyboard
    /// link's panel pictures (2026-10-04) live as long: a board left open on a page keeps its pictures.
    /// </summary>
    public int VideoUrlTtlMinutes { get; set; } = 120;
}

/// <summary>The edge's frugality on transcribe-asset: the bill is per audio minute, so the ceiling and the cap live here, not in the component.</summary>
public class TranscribingSettings
{
    /// <summary>Audio longer than this (when the read model knows the length) is refused at the edge; the Generator checks it again from ffprobe.</summary>
    public int MaxMinutes { get; set; } = 120;
    /// <summary>Transcripts one account may ask for in a rolling 24 hours.</summary>
    public int MaxPerDay { get; set; } = 20;
}

/// <summary>
/// render-production reads the production a moment behind the commands that change it (2026-09-25). When the production still reads
/// exactly as its newest render was cut, the edge re-reads it for up to <see cref="SettleMs"/> before concluding that the render would
/// repeat that one.
/// </summary>
public class RenderingSettings
{
    public int SettleMs { get; set; } = 5000;
    public int SettlePollMs { get; set; } = 500;
}

/// <summary>
/// The studio assistant on the page (2026-09-25): a signed-in person's own assistant, run here instead of on their machine. It
/// acts as them through the BaaS's BEST surface, with the credential they called with, so every gate a local assistant meets
/// applies to it unchanged.
/// </summary>
public class AssistantSettings
{
    /// <summary>The model provider's key. Empty = the assistant is off, and the page's panel says so.</summary>
    public string OpenAiApiKey { get; set; } = string.Empty;
    /// <summary>
    /// DECRYPT-ONLY (2026-10-06, Synion.Docs#1): the ENCRYPTION_KEY Synion.Accounting encrypts an account's own provider keys with,
    /// the same the components hold, so the director can run on the account's own OpenAI key. Empty = it always runs on the
    /// platform's key and says so when the account has its own. Never logged, never served.
    /// </summary>
    public string EncryptionKey { get; set; } = string.Empty;
    /// <summary>
    /// The director's model only for a host whose features document lists none for it (2026-10-21, the owner: never a model written in
    /// code). The document's director entry decides: its cheapest model is the platform's, and the others are what an account with its own
    /// key may choose. Empty = the document alone.
    /// </summary>
    public string Model { get; set; } = string.Empty;
    /// <summary>The BaaS's BEST root as this host reaches it: every tool call is an ordinary BEST call through the BaaS's gates.</summary>
    public string BestBaseUrl { get; set; } = "http://localhost:5164/api/best";
    /// <summary>Tool calls in one turn before the assistant stops and says so; the person says "go on" to continue.</summary>
    public int MaxStepsPerTurn { get; set; } = 40;
    /// <summary>
    /// The longest one model call may stay silent — no streamed update — before the turn gives up on it and says so (2026-10-05: a
    /// hung call held a turn for 11 minutes with nothing said, until the person pressed Stop). This clock, and only this one, restarts
    /// with every update, so an answer that keeps coming is not cut by it; <see cref="ModelCallSeconds"/> still bounds the whole call.
    /// </summary>
    public int ModelSilenceSeconds { get; set; } = 90;
    /// <summary>The longest one model call may run in all, updates or not: an absolute cap that no update restarts.</summary>
    public int ModelCallSeconds { get; set; } = 300;
    /// <summary>Turns a person can have in a day on this host (a model call costs money): a cost guard kept in memory, so it
    /// restarts with the process, not an account's quota.</summary>
    public int TurnsPerDay { get; set; } = 150;
    /// <summary>The longest tool answer the model reads in the turn it asked, and the longest the page keeps for the next turns.</summary>
    public int MaxAnswerChars { get; set; } = 60000;
    public int KeptAnswerChars { get; set; } = 4000;
}

public class RateLimitSettings
{
    /// <summary>A guest's reads of a shared project, per share AND reader address (a token proving no share: per address) per window.</summary>
    public int GuestReadPermitLimit { get; set; } = 120;
    public int GuestReadWindowSeconds { get; set; } = 60;

    /// <summary>A video link's public reads (2026-10-01), per viewer address per window. No per-link bucket: a popular embed is many viewers.</summary>
    public int PublicVideoPermitLimit { get; set; } = 120;
    public int PublicVideoWindowSeconds { get; set; } = 60;

    /// <summary>A storyboard link's public reads (2026-10-04), per viewer address per window: the video link's rule, its own bucket.</summary>
    public int PublicStoryboardPermitLimit { get; set; } = 120;
    public int PublicStoryboardWindowSeconds { get; set; } = 60;

    /// <summary>Global per-IP limit applied to every route.</summary>
    public int GlobalPermitLimit { get; set; } = 120;
    public int GlobalWindowSeconds { get; set; } = 60;

    /// <summary>The platform credential's global (all-routes) budget, replacing the per-IP bucket.</summary>
    public int PlatformGlobalPermitLimit { get; set; } = 6000;

    /// <summary>Per-credential limit on command ingestion: one bucket per authenticated tenant.</summary>
    public int WritePermitLimit { get; set; } = 120;
    public int WriteWindowSeconds { get; set; } = 60;

    /// <summary>The platform credential's own command budget.</summary>
    public int PlatformWritePermitLimit { get; set; } = 10000;

    /// <summary>Per-IP consecutive 401s allowed before the IP is temporarily blocked: on every BaaS route, and on the Api host's guest surface.</summary>
    public int AuthFailPermitLimit { get; set; } = 10;
    public int AuthFailWindowSeconds { get; set; } = 60;

    /// <summary>The anonymous public tenant: registrations per IP per window (the strictest bucket on the host).</summary>
    public int PublicWritePermitLimit { get; set; } = 5;
    public int PublicWriteWindowSeconds { get; set; } = 3600;
    /// <summary>Anonymous reads (get-registration polling) per IP per window.</summary>
    public int PublicReadPermitLimit { get; set; } = 60;
    public int PublicReadWindowSeconds { get; set; } = 60;
}

public class JwtSettings
{
    public string Issuer { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
    public string JwksEndpoint { get; set; } = string.Empty;
}
