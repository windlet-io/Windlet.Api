using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Windlet.Contracts.Model;

namespace Windlet.Services.Platform;

/// <summary>One repository and what a token lets its holder do there.</summary>
public sealed record RegistryAccess(string Name, string[] Actions);

/// <summary>
/// The registry's tokens (Windlet.Ui#44, Docker token authentication): ES256, the key named by its RFC 7638 thumbprint, which the
/// registry finds in the JWKS it is given. An account is granted pull and push on the repositories under its own id and
/// nothing else: a scope outside it is left out of the token, so the registry refuses what it asked. An administrator's agent
/// key is granted pull and push on the platform's namespaces alone, the stacks (Windlet.Ui#53) and the Playground's images, and no
/// account is ever granted anything there.
/// </summary>
public sealed class RegistryTokens
{
    public static readonly string[] AccountActions = ["pull", "push"];

    private readonly RegistrySettings _settings;
    private readonly ECDsaSecurityKey? _key;

    public RegistryTokens(AppSettings settings)
    {
        _settings = settings.Registry;
        if (!_settings.Enabled) return;
        var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(File.ReadAllText(_settings.SigningKeyFile));
        if (ecdsa.KeySize != 256) throw new InvalidOperationException("Registry:SigningKeyFile must hold a P-256 key (ES256).");
        _key = new ECDsaSecurityKey(ecdsa);
        _key.KeyId = Base64UrlEncoder.Encode(_key.ComputeJwkThumbprint());
    }

    public bool Enabled => _key is not null;

    private ECDsaSecurityKey Key => _key ?? throw new InvalidOperationException("The registry has no signing key.");

    /// <summary>
    /// What an account is granted of the scopes asked (<c>repository:&lt;name&gt;:&lt;actions&gt;</c>, one per value or
    /// space-separated): pull and push on a repository under <c>&lt;account id&gt;/</c>, merged by repository. Anything else,
    /// another account's repository or the catalog, is granted nothing.
    /// </summary>
    public static IReadOnlyList<RegistryAccess> Grant(string tenantId, IEnumerable<string?> scopes) =>
        Granted(scopes, name => name.StartsWith(tenantId + "/", StringComparison.Ordinal) && name.Length > tenantId.Length + 1);

    /// <summary>
    /// What an administrator's agent key is granted of the scopes asked: pull and push on a repository in a namespace of the
    /// platform's, <c>stacks/&lt;repository&gt;</c> or <c>playground/&lt;repository&gt;</c>, merged by repository. An account's
    /// repository, or anything else, is granted nothing.
    /// </summary>
    public static IReadOnlyList<RegistryAccess> GrantPlatform(IEnumerable<string?> scopes) => Granted(scopes, StackCatalogue.IsPlatformRepository);

    private static IReadOnlyList<RegistryAccess> Granted(IEnumerable<string?> scopes, Func<string, bool> inside)
    {
        var granted = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var scope in scopes.SelectMany(s => (s ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)))
        {
            var first = scope.IndexOf(':');
            var last = scope.LastIndexOf(':');
            if (first <= 0 || last <= first + 1 || scope[..first] != "repository") continue;
            var name = scope[(first + 1)..last];
            if (!inside(name)) continue;
            var actions = scope[(last + 1)..].Split(',').Where(AccountActions.Contains).ToArray();
            if (actions.Length == 0) continue;
            if (!granted.TryGetValue(name, out var held)) granted[name] = held = new SortedSet<string>(StringComparer.Ordinal);
            held.UnionWith(actions);
        }
        return granted.Select(g => new RegistryAccess(g.Key, g.Value.ToArray())).ToArray();
    }

    /// <summary>A token for <paramref name="subject"/> with the access granted, for the registry's service alone.</summary>
    public (string Token, int ExpiresIn, DateTimeOffset IssuedAt) Issue(string subject, IReadOnlyList<RegistryAccess> access, DateTimeOffset now, bool forNodesPull = false)
    {
        var seconds = Math.Max(60, forNodesPull ? _settings.NodePullTokenSeconds : _settings.TokenSeconds);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _settings.Issuer,
            Audience = _settings.Host,
            Subject = new ClaimsIdentity([new Claim("sub", subject)]),
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.AddSeconds(seconds).UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                ["jti"] = Guid.NewGuid().ToString("N"),
                ["access"] = access.Select(a => new Dictionary<string, object> { ["type"] = "repository", ["name"] = a.Name, ["actions"] = a.Actions }).ToArray()
            },
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.EcdsaSha256)
        });
        return (token, seconds, now);
    }
}
