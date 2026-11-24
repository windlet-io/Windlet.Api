using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// The account's image registry (spec#144): how to push to it, what it may keep there, and what is cleaned up; and the pull
/// the node an order is placed on is given of that order's image, for that one repository alone: the account's own, or the
/// stack the order names when the catalogue lists it (spec#154), or a runtime the nodes keep (spec#161); and the layer a node
/// downloads to measure its link (spec#165).
/// </summary>
public static class RegistryQueries
{
    public static string Untagged(RegistrySettings registry) =>
        $"An image is untagged once no tag points at it: its tag was moved by a newer push of the same tag, its tag was deleted, or it was pushed by digest alone. The registry deletes every untagged image, and the layers no tagged image uses, {registry.CleanUp}; for those minutes a push or a pull may fail, and is tried again after. Tag what you mean to keep; a digest that is not tagged is gone after the next clean-up.";

    /// <summary>
    /// How long a node's ask waits for its order to read as placed on it: the node hears JobPlaced off the change stream
    /// before the index serves it to a search, by up to a refresh.
    /// </summary>
    public static readonly TimeSpan Placed = TimeSpan.FromSeconds(3);

    /// <summary>How long a node's speed test reads at most, and how much: enough for a steady rate, little on a metered link.</summary>
    public const int SpeedTestSeconds = 10;
    public const long SpeedTestBytes = 256L << 20;

    /// <summary>A registry on the machine's own loopback is spoken to over plain http, as Docker does; any other over https.</summary>
    public static string Scheme(string host) =>
        host.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || host.StartsWith("127.", StringComparison.Ordinal) ? "http" : "https";

