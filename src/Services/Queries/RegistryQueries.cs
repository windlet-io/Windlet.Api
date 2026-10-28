using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// The account's image registry (spec#144): how to push to it, what it may keep there, and what is cleaned up; and the pull
/// the node an order is placed on is given of that order's image, for that one repository alone: the account's own, or the
/// stack the order names when the catalogue lists it (spec#154).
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

    public static void RegisterWith(QueryEndpoint endpoint, AppSettings settings, IMarketStore market, IDataReader reader, RegistryTokens tokens, StackCatalogue stacks)
    {
        var registry = settings.Registry;
        if (!registry.Enabled) return;
        endpoint.Register(new QueryRegistration(
            Schema: "get-registry",
            Version: "1.0",
            Description: $"The account's own image registry, {registry.Host}: an OCI registry (Docker, Podman, containerd and BuildKit push to it) where the account keeps the images its jobs run, private to it. Its repositories are under the account's id, {registry.Host}/<account id>/<repository>:<tag>; nothing outside it is pushed or pulled. Log in with the account id as the username and the account key (the key this connection holds) as the password, read from where it is saved through --password-stdin, never on a command line or in a message. The answer says the login, the account's quota there and when the images no tag points at are deleted. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The account's image registry. Takes no parameters.",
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
                      "quota_bytes": { "type": "integer", "description": "The account's quota in the registry, its images' layers counted once each: the platform's registry.quota_bytes setting, which an administrator sets for every account. What it keeps is not measured yet, so no push is refused for it: keep within it" },
                      "untagged": { "type": "string", "description": "What becomes of an image no tag points at, and when" }
                    }
                  }
                }
                """,
            Execute: async (tenant, _) =>
            {
                var (read, set) = await reader.TryGetPlatformSettingsAsync();
                if (!read) return QueryResult.Unavailable("UNAVAILABLE", "The registry's quota could not be read; try again in a moment.");
                var quota = PlatformSettings.Find(PlatformSettings.RegistryQuotaBytes)!;
                return QueryResult.Ok(new
            {
                host = registry.Host,
                @namespace = tenant,
                example = $"{registry.Host}/{tenant}/my-job:1",
                login = new
                {
                    username = tenant,
                    password = "The account key: the one this connection holds. Pipe it in from where it is saved.",
                    command = $"docker login {registry.Host} --username {tenant} --password-stdin"
                },
                token_seconds = Math.Max(60, registry.TokenSeconds),
                quota_bytes = quota.ValueOf(set.FirstOrDefault(s => s.Name == quota.Name)),
                untagged = Untagged(registry)
            });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-pull-credential",
            Version: "1.0",
            Description: $"For a node: a credential to pull the image of an order placed on it from {registry.Host}, the platform's registry, where an account keeps the images it orders and the platform its stacks. It pulls that order's repository alone, never pushes, and works for expires_in seconds; ask again for a later pull. Answered only while the order is live on this node. An image on any other registry is pulled without one (NOT_ON_REGISTRY). Pass it to the registry as a bearer token; never write it to a log.",
            ParametersSchema: """
                {
                  "description": "The pull credential of an order placed on this node.",
                  "parameters": {
                    "type": "object",
                    "required": ["order"],
                    "properties": { "order": { "type": "string", "maxLength": 64, "description": "The order's id, as its JobPlaced names it" } },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["registry", "token", "expires_in"],
                    "properties": {
                      "registry": { "type": "string", "description": "The registry the token is for" },
                      "token": { "type": "string", "description": "A bearer token pulling the order's repository alone" },
                      "expires_in": { "type": "integer", "description": "Seconds the token works" }
                    }
                  }
                }
                """,
            Execute: async (tenant, parameters) =>
            {
                var node = parameters.GetValueOrDefault(QueryEndpoint.NodeParameter);
                var id = parameters.GetValueOrDefault("order");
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
                IReadOnlyList<RegistryAccess> access = !onRegistry ? []
                    : StackCatalogue.InNamespace(repository) ? [new RegistryAccess(repository, ["pull"])]
                    : RegistryTokens.Grant(order.AccountId, [$"repository:{repository}:pull"]);
                if (access.Count == 0)
                    return QueryResult.Error("NOT_ON_REGISTRY", $"The order's image is not one of {registry.Host}'s accounts': pull it as it is named, without a credential.");
                var (token, expiresIn, _) = tokens.Issue($"node:{tenant}/{node}", access, DateTimeOffset.UtcNow);
                return QueryResult.Credential(new { registry = registry.Host, token, expires_in = expiresIn });
            },
            Scope: QueryLanes.Node));
    }
}
