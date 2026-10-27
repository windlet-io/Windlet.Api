using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Services.Queries;

/// <summary>The account's image registry (spec#144): how to push to it, what it may keep there, and what is cleaned up.</summary>
public static class RegistryQueries
{
    public static string Untagged(RegistrySettings registry) =>
        $"An image is untagged once no tag points at it: its tag was moved by a newer push of the same tag, its tag was deleted, or it was pushed by digest alone. The registry deletes every untagged image, and the layers no tagged image uses, {registry.CleanUp}; for those minutes a push or a pull may fail, and is tried again after. Tag what you mean to keep; a digest that is not tagged is gone after the next clean-up.";

    public static void RegisterWith(QueryEndpoint endpoint, AppSettings settings)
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
                      "token_seconds": { "type": "integer", "description": "How long a login's token works; the client asks for another on its own" },
                      "quota_bytes": { "type": "integer", "description": "The account's quota in the registry, its images' layers counted once each. What it keeps is not measured yet, so no push is refused for it: keep within it" },
                      "untagged": { "type": "string", "description": "What becomes of an image no tag points at, and when" }
                    }
                  }
                }
                """,
            Execute: (tenant, _) => Task.FromResult(QueryResult.Ok(new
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
                quota_bytes = registry.QuotaBytes,
                untagged = Untagged(registry)
            }))));
    }
}
