using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Api.Baas.Auth;

/// <summary>
/// A connector's client registration (RFC 7591), kept NOWHERE: the client_id is its own record — the name and the
/// redirect URIs it registered, signed by this host. A client registers once and keeps its id for months, so an
/// in-process table would forget it on the next roll-out; a signed id survives and costs no store.
/// </summary>
public static class ConnectorClient
{
    public const string Prefix = "cc1.";
    public const int MaxRedirectUris = 8;
    public const int MaxNameLength = 40;

    private sealed record Payload(string n, string[] r);

    /// <summary>The name is DATA a stranger wrote and a person will read on the approval page: no control characters, one line, bounded.</summary>
    public static string CleanName(string? name)
    {
        var clean = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length > MaxNameLength) clean = clean[..MaxNameLength].TrimEnd();
        return clean.Length == 0 ? "An MCP client" : clean;
    }

    public static string Issue(string name, IReadOnlyList<string> redirectUris, string secret)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Payload(name, [.. redirectUris]));
        return $"{Prefix}{Base64Url.Encode(payload)}.{Base64Url.Encode(Sign(payload, secret))}";
    }

    public static bool TryRead(string? clientId, string secret, out string name, out IReadOnlyList<string> redirectUris)
    {
        name = string.Empty; redirectUris = [];
        if (string.IsNullOrWhiteSpace(secret) || clientId is null || !clientId.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = clientId[Prefix.Length..].Split('.');
        if (parts.Length != 2) return false;
        if (!Base64Url.TryDecode(parts[0], out var payload) || !Base64Url.TryDecode(parts[1], out var signature)) return false;
        if (!CryptographicOperations.FixedTimeEquals(signature, Sign(payload, secret))) return false;
        Payload? parsed;
        try { parsed = JsonSerializer.Deserialize<Payload>(payload); } catch (JsonException) { return false; }
        if (parsed?.r is not { Length: > 0 }) return false;
        name = parsed.n ?? string.Empty; redirectUris = parsed.r;
        return true;
    }

    /// <summary>
    /// A redirect URI a connector may register: https anywhere, http only on the loopback (a desktop client listening on
    /// its own machine, RFC 8252 §7.3), or an app's private scheme (§7.1). Never a fragment, never a scheme a browser runs.
    /// </summary>
    public static bool IsAcceptableRedirect(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri) || uri.Length > 512 || !Uri.TryCreate(uri, UriKind.Absolute, out var u)) return false;
        if (!string.IsNullOrEmpty(u.Fragment) || !string.IsNullOrEmpty(u.UserInfo)) return false;
        return u.Scheme switch
        {
            "https" => true,
            "http" => u.IsLoopback,
            "javascript" or "data" or "file" or "vbscript" or "blob" or "about" => false,
            _ => true
        };
    }

    /// <summary>Exact match, except that a loopback redirect may come back on any port (RFC 8252 §7.3: the client picks a free one).</summary>
    public static bool Matches(IReadOnlyList<string> registered, string? given)
    {
        if (given is null || !IsAcceptableRedirect(given)) return false;
        if (registered.Contains(given, StringComparer.Ordinal)) return true;
        var g = new Uri(given);
        if (g.Scheme != "http" || !g.IsLoopback) return false;
        return registered.Any(r => Uri.TryCreate(r, UriKind.Absolute, out var u) && u.Scheme == "http" && u.IsLoopback
            && string.Equals(u.Host, g.Host, StringComparison.OrdinalIgnoreCase) && string.Equals(u.AbsolutePath, g.AbsolutePath, StringComparison.Ordinal)
            && string.Equals(u.Query, g.Query, StringComparison.Ordinal));
    }

    private static byte[] Sign(byte[] payload, string secret) => HMACSHA256.HashData(Encoding.UTF8.GetBytes("connector-client:" + secret), payload);
}

/// <summary>
/// What a connector carries as its Bearer: the account and its ONE API key, in one string, because an MCP client keeps a
/// token and nothing else (the device flow hands the tenant id beside the key; a connector has nowhere to put it). It is
/// not a second credential: replacing or revoking the key ends it, exactly as it ends a key pasted into a config file.
/// </summary>
public static class ConnectorAccessToken
{
    public const string Prefix = "syn1.";

    public static string Compose(string tenantId, string apiKey) => $"{Prefix}{tenantId}.{apiKey}";

