using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Contracts.Model;

namespace Services;

/// <summary>
/// The human's side of a YouTube connection (design: docs/youtube-publishing-design.md). The account page asks for a consent URL;
/// the person approves on Google's screen; Google sends the browser back to the site's callback with a code and our signed
/// state; the site hands both to the Api, which exchanges the code for a refresh token, reads the channel, and sends
/// connect-youtube to the account. The state binds the round trip to ONE tenant for 15 minutes (HMAC-SHA256 under the
/// state secret): a callback for another tenant, or a stale one, is refused. No token is ever logged or served.
/// </summary>
public sealed class YouTubeConnector(YouTubeSettings settings)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    public static readonly TimeSpan StateTtl = TimeSpan.FromMinutes(15);

    public bool Enabled => settings.Enabled;
    /// <summary>The Api can complete a connection only with the client secret (the BaaS host never needs it).</summary>
    public bool CanExchange => settings.CanExchange;

    public string BuildConsentUrl(string tenantId, DateTime nowUtc)
    {
        var state = SignState(tenantId, nowUtc.Add(StateTtl));
        return $"{settings.AuthEndpoint}?client_id={Uri.EscapeDataString(settings.ClientId)}&redirect_uri={Uri.EscapeDataString(settings.RedirectUri)}" +
               $"&response_type=code&scope={Uri.EscapeDataString(settings.Scopes)}&access_type=offline&prompt=consent&include_granted_scopes=true&state={Uri.EscapeDataString(state)}";
    }

    /// <summary>{tenant}|{expiry unix}|{nonce} base64url, dot, HMAC hex.</summary>
    public string SignState(string tenantId, DateTime expiresUtc)
    {
        var payload = $"{tenantId}|{new DateTimeOffset(expiresUtc).ToUnixTimeSeconds()}|{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}";
        return $"{Base64Url(Encoding.UTF8.GetBytes(payload))}.{Mac(payload)}";
    }

    /// <summary>The tenant a state was minted for, or null when it is malformed, forged or expired.</summary>
    public string? TenantOfState(string? state, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(state)) return null;
        var dot = state.IndexOf('.');
        if (dot <= 0 || dot == state.Length - 1) return null;
        string payload;
        try { payload = Encoding.UTF8.GetString(FromBase64Url(state[..dot])); } catch (FormatException) { return null; }
        var expectedMac = Encoding.UTF8.GetBytes(Mac(payload));
        var givenMac = Encoding.UTF8.GetBytes(state[(dot + 1)..]);
        if (expectedMac.Length != givenMac.Length || !CryptographicOperations.FixedTimeEquals(expectedMac, givenMac)) return null;
        var parts = payload.Split('|');
        if (parts.Length != 3 || !long.TryParse(parts[1], out var expiry) || DateTimeOffset.FromUnixTimeSeconds(expiry).UtcDateTime <= nowUtc) return null;
        return string.IsNullOrWhiteSpace(parts[0]) ? null : parts[0];
    }

    public async Task<(string? RefreshToken, string? AccessToken, string Scope, string? Error)> ExchangeCodeAsync(string code, CancellationToken ct)
    {
        if (!CanExchange) return (null, null, string.Empty, "Publishing to YouTube is not enabled on this platform.");
        using var req = new HttpRequestMessage(HttpMethod.Post, settings.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = code, ["client_id"] = settings.ClientId, ["client_secret"] = settings.ClientSecret, ["redirect_uri"] = settings.RedirectUri, ["grant_type"] = "authorization_code"
            })
        };
        try
        {
            using var res = await Http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) return (null, null, string.Empty, $"Google refused the code ({ErrorOf(body) ?? ((int)res.StatusCode).ToString()}). Start again from the account page.");
            var root = JsonDocument.Parse(body).RootElement;
            var access = root.TryGetProperty("access_token", out var a) ? a.GetString() : null;
            var refresh = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
            var scope = root.TryGetProperty("scope", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(access)) return (null, null, scope, "Google answered without an access token. Start again from the account page.");
            if (string.IsNullOrWhiteSpace(refresh)) return (null, null, scope, "Google returned no refresh token, which happens when this Google account approved Sudio before. Remove Sudio at https://myaccount.google.com/permissions, then connect again.");
            if (!scope.Contains("youtube.upload", StringComparison.Ordinal)) return (null, null, scope, "The consent did not include uploading videos. Connect again and tick every permission Google asks for.");
            return (refresh, access, scope, null);
        }
        catch (HttpRequestException) { return (null, null, string.Empty, "Google could not be reached. Try again in a moment."); }
    }

    public async Task<(string? ChannelId, string? Title, string? Error)> ReadChannelAsync(string accessToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{settings.ChannelsEndpoint}?part=snippet&mine=true");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            using var res = await Http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) return (null, null, $"YouTube did not answer for the channel ({ErrorOf(body) ?? ((int)res.StatusCode).ToString()}). Try again.");
            var root = JsonDocument.Parse(body).RootElement;
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
                return (null, null, "This Google account has no YouTube channel yet. Create one at youtube.com (Create a channel), then connect again.");
            var first = items[0];
            var id = first.TryGetProperty("id", out var i) ? i.GetString() : null;
            var title = first.TryGetProperty("snippet", out var sn) && sn.TryGetProperty("title", out var t) ? t.GetString() : null;
            return string.IsNullOrWhiteSpace(id) ? (null, null, "YouTube answered without a channel id. Try again.") : (id, title ?? string.Empty, null);
        }
        catch (HttpRequestException) { return (null, null, "YouTube could not be reached. Try again in a moment."); }
    }

    internal static string? ErrorOf(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            var root = JsonDocument.Parse(body).RootElement;
            if (!root.TryGetProperty("error", out var error)) return null;
            if (error.ValueKind == JsonValueKind.String) return root.TryGetProperty("error_description", out var d) ? $"{error.GetString()}: {d.GetString()}" : error.GetString();
            return error.TryGetProperty("message", out var m) ? m.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private string Mac(string payload)
    {
        var key = string.IsNullOrWhiteSpace(settings.StateSecret) ? settings.ClientSecret : settings.StateSecret;
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("YouTube:StateSecret (or ClientSecret) is not configured.");
        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(payload)));
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] FromBase64Url(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }
}