    public static void RegisterWith(QueryEndpoint endpoint, AppSettings settings, IMarketStore market, IDataReader reader, RegistryTokens tokens, StackCatalogue stacks)
    {
        var registry = settings.Registry;
        if (!registry.Enabled) return;
        endpoint.Register(new QueryRegistration(
            Schema: "get-registry",
            Version: "1.0",
            Description: $"The account's own image registry, {registry.Host}: an OCI registry (Docker, Podman, containerd and BuildKit push to it) where the account keeps the images its jobs run, private to it. Its repositories are under the account's id, {registry.Host}/<account id>/<repository>:<tag>; nothing outside it is pushed or pulled. Build the image on a runtime get-runtimes lists and layer it as get-runtimes says, so a node downloads only the image's own layers, several at once. Log in with the account id as the username and the account key (the key this connection holds) as the password, through --password-stdin (with best-cli 0.3.0 or newer, `best credential <connection>` gives it to the pipe; `best --version` says which it is, and its installer run again updates it: `irm https://raw.githubusercontent.com/behavioralstate/best-cli/main/install.ps1 | iex` on Windows, `curl -fsSL https://raw.githubusercontent.com/behavioralstate/best-cli/main/install.sh | sh` elsewhere), never on a command line or in a message. One upload request is bounded: a layer sent as one PATCH (as docker and crane send every layer) that takes more than an hour on the link has been cut there, so a layer your link cannot send in an hour is pushed in parts, as the OCI distribution spec's chunked upload: PATCHes with Content-Range, each its own request answered 202 with the next offset, then the closing PUT with the digest (a client of a few lines does it, with the same login). The answer says the login, the account's quota there and when the images no tag points at are deleted. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The account's image registry. Build on a runtime get-runtimes lists, so a node downloads only the image's own layers. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["host", "namespace", "login", "token_seconds", "quota_bytes", "untagged"],
                    "properties": {
                      "host": { "type": "string", "description": "The registry's host" },
                      "namespace": { "type": "string", "description": "The account's id: every repository of the account is under it, as <host>/<namespace>/<repository>:<tag>" },
                      "example": { "type": "string", "description": "An image reference in the namespace, to tag a build as before pushing it" },
                      "login": {
                        "type": "object",
                        "properties": {
                          "username": { "type": "string", "description": "The account id" },
                          "password": { "type": "string", "description": "Where the password comes from: the account key, never shown here" },
                          "command": { "type": "string", "description": "The login, the key piped in on standard input" }
                        }
                      },
                      "token_seconds": { "type": "integer", "description": "How long a login's token works; the client asks for another on its own. A token already issued works that long whatever becomes of the key: one issued before the key was revoked still pushes and pulls until it runs out" },
                      "quota_bytes": { "type": "integer", "description": "The account's quota in the registry, its images' layers counted once each: the platform's registry.quota_bytes setting, which an administrator sets for every account, or this account's own when an administrator gave it one. What it keeps is not measured yet, so no push is refused for it: keep within it" },
                      "untagged": { "type": "string", "description": "What becomes of an image no tag points at, and when" }
                    }
                  }
                }
                """,
            Execute: async (tenant, _) =>
            {
                var (read, set) = await reader.TryGetPlatformSettingsAsync();
                var (ownRead, own) = read ? await reader.TryGetTenantSettingsAsync(tenant) : (false, []);
                if (!ownRead) return QueryResult.Unavailable("UNAVAILABLE", "The registry's quota could not be read; try again in a moment.");
                var quota = PlatformSettings.Find(PlatformSettings.RegistryQuotaBytes)!;
                return QueryResult.Ok(new
            {
                host = registry.Host,
                @namespace = tenant,
                example = $"{registry.Host}/{tenant}/my-job:1",
                login = new
                {
                    username = tenant,
                    password = "The account key: the one this connection holds. Pipe it in, with best-cli 0.3.0 or newer by `best credential <connection> | docker login ...`, never on a command line or in a message.",
                    command = $"docker login {registry.Host} --username {tenant} --password-stdin"
                },
                token_seconds = Math.Max(60, registry.TokenSeconds),
                quota_bytes = PlatformSettings.ValueFor(quota, set, own),
                untagged = Untagged(registry)
            });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-pull-credential",
            Version: "1.0",
            Description: $"For a node: a credential to pull from {registry.Host}, the platform's registry, where an account keeps the images it orders and the platform its stacks, the Playground's images and the runtimes the nodes keep. order = an order placed on it: that order's repository, answered only while the order is live on this node; an image on any other registry is pulled without one (NOT_ON_REGISTRY). runtime = the name of a runtime get-runtimes lists: that runtime's repository, to pull its image when the node starts and keep it (RUNTIME_NOT_LISTED for any other name). Exactly one of the two. It pulls that one repository alone, never pushes, and works for expires_in seconds, as long as a node allows a pull to run by default (six hours), since the engine cannot ask for a new one partway through a pull; ask again for a later pull. Pass it to the registry as a bearer token; never write it to a log.",
            ParametersSchema: """
                {
                  "description": "The pull credential of an order placed on this node, or of a runtime the nodes keep.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "order": { "type": "string", "maxLength": 64, "description": "The order's id, as its JobPlaced names it" },
                      "runtime": { "type": "string", "maxLength": 128, "description": "A runtime's name, as get-runtimes lists it" }
                    },
                    "oneOf": [{ "required": ["order"] }, { "required": ["runtime"] }],
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["registry", "token", "expires_in"],
                    "properties": {
                      "registry": { "type": "string", "description": "The registry the token is for" },
                      "token": { "type": "string", "description": "A bearer token pulling the order's, or the runtime's, repository alone" },
                      "expires_in": { "type": "integer", "description": "Seconds the token works" }
                    }
                  }
                }
                """,
            Execute: async (tenant, parameters) =>
            {
                var node = parameters.GetValueOrDefault(QueryEndpoint.NodeParameter);
                var id = parameters.GetValueOrDefault("order");
                var runtimeName = parameters.GetValueOrDefault("runtime");
                if (node is not null && runtimeName is not null)
                {
                    var runtime = stacks.FindRuntime(runtimeName, registry.Host);
                    if (runtime is null)
                        return QueryResult.Missing("RUNTIME_NOT_LISTED", "No runtime of that name is one get-runtimes lists: read get-runtimes again and keep what it names.");
                    var (kept, keptExpiresIn, _) = tokens.Issue($"node:{tenant}/{node}", [new RegistryAccess(ImageRegistry.Repository(runtime.Image), ["pull"])], DateTimeOffset.UtcNow, forNodesPull: true);
                    return QueryResult.Credential(new { registry = registry.Host, token = kept, expires_in = keptExpiresIn });
                }
                if (node is null || id is null) return QueryResult.Missing("ORDER_NOT_FOUND", "No order of that id is placed on this node.");
                (bool Read, Order? Order) found = (false, null);
                await Settle.UntilAsync(async () => (found = await market.TryGetOrderAsync(id)) is (true, { IsLive: true } placed) && placed.Node == node && placed.NodeTenantId == tenant, Placed);
                var (read, order) = found;
                if (!read) return QueryResult.Unavailable("UNAVAILABLE", "The orders could not be read; try again in a moment.");
                if (order is not { IsLive: true } || order.Node != node || order.NodeTenantId != tenant)
                    return QueryResult.Missing("ORDER_NOT_FOUND", "No live order of that id is placed on this node: read the order's events again.");
                var repository = ImageRegistry.Repository(order.Image);
                var onRegistry = ImageRegistry.IsOn(order.Image, registry.Host);
                if (onRegistry && StackCatalogue.InNamespace(repository) && stacks.Find(order.Image) is null)
                    return QueryResult.Error("STACK_NOT_LISTED", "The order's stack is not one get-stacks lists any more: nothing pulls it.");
                if (onRegistry && StackCatalogue.InPlayground(repository) && !stacks.PinsPlayground(order.Image))
                    return QueryResult.Error("PLAYGROUND_NOT_LISTED", "The order's image is not one get-templates names any more: nothing pulls it.");
                IReadOnlyList<RegistryAccess> access = !onRegistry ? []
                    : StackCatalogue.IsPlatformRepository(repository) ? [new RegistryAccess(repository, ["pull"])]
                    : RegistryTokens.Grant(order.AccountId, [$"repository:{repository}:pull"]);
                if (access.Count == 0)
                    return QueryResult.Error("NOT_ON_REGISTRY", $"The order's image is not one of {registry.Host}'s accounts': pull it as it is named, without a credential.");
                var (token, expiresIn, _) = tokens.Issue($"node:{tenant}/{node}", access, DateTimeOffset.UtcNow, forNodesPull: true);
                return QueryResult.Credential(new { registry = registry.Host, token, expires_in = expiresIn });
            },
            Scope: QueryLanes.Node));

        endpoint.Register(new QueryRegistration(
            Schema: "get-speed-test",
            Version: "1.0",
            Description: $"For a node, when it starts: what to download to measure its link to {registry.Host}, the platform's registry, by the path every pull of an order's image takes (the registry answers a layer with a redirect to its storage). GET url with the token as a bearer token, following the redirect without the token; read for seconds at most or max_bytes at most, whichever comes first, and report the bytes read over the seconds reading them as report-readings' DownloadBytesPerSecond, with DownloadMeasuredAt. The token pulls that one repository alone and works for expires_in seconds; never write it to a log. NOTHING_TO_MEASURE when the platform names no layer: report no speed. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The download a node measures its link by. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["url", "token", "expires_in", "seconds", "max_bytes"],
                    "properties": {
                      "url": { "type": "string", "description": "The layer on the platform's registry: GET it" },
                      "token": { "type": "string", "description": "A bearer token pulling that layer's repository alone" },
                      "expires_in": { "type": "integer", "description": "Seconds the token works" },
                      "seconds": { "type": "integer", "description": "The longest the download is read" },
                      "max_bytes": { "type": "integer", "description": "The most of it read" }
                    }
                  }
                }
                """,
            Execute: (tenant, parameters) =>
            {
                var node = parameters.GetValueOrDefault(QueryEndpoint.NodeParameter);
                var at = registry.SpeedTest.IndexOf('@');
                if (node is null || at <= 0)
                    return Task.FromResult(QueryResult.Missing("NOTHING_TO_MEASURE", "The platform names no download to measure a link by: report no speed."));
                var repository = registry.SpeedTest[..at];
                var (token, expiresIn, _) = tokens.Issue($"node:{tenant}/{node}", [new RegistryAccess(repository, ["pull"])], DateTimeOffset.UtcNow);
                return Task.FromResult(QueryResult.Credential(new
                {
                    url = $"{Scheme(registry.Host)}://{registry.Host}/v2/{repository}/blobs/{registry.SpeedTest[(at + 1)..]}",
                    token,
                    expires_in = expiresIn,
                    seconds = SpeedTestSeconds,
                    max_bytes = SpeedTestBytes
                }));
            },
            Scope: QueryLanes.Node));
    }
}