    public static bool TryParse(string? token, out string tenantId, out string apiKey)
    {
        tenantId = apiKey = string.Empty;
        if (token is null || !token.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var rest = token[Prefix.Length..];
        var dot = rest.IndexOf('.');
        if (dot <= 0 || dot == rest.Length - 1) return false;
        var tenant = rest[..dot];
        if (!Guid.TryParse(tenant, out _)) return false;
        tenantId = tenant.ToLowerInvariant(); apiKey = rest[(dot + 1)..];
        return true;
    }
}

public static class Pkce
{
    /// <summary>S256 only (OAuth 2.1): BASE64URL(SHA256(verifier)) == challenge. A verifier is 43..128 unreserved characters.</summary>
    public static bool Verify(string? verifier, string challenge)
    {
        if (verifier is null || verifier.Length is < 43 or > 128 || verifier.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~'))) return false;
        var computed = Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    public static bool IsChallenge(string? challenge) => challenge is { Length: 43 } && challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}

public static class Base64Url
{
    public static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool TryDecode(string text, out byte[] bytes)
    {
        bytes = [];
        var s = text.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        try { bytes = Convert.FromBase64String(s); return true; } catch (FormatException) { return false; }
    }
}

/// <summary>
/// One authorization in flight: the registration the person is asked to approve, where the code must go back to, and the
/// issuer the client discovered — the origin authorize was asked on. The person may come back through the site's other
/// name (Synion.Docs#107: the activation page is on the name the product gives out), and the answer's <c>iss</c> must be
/// the one the client compares it with (RFC 9207).
/// </summary>
public sealed record ConnectorAuthorization(string RegistrationId, string ClientId, string RedirectUri, string? State, string CodeChallenge, DateTime ExpiresAt, string Issuer);

/// <summary>
/// In-process, like <see cref="Api.Baas.Controllers.DeviceCodeTracker"/> and for the same reason: minutes-long state of a
/// single-replica edge. A roll-out in the middle of a sign-in loses it and the person presses Connect again; what must
/// outlive a roll-out — the client's registration, the key — is not kept here.
/// </summary>
public sealed class ConnectorAuthorizations
{
    private readonly ConcurrentDictionary<string, ConnectorAuthorization> _pending = new();   // by the handle the activation page carries
    private readonly ConcurrentDictionary<string, ConnectorAuthorization> _codes = new();     // by authorization code
    private readonly ConcurrentDictionary<string, DateTime> _registrations = new();           // registration ids born here

    /// <summary>The handle travels through the activation page's URL: hex, so the sign-in's return path (letters, digits, = &amp; % -) carries it.</summary>
    public string Begin(ConnectorAuthorization authorization)
    {
        Sweep();
        var handle = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _pending[handle] = authorization;
        _registrations[authorization.RegistrationId] = authorization.ExpiresAt;
        return handle;
    }

    public ConnectorAuthorization? Pending(string? handle) =>
        handle is not null && _pending.TryGetValue(handle, out var a) && a.ExpiresAt > DateTime.UtcNow ? a : null;

    /// <summary>The person decided: the handle is spent, and an approval becomes a short-lived single-use code.</summary>
    public string? Complete(string handle, bool approved, TimeSpan codeTtl)
    {
        if (!_pending.TryRemove(handle, out var a) || !approved) return null;
        var code = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        _codes[code] = a with { ExpiresAt = DateTime.UtcNow.Add(codeTtl) };
        return code;
    }

    /// <summary>Single use: taking the code removes it, whatever happens next.</summary>
    public ConnectorAuthorization? Redeem(string? code) =>
        code is not null && _codes.TryRemove(code, out var a) && a.ExpiresAt > DateTime.UtcNow ? a : null;

    /// <summary>The key was not minted for a reason that is ours (the bus was down): the same code may be tried again.</summary>
    public void Restore(string code, ConnectorAuthorization authorization) => _codes[code] = authorization;

    /// <summary>
    /// A registration made for a connector is redeemed with its code and PKCE verifier and no other way: its id has been in
    /// a browser, so the device-code grant — which takes the bare id — must not accept it.
    /// </summary>
    public bool Owns(string registrationId) => _registrations.ContainsKey(registrationId);

    private void Sweep()
    {
        var now = DateTime.UtcNow;
        foreach (var (k, v) in _pending) if (v.ExpiresAt <= now) _pending.TryRemove(k, out _);
        foreach (var (k, v) in _codes) if (v.ExpiresAt <= now) _codes.TryRemove(k, out _);
        // A day, not the registration's 15 minutes: the id must stay refused by the device grant for as long as it could be claimed.
        foreach (var (k, v) in _registrations) if (v.AddDays(1) <= now) _registrations.TryRemove(k, out _);
    }
}
