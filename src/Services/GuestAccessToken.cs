using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Services;

/// <summary>What a valid guest token grants: ONE project of ONE tenant, through ONE share, until the share expires.</summary>
public sealed record GuestGrant(string TenantId, string ProjectId, string ShareId, DateTimeOffset ExpiresAt);

/// <summary>
/// The guest credential of a shared project (2026-09-15): <c>gt1.{base64url(payload)}.{base64url(HMACSHA256)}</c>, payload
/// <c>{"t":tenant,"p":projectId,"s":shareId,"exp":unixSeconds}</c> — the BEST exchange token's shape (<c>bt1.</c>) with the
/// scope inside it. STATELESS: minted at read time for the owner (list-shares.link) from facts the read model already
/// holds, never stored anywhere, and re-derivable for as long as the share lives. The signature only proves the link was
/// minted here; whether the share is still live is the Share document's word, checked on every request by the handler.
/// The prefix is folded into the signed bytes so a token of one kind can never validate as the other, even under a
/// shared secret.
/// </summary>
public static class GuestAccessToken
{
    public const string Prefix = "gt1.";

    private sealed record Payload(string t, string p, string s, long exp);

    public static string Issue(string tenantId, string projectId, string shareId, DateTime expiresAtUtc, string secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("No signing secret: the sharing lane is off.");
        var exp = new DateTimeOffset(DateTime.SpecifyKind(expiresAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Payload(tenantId, projectId, shareId, exp));
        return $"{Prefix}{Base64Url(payload)}.{Base64Url(Sign(payload, secret))}";
    }

    /// <summary>True only for a well-formed, correctly signed, unexpired token; the grant is then the token's own claim, still to be checked against the share.</summary>
    public static bool TryValidate(string? token, string secret, DateTimeOffset now, out GuestGrant grant)
    {
        grant = new GuestGrant(string.Empty, string.Empty, string.Empty, DateTimeOffset.MinValue);
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(token) || !token.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var parts = token[Prefix.Length..].Split('.');
        if (parts.Length != 2) return false;

        byte[] payload, signature;
        try
        {
            payload = FromBase64Url(parts[0]);
            signature = FromBase64Url(parts[1]);
        }
        catch (FormatException) { return false; }

        if (!CryptographicOperations.FixedTimeEquals(signature, Sign(payload, secret)))
            return false;

        Payload? parsed;
        try { parsed = JsonSerializer.Deserialize<Payload>(payload); }
        catch (JsonException) { return false; }
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.t) || string.IsNullOrWhiteSpace(parsed.p) || string.IsNullOrWhiteSpace(parsed.s))
            return false;
        if (now.ToUnixTimeSeconds() >= parsed.exp) return false;

        grant = new GuestGrant(parsed.t, parsed.p, parsed.s, DateTimeOffset.FromUnixTimeSeconds(parsed.exp));
        return true;
    }

    /// <summary>The shape a URL segment must have before anything is tried with it: the prefix, two base64url parts, a bounded length.</summary>
    public static bool LooksLikeToken(string? value) =>
        value is { Length: <= 1024 } && value.StartsWith(Prefix, StringComparison.Ordinal)
        && value[Prefix.Length..].Split('.') is { Length: 2 } parts && parts.All(p => p.Length > 0 && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));

    private static byte[] Sign(byte[] payload, string secret)
    {
        var domain = Encoding.UTF8.GetBytes(Prefix);
        var signed = new byte[domain.Length + payload.Length];
        domain.CopyTo(signed, 0);
        payload.CopyTo(signed, domain.Length);
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
