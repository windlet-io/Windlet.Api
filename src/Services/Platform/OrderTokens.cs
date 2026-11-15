using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Windlet.Services.Platform;

public static class OrderTokens
{
    public const string Prefix = "wot_";

    public const string Pattern = "^wot_[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+$";

    public const int MaxLength = 1024;

    private static readonly byte[] Purpose = "windlet-order-token"u8.ToArray();

    private sealed record Payload(string t, string order, long exp);

    public static string Issue(string account, string order, DateTimeOffset expires, string secret)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Payload(account, order, expires.ToUnixTimeSeconds()));
        return $"{Prefix}{Base64Url(payload)}.{Base64Url(Sign(payload, secret))}";
    }

    public static bool TryRead(string? token, string secret, DateTimeOffset now, out string account, out string order) =>
        TryRead(token, secret, now, out account, out order, out _);

    public static bool TryRead(string? token, string secret, DateTimeOffset now, out string account, out string order, out long secondsLeft)
    {
        account = order = string.Empty;
        secondsLeft = 0;
        if (string.IsNullOrWhiteSpace(secret) || token is null || token.Length > MaxLength || !token.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = token[Prefix.Length..].Split('.');
        if (parts.Length != 2) return false;
        byte[] payload, signature;
        try
        {
            payload = FromBase64Url(parts[0]);
            signature = FromBase64Url(parts[1]);
        }
        catch (FormatException) { return false; }
        if (!CryptographicOperations.FixedTimeEquals(signature, Sign(payload, secret))) return false;
        Payload? parsed;
        try { parsed = JsonSerializer.Deserialize<Payload>(payload); }
        catch (JsonException) { return false; }
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.t) || string.IsNullOrWhiteSpace(parsed.order) || now.ToUnixTimeSeconds() >= parsed.exp) return false;
        account = parsed.t;
        order = parsed.order;
        secondsLeft = (long)Math.Floor((DateTimeOffset.FromUnixTimeSeconds(parsed.exp) - now).TotalSeconds);
        return true;
    }

    private static byte[] Sign(byte[] payload, string secret) =>
        HMACSHA256.HashData(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Purpose), payload);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
